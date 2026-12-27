using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Threading;
using MicSwitch.Modularity;
using Moq;
using NUnit.Framework;
using PoeShared.Logging;
using Shouldly;

namespace MicSwitch.Tests.Modularity
{
    /// <summary>
    ///     Tests for <see cref="ConfigSaveRetry"/>'s capped-backoff schedule on a virtual-time
    ///     scheduler: the delays, the attempt budget and the cancellation. The wiring into the
    ///     save pipelines (a failed drain schedules the next attempt, a successful one resets the
    ///     budget) is covered by the view-model fixtures with the real delays.
    /// </summary>
    [TestFixture]
    public class ConfigSaveRetryFixture
    {
        private static readonly TimeSpan[] Delays =
        {
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4),
            TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)
        };

        private VirtualScheduler scheduler;
        private List<TimeSpan> firedAt;
        private ConfigSaveRetry retry;

        [SetUp]
        public void SetUp()
        {
            scheduler = new VirtualScheduler();
            firedAt = new List<TimeSpan>();
            retry = new ConfigSaveRetry(scheduler, () => firedAt.Add(scheduler.Now - scheduler.Start), new Mock<IFluentLog>().Object);
        }

        [Test]
        public void ShouldScheduleRetriesWithCappedBackoff()
        {
            // each attempt schedules the next when it fires (and fails), so the schedule calls
            // interleave with the clock advances: 1s, then +2s, +4s, +8s and +16s
            var elapsed = TimeSpan.Zero;
            for (var i = 0; i < Delays.Length; i++)
            {
                retry.ScheduleNextAttempt();
                elapsed += Delays[i];
                scheduler.AdvanceTo(elapsed);
                firedAt.Count.ShouldBe(i + 1);
            }

            firedAt.ShouldBe(new[]
            {
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7),
                TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(31)
            });
        }

        [Test]
        public void ShouldStopRetryingOnceTheBudgetIsExhausted()
        {
            var elapsed = TimeSpan.Zero;
            for (var i = 0; i < Delays.Length; i++)
            {
                retry.ScheduleNextAttempt();
                elapsed += Delays[i];
                scheduler.AdvanceTo(elapsed);
            }

            // the sixth failure schedules nothing: the re-queued edits stay in the buffer until
            // the next user edit, reload or the exit flush
            retry.ScheduleNextAttempt();
            scheduler.AdvanceTo(elapsed.Add(TimeSpan.FromMinutes(1)));
            firedAt.Count.ShouldBe(Delays.Length);
        }

        [Test]
        public void ShouldResetTheBudgetAfterASuccessfulSave()
        {
            retry.ScheduleNextAttempt();
            scheduler.AdvanceTo(TimeSpan.FromSeconds(1));
            firedAt.Count.ShouldBe(1);

            // the retry's drain succeeded: the budget resets, so a later failure retries from
            // the first (shortest) delay again
            retry.Reset();
            retry.ScheduleNextAttempt();
            scheduler.AdvanceTo(TimeSpan.FromSeconds(2));
            firedAt.Count.ShouldBe(2);
            firedAt[1].ShouldBe(TimeSpan.FromSeconds(2));
        }

        [Test]
        public void ShouldCancelAPendingRetry()
        {
            retry.ScheduleNextAttempt();
            retry.Cancel();
            scheduler.AdvanceTo(TimeSpan.FromMinutes(1));
            firedAt.ShouldBeEmpty();
        }

        /// <summary>
        ///     Virtual-time <see cref="IScheduler"/>: items run only when the test advances the
        ///     clock, so the backoff schedule is verified deterministically without real-time
        ///     waits (the Rx package in use does not ship a TestScheduler)
        /// </summary>
        private sealed class VirtualScheduler : IScheduler
        {
            private readonly List<ScheduledItem> items = new();
            private int orderCounter;

            public DateTimeOffset Now { get; private set; }

            public IDisposable Schedule(Action action)
            {
                return Schedule(Unit.Default, TimeSpan.Zero, (s, state) =>
                {
                    action();
                    return Disposable.Empty;
                });
            }

            public IDisposable Schedule(Func<IScheduler, IDisposable> action)
            {
                return Schedule(Unit.Default, TimeSpan.Zero, (s, state) => action(s));
            }

            public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action)
            {
                return Schedule(state, TimeSpan.Zero, action);
            }

            public IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action)
            {
                return Schedule(state, Now.Add(dueTime), action);
            }

            public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime, Func<IScheduler, TState, IDisposable> action)
            {
                var item = new ScheduledItem(dueTime, orderCounter++, s => action(s, state));
                items.Add(item);
                return item;
            }

            /// <summary>The clock's starting point: advances are measured from it.</summary>
            public DateTimeOffset Start { get; }

            /// <summary>
            ///     Runs every item due at or before the target (in due, then insertion order);
            ///     items scheduled by a running item are run too when they fall due inside the
            ///     advance, so a schedule-when-fired chain works like the real backoff
            /// </summary>
            public void AdvanceTo(TimeSpan target)
            {
                var targetClock = Start.Add(target);
                while (true)
                {
                    // pick the single earliest due item, remove it, then run it: items the run
                    // schedules join the list and are considered on the next iteration (an item
                    // left in the list would be picked again forever)
                    var next = items
                        .Where(x => !x.IsDisposed && x.Due <= targetClock)
                        .OrderBy(x => x.Due)
                        .ThenBy(x => x.Order)
                        .FirstOrDefault();
                    if (next == null)
                    {
                        break;
                    }
                    items.Remove(next);

                    Now = next.Due;
                    next.Run(this);
                }

                Now = targetClock;
            }

            private sealed class ScheduledItem : IDisposable
            {
                private readonly Func<IScheduler, IDisposable> run;
                private bool disposed;

                public ScheduledItem(DateTimeOffset due, int order, Func<IScheduler, IDisposable> run)
                {
                    Due = due;
                    Order = order;
                    this.run = run;
                }

                public DateTimeOffset Due { get; }

                public int Order { get; }

                public bool IsDisposed => disposed;

                public void Run(IScheduler scheduler)
                {
                    if (disposed)
                    {
                        return;
                    }

                    run(scheduler);
                }

                public void Dispose()
                {
                    disposed = true;
                }
            }
        }
    }
}