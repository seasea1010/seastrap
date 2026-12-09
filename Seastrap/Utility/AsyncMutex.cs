namespace Seastrap.Utility
{
    // https://gist.github.com/dfederm/35c729f6218834b764fa04c219181e4e
    //
    // One acquire/release cycle per instance. The previous version had
    // three ways to hang or crash its caller:
    //  - the worker task was started with the caller's cancellation
    //    token, so a token cancelled before the task started meant the
    //    lambda never ran and the returned task never completed;
    //  - the lambda read _releaseEvent/_cancellationTokenSource fields
    //    instead of locals, so a second AcquireAsync overwrote the first
    //    cycle's state underneath it;
    //  - DisposeAsync was not idempotent (setting a disposed
    //    ManualResetEventSlim throws).

    public sealed class AsyncMutex : IAsyncDisposable
    {
        private readonly bool _initiallyOwned;
        private readonly string _name;
        private readonly object _lock = new();
        private Task? _mutexTask;
        private ManualResetEventSlim? _releaseEvent;
        private CancellationTokenSource? _cancellationTokenSource;
        private bool _disposed;
        private bool _releaseRequestedBeforeAcquire;

        public AsyncMutex(bool initiallyOwned, string name)
        {
            _initiallyOwned = initiallyOwned;
            _name = name;
        }

        public Task AcquireAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var taskCompletionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseEvent = new ManualResetEventSlim();
            var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            lock (_lock)
            {
                if (_disposed)
                {
                    releaseEvent.Dispose();
                    cancellationTokenSource.Dispose();
                    throw new ObjectDisposedException(nameof(AsyncMutex));
                }

                if (_mutexTask is not null)
                {
                    releaseEvent.Dispose();
                    cancellationTokenSource.Dispose();
                    throw new InvalidOperationException("AsyncMutex supports one acquire/release cycle per instance.");
                }

                _releaseEvent = releaseEvent;
                _cancellationTokenSource = cancellationTokenSource;

                // ReleaseAsync ran before AcquireAsync: honour it
                // instead of parking the worker until a second
                // release that may never come
                if (_releaseRequestedBeforeAcquire)
                    releaseEvent.Set();
            }

            // Putting all mutex manipulation in its own task as it doesn't work in async contexts.
            // Deliberately started without the cancellation token: the
            // lambda itself observes cancellation while waiting, and a
            // task cancelled before it starts would orphan the
            // TaskCompletionSource and hang the caller forever.
            Task mutexTask = Task.Factory.StartNew(
                () =>
                {
                    try
                    {
                        CancellationToken token = cancellationTokenSource.Token;
                        using var mutex = new Mutex(_initiallyOwned, _name);

                        // initiallyOwned grants ownership to this
                        // worker thread at creation; waiting on the
                        // mutex again would take it a second time
                        // (recursion count 2) and the single
                        // ReleaseMutex below would leave it owned
                        // until this thread exits
                        if (!_initiallyOwned)
                        {
                            try
                            {
                                // Wait for either the mutex to be acquired, or cancellation
                                if (WaitHandle.WaitAny(new WaitHandle[] { mutex, token.WaitHandle }) != 0)
                                {
                                    taskCompletionSource.TrySetCanceled(token);
                                    return;
                                }
                            }
                            catch (AbandonedMutexException)
                            {
                                // Abandoned by another process, we acquired it.
                            }
                        }

                        taskCompletionSource.TrySetResult();

                        // Wait until the release call. If ReleaseAsync ran
                        // before acquisition completed, the event is
                        // already set and this returns immediately.
                        releaseEvent.Wait();

                        mutex.ReleaseMutex();
                    }
                    catch (OperationCanceledException)
                    {
                        taskCompletionSource.TrySetCanceled(cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        taskCompletionSource.TrySetException(ex);
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            lock (_lock)
                _mutexTask = mutexTask;

            return taskCompletionSource.Task;
        }

        public async Task ReleaseAsync()
        {
            Task? mutexTask;
            ManualResetEventSlim? releaseEvent;

            lock (_lock)
            {
                mutexTask = _mutexTask;
                releaseEvent = _releaseEvent;

                if (releaseEvent is null)
                    _releaseRequestedBeforeAcquire = true;
            }

            try
            {
                releaseEvent?.Set();
            }
            catch (ObjectDisposedException)
            {
                // already disposed; nothing left to release
            }

            if (mutexTask is not null)
                await mutexTask;
        }

        public async ValueTask DisposeAsync()
        {
            CancellationTokenSource? cancellationTokenSource;
            ManualResetEventSlim? releaseEvent;

            lock (_lock)
            {
                if (_disposed)
                    return;

                _disposed = true;
                cancellationTokenSource = _cancellationTokenSource;
                releaseEvent = _releaseEvent;
            }

            // Ensure the mutex task stops waiting for any acquire
            try
            {
                cancellationTokenSource?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // Ensure the mutex is released
            await ReleaseAsync();

            releaseEvent?.Dispose();
            cancellationTokenSource?.Dispose();
        }
    }
}
