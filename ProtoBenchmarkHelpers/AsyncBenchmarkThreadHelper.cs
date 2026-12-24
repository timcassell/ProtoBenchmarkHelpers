using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace Proto.Utilities.Benchmark
{
    /// <summary>
    /// A helper class used to efficiently benchmark async actions started on multiple threads concurrently.
    /// </summary>
    /// <remarks>
    /// The first actions added each get their own thread, up to the maximum thread count. Any further actions are queued.
    /// A thread starts the next queued action as soon as its current action completes or yields asynchronously,
    /// as long as fewer than the maximum number of actions are in flight.
    /// </remarks>
    public class AsyncBenchmarkThreadHelper : IValueTaskSource, IDisposable, IEnumerable // IEnumerable only included because the C# compiler requires it to use collection initializer.
    {
        private static readonly int ProcessorCount = Environment.ProcessorCount;

        private abstract class Node
        {
            internal Node next;
            internal readonly AsyncBenchmarkThreadHelper owner;

            protected Node(AsyncBenchmarkThreadHelper owner)
            {
                this.owner = owner;
            }

            // Invokes the action. Returns true if it completed synchronously and its result was consumed.
            // Otherwise the execution stays pending until the action completes, and its continuation finishes it.
            // Exceptions thrown synchronously propagate to the caller.
            internal abstract bool Start();

            protected void OnAsyncStart()
                => Interlocked.Increment(ref owner.pendingCount);
        }

        // headSentinel's node, it will never be invoked.
        private sealed class SentinelNode(AsyncBenchmarkThreadHelper owner) : Node(owner)
        {
            internal override bool Start() => throw new InvalidOperationException();
        }

        private sealed class ActionNode : Node
        {
            private readonly Func<ValueTask> action;
            private readonly Action continuation;
            private ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter awaiter;

            internal ActionNode(AsyncBenchmarkThreadHelper owner, Func<ValueTask> action) : base(owner)
            {
                this.action = action;
                continuation = Continuation;
            }

            internal override bool Start()
            {
#pragma warning disable CA2012 // Use ValueTasks correctly
                var awaiter = action().ConfigureAwait(false).GetAwaiter();
#pragma warning restore CA2012 // Use ValueTasks correctly
                if (awaiter.IsCompleted)
                {
                    awaiter.GetResult();
                    return true;
                }
                this.awaiter = awaiter;
                OnAsyncStart();
                awaiter.UnsafeOnCompleted(continuation);
                return false;
            }

            private void Continuation()
            {
                try
                {
                    awaiter.GetResult();
                }
                catch (Exception e)
                {
                    owner.RecordException(e);
                }
                awaiter = default;
                owner.OnAsyncActionComplete();
            }
        }

        private sealed class ActionNode<TResult> : Node
        {
            private readonly Func<ValueTask<TResult>> action;
            private readonly Action continuation;
            private ConfiguredValueTaskAwaitable<TResult>.ConfiguredValueTaskAwaiter awaiter;

            internal ActionNode(AsyncBenchmarkThreadHelper owner, Func<ValueTask<TResult>> action) : base(owner)
            {
                this.action = action;
                continuation = Continuation;
            }

            internal override bool Start()
            {
#pragma warning disable CA2012 // Use ValueTasks correctly
                var awaiter = action().ConfigureAwait(false).GetAwaiter();
#pragma warning restore CA2012 // Use ValueTasks correctly
                if (awaiter.IsCompleted)
                {
                    awaiter.GetResult();
                    return true;
                }
                this.awaiter = awaiter;
                OnAsyncStart();
                awaiter.UnsafeOnCompleted(continuation);
                return false;
            }

            private void Continuation()
            {
                try
                {
                    awaiter.GetResult();
                }
                catch (Exception e)
                {
                    owner.RecordException(e);
                }
                awaiter = default;
                owner.OnAsyncActionComplete();
            }
        }

        private readonly Barrier barrier = new(1);
        private readonly int maxThreads;
        private readonly int maxAsyncConcurrency;
        private readonly bool isAsyncConcurrencyLimited;

        private int runningThreadCount = 0;
        // Each thread's run counts as pending until it stops taking queued actions,
        // and each action counts as pending while it is awaiting asynchronously.
        volatile private int pendingCount;
        // Actions in flight, only tracked when the async concurrency is limited.
        private int inFlightCount;
        volatile private bool isDisposed;
        volatile private bool isExecuting;

        // Calling thread always consumes head, other threads store their initial consume node in their stack. Calling thread sets current to next before waking all threads.
        // When tasks are complete, they will try to take current to continue invoking.
        private Node callerNode;
        private readonly Node headSentinel;
        private Node initialCallerNode;
        private Node oldSentinelNext;
        private Node tail;
        private Node next;
        volatile private Node current;

        private readonly Thread[] threads;
        private List<Exception> exceptions;
        // RunContinuationsAsynchronously so the awaiter's continuation never runs inline on one of our threads.
        // If it did and it called ExecuteAndWaitAsync again, that thread would block at the barrier as the caller
        // while also being a runner the barrier is waiting for, so it would deadlock.
        private ManualResetValueTaskSourceCore<bool> source = new() { RunContinuationsAsynchronously = true };

        /// <summary>
        /// Create a new <see cref="AsyncBenchmarkThreadHelper"/> instance with an optional <paramref name="maxThreads"/>.
        /// At most <paramref name="maxThreads"/> actions are in flight at once, including actions that are awaiting asynchronously.
        /// </summary>
        /// <param name="maxThreads">Sets the maximum number of threads that can run actions in parallel. The default of -1 will use <see cref="Environment.ProcessorCount"/>.</param>
        public AsyncBenchmarkThreadHelper(int maxThreads = -1)
            : this(maxThreads, ResolveMaxConcurrency(maxThreads))
        {
        }

        /// <summary>
        /// Create a new <see cref="AsyncBenchmarkThreadHelper"/> instance with separate limits for threads and for actions in flight.
        /// </summary>
        /// <param name="maxThreads">Sets the maximum number of threads that can run actions in parallel. -1 will use <see cref="Environment.ProcessorCount"/>.</param>
        /// <param name="maxAsyncConcurrency">
        /// Sets the maximum number of actions that can be in flight at once, including actions that are awaiting asynchronously.
        /// -1 means no limit, so a thread starts the next queued action as soon as its current action yields.
        /// Otherwise it must be at least the number of threads.
        /// </param>
        public AsyncBenchmarkThreadHelper(int maxThreads, int maxAsyncConcurrency)
        {
            maxThreads = ResolveMaxConcurrency(maxThreads);
            if (maxAsyncConcurrency != -1 && maxAsyncConcurrency < maxThreads)
            {
                throw new ArgumentOutOfRangeException(nameof(maxAsyncConcurrency),
                    "maxAsyncConcurrency must be -1 or at least maxConcurrency (" + maxThreads + "). Value: " + maxAsyncConcurrency);
            }
            this.maxThreads = maxThreads;
            this.maxAsyncConcurrency = maxAsyncConcurrency;
            isAsyncConcurrencyLimited = maxAsyncConcurrency != -1;
            threads = new Thread[this.maxThreads];
            // We use headSentinel to produce a circular linked-list so we never need to check for null.
            headSentinel = new SentinelNode(this);
            headSentinel.next = headSentinel;
            tail = headSentinel;
            next = headSentinel;
        }

        private static int ResolveMaxConcurrency(int maxConcurrency)
        {
            if (maxConcurrency == -1)
            {
                return ProcessorCount;
            }
            if (maxConcurrency <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxConcurrency), "maxConcurrency must be positive or -1. Value: " + maxConcurrency);
            }
            return maxConcurrency;
        }

        /// <summary>
        /// Finalizer
        /// </summary>
        ~AsyncBenchmarkThreadHelper()
        {
            if (!isDisposed)
            {
                DisposeCore();
            }
        }

        /// <summary>
        /// Dispose this instance to release background resources.
        /// </summary>
        public void Dispose()
        {
            if (isDisposed | isExecuting)
            {
                throw isDisposed
                    ? new ObjectDisposedException(nameof(AsyncBenchmarkThreadHelper))
                    : new InvalidOperationException("Cannot Dispose while the execution is still pending.");
            }

            GC.SuppressFinalize(this);
            DisposeCore();
        }

        private void DisposeCore()
        {
            isDisposed = true;
            // Remove the caller node so it will throw if the user attempts to invoke again.
            callerNode = null;
            // Signal the other threads to continue. They see isDisposed in TryInvoke, so they exit gracefully without invoking their actions.
            barrier.SignalAndWait();
            // Join the threads to make sure they are completely cleaned up before this method returns to prevent background noise in benchmarks.
            for (int i = 0; i < runningThreadCount; ++i)
            {
                threads[i].Join();
            }
        }

        /// <summary>
        /// Add an async action to be ran in parallel. This method is not thread-safe.
        /// </summary>
        /// <remarks>
        /// The first actions each get their own thread, up to the maximum thread count. Later actions are queued, and are started by
        /// whichever thread is free first, as long as the maximum number of actions in flight has not been reached.
        /// </remarks>
        /// <param name="action">The async action to be ran in parallel.</param>
        public void Add(Func<ValueTask> action)
        {
            ThrowIfCannotAdd(action);
            AddNode(new ActionNode(this, action));
        }

        /// <summary>
        /// Add an async action to be ran in parallel. Its result is discarded. This method is not thread-safe.
        /// </summary>
        /// <remarks>
        /// The first actions each get their own thread, up to the maximum thread count. Later actions are queued, and are started by
        /// whichever thread is free first, as long as the maximum number of actions in flight has not been reached.
        /// </remarks>
        /// <param name="action">The async action to be ran in parallel.</param>
        public void Add<TResult>(Func<ValueTask<TResult>> action)
        {
            ThrowIfCannotAdd(action);
            AddNode(new ActionNode<TResult>(this, action));
        }

        private void ThrowIfCannotAdd(object action)
        {
            if (isDisposed | isExecuting)
            {
                throw isDisposed
                    ? new ObjectDisposedException(nameof(AsyncBenchmarkThreadHelper))
                    : new InvalidOperationException("Cannot Add an action while the execution is still pending.");
            }
            if (action == null)
            {
                throw new ArgumentNullException(nameof(action));
            }
        }

        private void AddNode(Node node)
        {
            // Separate reference to the barrier so that the ThreadRunner does not capture `this`.
            var localBarrier = barrier;
            node.next = headSentinel;
            tail.next = node;
            tail = node;
            if (initialCallerNode == null)
            {
                callerNode = node;
                initialCallerNode = node;
                // The first action will always be ran on the calling thread, we don't need to spawn a new thread.
                return;
            }

            if (runningThreadCount < maxThreads - 1) // Subtract 1 because we already have the caller thread to work with.
            {
                var threadIndex = runningThreadCount;
                ++runningThreadCount;
                localBarrier.AddParticipant();
                // We use a weak reference to prevent the thread from keeping this alive if it is never disposed.
                var weakReference = new WeakReference<Node>(node, false);
                var thread = new Thread(ThreadRunner) { IsBackground = true };
                threads[threadIndex] = thread;
                thread.Start();

                void ThreadRunner(object _)
                {
                    do
                    {
                        localBarrier.SignalAndWait();
                    } while (TryInvoke(weakReference));

                    localBarrier.RemoveParticipant();
                }
            }
            else if (next == headSentinel)
            {
                next = node;
            }
        }

        // NoInlining to ensure the strong reference never stays on the stack indefinitely, so the GC can collect.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool TryInvoke(WeakReference<Node> weakReference)
        {
            if (!weakReference.TryGetTarget(out var node) || node.owner.isDisposed)
            {
                return false;
            }
            node.owner.RunThread(node);
            return true;
        }

        /// <summary>
        /// Run all actions in parallel and wait for them all to complete asynchronously. This method is not thread-safe.
        /// </summary>
        /// <returns>A <see cref="ValueTask"/> that will be completed when all actions have been completed.</returns>
        /// <remarks>
        /// After running the first action, the calling thread spin-waits briefly, without yielding, for the other actions to complete.
        /// If they complete in time, the returned <see cref="ValueTask"/> is already completed, so the awaiter continues synchronously
        /// without a thread pool hop, and the next call finds the threads still spinning at the barrier instead of asleep.
        /// Because of that spin, any work that completes the actions should be added as another action rather than done by the caller
        /// after this returns.
        /// If any action throws an exception, or any <see cref="ValueTask"/> returned from an action is faulted or canceled,
        /// the returned <see cref="ValueTask"/> will be faulted with an <see cref="AggregateException"/> containing all exceptions.
        /// </remarks>
        public ValueTask ExecuteAndWaitAsync()
        {
            // Not checking disposed or executing state separately here since this is performance critical.
            // If this has been disposed, or if Add was not called before this, or if this is already executing,
            // callerNode will be null.

            // Caller thread always gets the first action. No need to synchronize access until the barrier is signaled.
            var node = callerNode
                ?? throw new InvalidOperationException("ExecuteAndWaitAsync cannot be called after Dispose, before Add, or while a previous execution is pending.");
            // We set the callerNode to null so if this is called again before the previous call is complete, this will throw.
            // It will be set back to the initialCallerNode when the execution is complete.
            callerNode = null;
            isExecuting = true;
            pendingCount = runningThreadCount + 1;
            // Reserve one in-flight slot for each thread's own action, so queued actions only use the remaining slots.
            inFlightCount = runningThreadCount + 1;
            current = next;
            oldSentinelNext = headSentinel.next;
            headSentinel.next = headSentinel;

            var token = source.Version;

            barrier.SignalAndWait();

            RunThread(node);

            // Spin until the next spin would yield the timeslice, so short runs return already completed.
            var spinner = new SpinWait();
            while (source.GetStatus(token) == ValueTaskSourceStatus.Pending && !spinner.NextSpinWillYield)
            {
                spinner.SpinOnce();
            }

            return new ValueTask(this, token);
        }

        private void OnWorkerComplete()
        {
            if (Interlocked.Decrement(ref pendingCount) != 0)
            {
                return;
            }
            var exs = exceptions;
            if (exs != null)
            {
                source.SetException(new AggregateException(exs));
            }
            else
            {
                source.SetResult(true);
            }
        }

        private void RecordException(Exception e)
        {
            lock (barrier)
            {
                exceptions ??= [];
                exceptions.Add(e);
            }
        }

        private Node TakeNext()
        {
            // Current should not be null and Node.next is never null (creates a circular chain), so we don't need to check for null.
            Node node;
            do
            {
                node = current;
            } while (Interlocked.CompareExchange(ref current, node.next, node) != node);
            return node;
        }

        // Runs on each helper thread and on the caller: invoke the thread's own action, then start queued actions while allowed.
        private void RunThread(Node node)
        {
            // The thread's own action needs no reservation, because ExecuteAndWaitAsync reserves one slot per thread.
            Invoke(node);
            StartQueuedActions();
            OnWorkerComplete();
        }

        private void StartQueuedActions()
        {
            while (TryReserveSlot())
            {
                var node = TakeNext();
                if (node == headSentinel) // That's the tail of the list.
                {
                    ReleaseSlot();
                    return;
                }
                Invoke(node);
            }
        }

        private void Invoke(Node node)
        {
            try
            {
                if (!node.Start())
                {
                    // The node's continuation finishes this action, which keeps the execution pending until it runs.
                    return;
                }
            }
            catch (Exception e)
            {
                RecordException(e);
            }
            ReleaseSlot();
        }

        private void OnAsyncActionComplete()
        {
            ReleaseSlot();
            // With limited async concurrency, the threads stop taking queued actions when the limit is reached,
            // so the thread that completes an action continues with the queue in their place.
            if (isAsyncConcurrencyLimited)
            {
                StartQueuedActions();
            }
            OnWorkerComplete();
        }

        private bool TryReserveSlot()
        {
            if (!isAsyncConcurrencyLimited)
            {
                return true;
            }
            int count;
            do
            {
                count = Volatile.Read(ref inFlightCount);
                if (count >= maxAsyncConcurrency)
                {
                    return false;
                }
            } while (Interlocked.CompareExchange(ref inFlightCount, count + 1, count) != count);
            return true;
        }

        private void ReleaseSlot()
        {
            if (isAsyncConcurrencyLimited)
            {
                Interlocked.Decrement(ref inFlightCount);
            }
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
            => source.GetStatus(token);

        void IValueTaskSource.OnCompleted(Action<object> continuation, object state, short token, ValueTaskSourceOnCompletedFlags flags)
            => source.OnCompleted(continuation, state, token, flags);

        void IValueTaskSource.GetResult(short token)
        {
            try
            {
                source.GetResult(token);
            }
            finally
            {
                Reset();
            }
        }

        private void Reset()
        {
            headSentinel.next = oldSentinelNext;
            exceptions = null;
            callerNode = initialCallerNode;
            isExecuting = false;
            source.Reset();
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            throw new NotImplementedException();
        }
    }
}