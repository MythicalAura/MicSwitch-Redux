using System;
using System.Reactive.Concurrency;
using PoeShared.Logging;

namespace MicSwitch.Modularity
{
    /// <summary>
    ///     Schedules the capped-backoff retry of a config-save drain whose save threw: the
    ///     re-queued edits would otherwise wait for the next user edit or reload to be persisted
    ///     (the throttle window whose drain failed is consumed by that failure), and an app exit
    ///     before then loses them. Each failed attempt schedules the next one; after the last
    ///     delay the budget is exhausted and the edits stay in the buffer until the next user
    ///     edit, reload or the exit flush.
    ///     Not thread-safe by design, like the save buffers it serves: attempts are scheduled
    ///     from the failure catch and fire on the UI scheduler.
    /// </summary>
    internal sealed class ConfigSaveRetry : IDisposable
    {
        // 1s, 2s, 4s, 8s, 16s: long enough to outlast transient glitches (a file lock held by an
        // antivirus scan, a momentarily busy disk), bounded enough that a permanently broken
        // provider logs five warnings and then waits for the next user action instead of warning
        // every second for the lifetime of the app
        private static readonly TimeSpan[] RetryDelays =
        {
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8),
            TimeSpan.FromSeconds(16)
        };

        private readonly IScheduler scheduler;
        private readonly Action retryDrain;
        private readonly IFluentLog log;
        private IDisposable scheduled;
        private int attempts;

        public ConfigSaveRetry(IScheduler scheduler, Action retryDrain, IFluentLog log)
        {
            this.scheduler = scheduler;
            this.retryDrain = retryDrain;
            this.log = log;
        }

        /// <summary>
        ///     Schedules the next delayed retry after a failed drain; a no-op once the attempt
        ///     budget is exhausted (the caller's re-queued edits stay in the buffer)
        /// </summary>
        public void ScheduleNextAttempt()
        {
            if (attempts >= RetryDelays.Length)
            {
                return;
            }

            var delay = RetryDelays[attempts];
            attempts++;
            scheduled?.Dispose();
            scheduled = scheduler.Schedule(Unit.Default, delay, (s, state) =>
            {
                try
                {
                    retryDrain();
                }
                catch (Exception e)
                {
                    log.Debug("Failed to run the delayed config-save retry", e);
                }

                return Disposable.Empty;
            });
        }

        /// <summary>
        ///     Resets the attempt budget and cancels a pending retry after a successful drain
        ///     save: the buffer is empty, so a retry would be a no-op anyway
        /// </summary>
        public void Reset()
        {
            attempts = 0;
            Cancel();
        }

        /// <summary>Cancels a pending retry without touching the budget.</summary>
        public void Cancel()
        {
            scheduled?.Dispose();
            scheduled = null;
        }

        public void Dispose()
        {
            Cancel();
        }
    }
}