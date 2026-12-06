using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Seastrap.Utility
{
    /// <summary>
    /// A cross-process named mutex with a timeout.
    ///
    /// Mutex ownership is thread-affine on Windows: only the thread that
    /// acquired the mutex may release it. Callers here routinely hold the
    /// lock across awaits (e.g. the update check), so acquisition and
    /// release cannot be assumed to happen on the same thread — releasing
    /// from a different thread throws, and disposing the handle instead
    /// leaves the mutex owned by a thread-pool thread that may live for
    /// the rest of the process, wedging the lock for every other process.
    /// Acquisition and release therefore both happen on one dedicated
    /// thread owned by this lock.
    /// </summary>
    public class InterProcessLock : IDisposable
    {
        public bool IsAcquired { get; private set; }

        private readonly ManualResetEventSlim _acquireDone = new(false);
        private readonly ManualResetEventSlim _releaseRequested = new(false);
        private Thread? _ownerThread;
        private int _disposed;

        public InterProcessLock(string name) : this(name, TimeSpan.Zero) { }

        public InterProcessLock(string name, TimeSpan timeout)
        {
            _ownerThread = new Thread(() =>
            {
                using var mutex = new Mutex(false, "Seastrap-" + name);

                bool acquired;

                try
                {
                    acquired = mutex.WaitOne(timeout);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                IsAcquired = acquired;
                _acquireDone.Set();

                if (!acquired)
                    return;

                _releaseRequested.Wait();

                try
                {
                    mutex.ReleaseMutex();
                }
                catch (Exception ex)
                {
                    App.Logger.WriteLine("InterProcessLock", $"Failed to release the '{name}' lock");
                    App.Logger.WriteException("InterProcessLock", ex);
                }
            })
            {
                IsBackground = true,
                Name = $"InterProcessLock-{name}"
            };

            _ownerThread.Start();
            _acquireDone.Wait();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (IsAcquired)
            {
                _releaseRequested.Set();
                IsAcquired = false;

                // wait for the owner thread to actually release the mutex
                // so a following acquisition in this process (or another
                // one) does not race the release
                _ownerThread?.Join(TimeSpan.FromSeconds(5));
            }

            _acquireDone.Dispose();
            _releaseRequested.Dispose();

            GC.SuppressFinalize(this);
        }
    }
}
