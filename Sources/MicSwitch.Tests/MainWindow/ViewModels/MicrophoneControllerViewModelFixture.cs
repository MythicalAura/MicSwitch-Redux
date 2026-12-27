using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Threading;
using System.Windows.Input;
using MicSwitch.MainWindow.Models;
using MicSwitch.MainWindow.ViewModels;
using MicSwitch.Modularity;
using MicSwitch.Services;
using Moq;
using NUnit.Framework;
using PoeShared.Audio.Models;
using PoeShared.Modularity;
using PoeShared.Prism;
using PoeShared.Scaffolding;
using PoeShared.UI;
using Shouldly;

namespace MicSwitch.Tests.MainWindow.ViewModels
{
    /// <summary>
    ///     Integration tests for <see cref="MicrophoneControllerViewModel"/>'s config save
    ///     pipelines, driven through the real reactive machinery (faked config providers whose
    ///     listenables replay and cascade like the real ones, a fake device controller and real
    ///     hotkey editors). The scenarios are the ones a 250 ms debounce window makes possible:
    ///     an edit that races a deliberate reset, a device switch away-and-back inside the
    ///     window, a stale emission made while a switch's reload is still pending, and edits made
    ///     across a reload whose flush save fails.
    ///     Ordering is deterministic on two axes:
    ///     - Construction: the VM subscribes to config listenables whose replays are delivered on
    ///       the UI scheduler (ObserveOn) and can cascade into reloads. <see cref="SettleUi"/>
    ///       runs barrier items after that work and waits for each, so the scheduler is idle - and
    ///       no replay can clobber - before the test body assigns <see cref="MicrophoneControllerViewModel.DeviceId"/>.
    ///     - Within a test: an operation that changes the selected device queues reloads on the
    ///       scheduler; the operations that depend on them (an edit made after a switch) are
    ///       scheduled from inside the switching item, so they are queued after those reloads and
    ///       run after them - the ordering the single UI thread gives in production.
    ///     The one remaining real-time dependency is the production throttle's drain: Throttle
    ///     debounces on a real-time timer (CurrentThreadScheduler) that no test scheduler can
    ///     virtualize, so positive assertions poll for the resulting config state
    ///     (<see cref="WaitUntil"/>) and negative ones wait out the debounce window.
    /// </summary>
    [TestFixture]
    [Apartment(ApartmentState.STA)]
    public class MicrophoneControllerViewModelFixture
    {
        // Polling cadence and ceiling for positive assertions: the drain lands ~250 ms after the
        // last capture, so the ceiling is generous and the wait normally returns much sooner
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);
        private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(3);

        // Ceiling for retry-dependent assertions: the first capped-backoff retry fires ~1 s
        // after the failed drain (~1.25 s after the edit), so the wait leaves generous headroom
        // for a busy CI runner while still failing promptly if the retry never comes
        private static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(8);

        // Bounded wait for negative assertions: a wrongly-captured edit would reach the throttle
        // and drain within the debounce window, so waiting past it proves the capture never happened
        private static readonly TimeSpan DebounceMargin = TimeSpan.FromMilliseconds(500);

        // Barriers run after construction to flush the listenable replays and the reloads they
        // cascade into. A replay queues its reloads while it runs, so more than one barrier is
        // scheduled - each waits for the previous one, flushing one cascade level at a time
        private const int ConstructorCascadeBarriers = 5;

        private ReadOnlyObservableCollectionEx<MMDeviceId> devices;
        private FakeConfigProvider<MicSwitchConfig> configProvider;
        private FakeConfigProvider<MicSwitchHotkeyConfig> hotkeyConfigProvider;
        private TestDeviceControllerEx deviceController;
        private EventLoopScheduler uiScheduler;
        private MicrophoneControllerViewModel vm;

        private MMDeviceId deviceA;
        private MMDeviceId deviceB;

        [SetUp]
        public void SetUp()
        {
            deviceA = new MMDeviceId("device-a", "Device A");
            deviceB = new MMDeviceId("device-b", "Device B");

            devices = new ReadOnlyObservableCollectionEx<MMDeviceId>();

            var deviceProvider = new Mock<IMMCaptureDeviceProvider>();
            deviceProvider.SetupGet(x => x.Devices).Returns(devices);

            deviceController = new TestDeviceControllerEx();
            var deviceControllerFactory = new Mock<IFactory<IMMDeviceControllerEx, IMMDeviceProvider>>();
            deviceControllerFactory
                .Setup(x => x.Create(It.IsAny<IMMDeviceProvider>()))
                .Returns(deviceController);

            var hotkeyTrackerFactory = new Mock<IFactory<IHotkeyTracker>>();

            var hotkeyConverter = new Mock<IHotkeyConverter>();
            hotkeyConverter
                .Setup(x => x.ConvertFromString(It.IsAny<string>()))
                .Returns((string text) =>
                {
                    if (string.IsNullOrWhiteSpace(text) || text == "None" ||
                        !Enum.TryParse<Key>(text, out var key))
                    {
                        return HotkeyGesture.Empty;
                    }

                    return new HotkeyGesture(key);
                });
            hotkeyConverter
                .Setup(x => x.ConvertToString(It.IsAny<HotkeyGesture>()))
                .Returns((HotkeyGesture gesture) => gesture.IsEmpty ? "None" : gesture.Key.ToString());

            var hotkeyEditorFactory = new Mock<IFactory<IHotkeyEditorViewModel>>();
            hotkeyEditorFactory
                .Setup(x => x.Create())
                .Returns(() => new HotkeyEditorViewModel(hotkeyConverter.Object));

            configProvider = new FakeConfigProvider<MicSwitchConfig>();
            hotkeyConfigProvider = new FakeConfigProvider<MicSwitchHotkeyConfig>();

            // The VM's commands (CommandWrapper) marshal their canExecute observable through the
            // app-level redirect scheduler; the app registers it at startup, tests register a
            // harmless inline one once per process
            if (!SchedulerProvider.Instance.TryGet(WellKnownSchedulers.RedirectToUI, out _))
            {
                SchedulerProvider.Instance.Add(WellKnownSchedulers.RedirectToUI, CurrentThreadScheduler.Instance);
            }

            uiScheduler = new EventLoopScheduler();
            vm = new MicrophoneControllerViewModel(
                deviceProvider.Object,
                deviceControllerFactory.Object,
                hotkeyTrackerFactory.Object,
                hotkeyEditorFactory.Object,
                configProvider,
                hotkeyConfigProvider,
                uiScheduler);

            // Flush the constructor's listenable replays (and the reloads they cascade into) before
            // the test body touches the VM, so a replay can't clobber the test's device selection
            SettleUi();
        }

        [TearDown]
        public void TearDown()
        {
            vm?.Dispose();
            deviceController?.Dispose();
            devices?.Dispose();
            uiScheduler?.Dispose();
        }

        /// <summary>
        ///     Runs barrier items on the UI scheduler and waits for each, flushing the constructor's
        ///     asynchronous listenable replays and the reloads they cascade into. After it returns the
        ///     scheduler is idle, so the test body can assign the selected device without racing a
        ///     replay that would overwrite it (and re-arm the transition guards).
        /// </summary>
        private void SettleUi()
        {
            for (var i = 0; i < ConstructorCascadeBarriers; i++)
            {
                using var barrier = new ManualResetEventSlim(false);
                uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
                {
                    barrier.Set();
                    return Disposable.Empty;
                });

                // fail loudly instead of proceeding racy: a timed-out barrier means the
                // scheduler never drained the queued work, so a replay could still clobber
                barrier.Wait(TimeSpan.FromSeconds(5))
                    .ShouldBeTrue("the UI scheduler did not finish the constructor's queued work in time");
            }
        }

        /// <summary>
        ///     Polls until the condition holds (or the timeout elapses). Used to synchronize a
        ///     positive assertion with the throttle's real-time drain instead of sleeping a fixed
        ///     amount: the wait returns as soon as the expected config state lands.
        /// </summary>
        private static void WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
        {
            var ceiling = timeout ?? DrainTimeout;
            var stopwatch = Stopwatch.StartNew();
            while (!condition() && stopwatch.Elapsed < ceiling)
            {
                Thread.Sleep(PollInterval);
            }
        }

        [Test]
        public void ShouldNotResurrectWipedBindingsFromAnEditPendingAtResetTime()
        {
            // the config already holds an entry for device A, so the reset has something to wipe
            var initial = new MicSwitchHotkeyConfig();
            initial.DeviceHotkeys[deviceA.LineId] = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "M" }
            };
            hotkeyConfigProvider.Replace(initial);
            vm.DeviceId = deviceA;

            // the edit is marshalled onto the UI scheduler: the reload the DeviceId assignment
            // queued runs first (earlier due time), so the editors are populated before the edit,
            // and the edit is captured before the reset item (queued after it) runs
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                return Disposable.Empty;
            });

            // reset before the drain fires: the pending snapshot must not survive to recreate
            // the entry the reset just wiped
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.ResetAllHotkeysCommand.Execute(null);
                return Disposable.Empty;
            });

            // wait out the debounce window: the edit's drain must find the buffer cleared by the
            // reset and therefore must not resurrect the wiped entry
            Thread.Sleep(DebounceMargin);

            // only the reset saved; the stale snapshot must not have resurrected the entry
            hotkeyConfigProvider.SaveCount.ShouldBe(1);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldBeEmpty();
        }

        [Test]
        public void ShouldKeepBothEditsWhenSwitchingAwayAndBackWithinTheDebounceWindow()
        {
            vm.DeviceId = deviceA;

            // edit 1 on A: captured, its drain sits inside the throttle window
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.M);
                return Disposable.Empty;
            });

            // switch away and back before the drain fires: the reloads the switch queues must
            // flush the pending edit first, so switching back re-populates the editors from
            // the fresh config instead of the stale one. Edit 2 is queued from inside the
            // switch item - after the reloads that item queues - so it runs after them (the
            // switch's guard has cleared by then), exactly like a user edit made after the
            // switch completed
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.DeviceId = deviceB;
                vm.DeviceId = deviceA;
                uiScheduler.Schedule(Unit.Default, (scheduler2, state2) =>
                {
                    // edit 2 on A: its capture reads the whole UI - with the flush in place the
                    // first edit is back in the editors, so the snapshot keeps both
                    vm.HotkeyToggle.Key = new HotkeyGesture(Key.N);
                    return Disposable.Empty;
                });

                return Disposable.Empty;
            });

            // poll for the drained result: both edits land under A once the throttle drain fires
            WaitUntil(() =>
                hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceA.LineId, out var entry) &&
                entry.Hotkey.Key == "M" && entry.HotkeyForToggle.Key == "N");

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceA.LineId);
            var result = hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceA.LineId];
            result.Hotkey.Key.ShouldBe("M");
            result.HotkeyForToggle.Key.ShouldBe("N");
        }

        [Test]
        public void ShouldSkipStaleCapturesMadeWhileTheDeviceSwitchReloadIsStillPending()
        {
            // Occupy the UI scheduler with an item that blocks until the test releases it: the
            // reloads the device switch queues cannot run, so the switch-in-flight flag is
            // guaranteed to still be set when the stale emission below fires (without the
            // blocker the outcome would depend on a sub-millisecond scheduling race)
            using var release = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                release.Wait(TimeSpan.FromSeconds(10));
                return Disposable.Empty;
            });

            vm.DeviceId = deviceB;
            // the editors still show the previous (empty) state - this emission is a stale-
            // device edit and must not be captured under device B's key. It is a direct
            // (synchronous) emission on purpose: the guard filters it where it fires, while
            // the blocker keeps the reload - and with it the flag - pending
            vm.Hotkey.Key = new HotkeyGesture(Key.M);
            release.Set();

            // let the blocker finish and the queued reloads run; wait out the debounce window so
            // that had the stale emission reached the throttle it would have drained by now (it
            // never should), leaving the config clean
            Thread.Sleep(DebounceMargin);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldNotContainKey(deviceB.LineId);
        }

        [Test]
        public void ShouldKeepCapturingHotkeyEditsWhenTheReloadFlushSaveThrows()
        {
            // the config already holds an entry for A, so the flush's save has something to write
            var initial = new MicSwitchHotkeyConfig();
            initial.DeviceHotkeys[deviceA.LineId] = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "M" }
            };
            hotkeyConfigProvider.Replace(initial);
            vm.DeviceId = deviceA;

            // edit 1 on A: captured, its save sits in the buffer
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                return Disposable.Empty;
            });

            // the next save fails: the switch's reload flush drains edit 1 and its save throws.
            // SubscribeSafe only logs and swallows, so unless the reload clears the
            // switch-in-flight flag in a finally, the flag stays stuck and every later edit
            // is silently dropped
            hotkeyConfigProvider.ThrowOnNextSave = true;

            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.DeviceId = deviceB;
                // edit 2 is queued from inside the switch item: it runs after the switch's
                // (failing) reload - like a user edit made after the switch completed - and no
                // successful reload between them could clear the flag
                uiScheduler.Schedule(Unit.Default, (scheduler2, state2) =>
                {
                    vm.HotkeyToggle.Key = new HotkeyGesture(Key.OemPlus);
                    return Disposable.Empty;
                });

                return Disposable.Empty;
            });

            // poll for the drained result: edit 2 lands under B once the throttle drain fires
            WaitUntil(() =>
                hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceB.LineId, out var entry) &&
                entry.HotkeyForToggle.Key == "OemPlus");

            // edit 2 must have been captured and saved despite the failed flush before it
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceB.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceB.LineId].HotkeyForToggle.Key
                .ShouldBe("OemPlus");

            // edit 1 must not be lost by the failed flush: it was re-queued and the same drain
            // that saved edit 2 persisted it under A
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceA.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceA.LineId].Hotkey.Key.ShouldBe("N");

            // no cross-device contamination: B's untouched slots stay unbound ("None"). Without
            // the failure-tolerant flush the reload skipped loading B's (empty) state after the
            // throwing save, so the editors still showed A's Hotkey = N and edit 2's capture
            // snapshotted it into B's entry
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceB.LineId].Hotkey.Key.ShouldBe("None");

            // exactly one successful save: the failed flush never reached the provider and the
            // final drain persisted both edits. A missed injection (edit 1's throttle drain won
            // a >250 ms scheduler-stall race and saved before the flag was armed) would show up
            // as two saves - a loud failure instead of a silent path swap
            hotkeyConfigProvider.SaveCount.ShouldBe(1);
        }

        [Test]
        public void ShouldKeepCapturingModeEditsWhenTheReloadFlushSaveThrows()
        {
            vm.DeviceId = deviceA;

            // edit 1 on A (the default mode is ToggleMute): captured, its save sits in the buffer
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.MuteMode = MuteMode.PushToTalk;
                return Disposable.Empty;
            });

            // the next save fails: the switch's mode reload flush drains edit 1 and its save
            // throws (SubscribeSafe swallows it). Without a finally that clears
            // isModeReloadPending the flag stays stuck and later edits are dropped
            hotkeyConfigProvider.ThrowOnNextSave = true;

            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.DeviceId = deviceB;
                uiScheduler.Schedule(Unit.Default, (scheduler2, state2) =>
                {
                    // edit 2 on B: differs from both the stale UI value (PushToTalk - the failed
                    // reload never applied B's settings) and the global default, so the capture
                    // fires and the drain stores a per-device override
                    vm.MuteMode = MuteMode.PushToMute;
                    return Disposable.Empty;
                });

                return Disposable.Empty;
            });

            // poll for the drained result: B's per-device mode override lands once the drain fires
            WaitUntil(() =>
                hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceB.LineId, out var entry) &&
                entry.MuteMode == MuteMode.PushToMute);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceB.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceB.LineId].MuteMode
                .ShouldBe(MuteMode.PushToMute);

            // edit 1 must not be lost by the failed flush: it was re-queued and the same drain
            // that saved edit 2 persisted it as A's per-device override
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceA.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceA.LineId].MuteMode
                .ShouldBe(MuteMode.PushToTalk);

            // the global default stays untouched: a per-device edit must not leak into it
            hotkeyConfigProvider.ActualConfig.MuteMode.ShouldBe(MuteMode.ToggleMute);

            // exactly one successful save (same missed-injection detection as the hotkey test)
            hotkeyConfigProvider.SaveCount.ShouldBe(1);
        }

        [Test]
        public void ShouldRetryRequeuedEditsAfterAFailedDrainWithoutAnyFurtherEvent()
        {
            vm.DeviceId = deviceA;

            // the next save fails: armed before the edit is scheduled so the edit's throttle
            // drain cannot win a scheduler-stall race and save before the injection is in place.
            // The failed drain consumed the window, so the re-queued edit has no remaining
            // trigger to be persisted - without the capped-backoff retry it would sit in memory
            // until the next edit or reload
            hotkeyConfigProvider.ThrowOnNextSave = true;

            // edit 1 on A: captured; its throttle window opens
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                return Disposable.Empty;
            });

            // no further edit, no switch: the retry must persist the edit on its own
            WaitUntil(() =>
                hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceA.LineId, out var entry) &&
                entry.Hotkey.Key == "N", RetryTimeout);

            // the injected failure was consumed and the retry's drain was the only successful
            // save: a missed injection would leave the flag armed or show a second save
            hotkeyConfigProvider.ThrowOnNextSave.ShouldBeFalse();
            hotkeyConfigProvider.SaveCount.ShouldBe(1);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys
                .TryGetValue(deviceA.LineId, out var saved)
                .ShouldBeTrue("the re-queued edit should have been retried and saved without any further edit");
            saved.Hotkey.Key.ShouldBe("N");
        }

        [Test]
        public void ShouldRetryRequeuedModeEditsAfterAFailedDrainWithoutAnyFurtherEvent()
        {
            vm.DeviceId = deviceA;

            // armed before the edit is scheduled so the drain cannot race past the injection
            hotkeyConfigProvider.ThrowOnNextSave = true;

            // edit 1 on A (the default mode is ToggleMute): captured; its throttle window opens
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.MuteMode = MuteMode.PushToTalk;
                return Disposable.Empty;
            });

            // the window's drain fails: the re-queued edit has no remaining trigger without a retry
            WaitUntil(() =>
                hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceA.LineId, out var entry) &&
                entry.MuteMode == MuteMode.PushToTalk, RetryTimeout);

            // the injected failure was consumed and the retry's drain was the only successful
            // save: a missed injection would leave the flag armed or show a second save
            hotkeyConfigProvider.ThrowOnNextSave.ShouldBeFalse();
            hotkeyConfigProvider.SaveCount.ShouldBe(1);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys
                .TryGetValue(deviceA.LineId, out var saved)
                .ShouldBeTrue("the re-queued mode edit should have been retried and saved without any further edit");
            saved.MuteMode.ShouldBe(MuteMode.PushToTalk);

            // the global default stays untouched: a per-device edit must not leak into it
            hotkeyConfigProvider.ActualConfig.MuteMode.ShouldBe(MuteMode.ToggleMute);
        }

        [Test]
        public void ShouldSelfRetryFlushFailureThroughTheOpenThrottleWindow()
        {
            // the config already holds an entry for A, so the flush's save has something to write
            var initial = new MicSwitchHotkeyConfig();
            initial.DeviceHotkeys[deviceA.LineId] = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "M" }
            };
            hotkeyConfigProvider.Replace(initial);
            vm.DeviceId = deviceA;

            // edit 1 on A, the failure injection and the switch to B happen inside one UI work
            // item: the reload items the switch queues run right after it - before the 250 ms
            // throttle window opened by the edit can expire - so the switch's reload flush
            // deterministically drains edit 1 into the injected failure (re-queueing it), with
            // no further edit or switch afterwards
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                hotkeyConfigProvider.ThrowOnNextSave = true;
                vm.DeviceId = deviceB;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + injection + switch work item in time");

            // the window opened by edit 1's capture is still open when the flush fails, so its
            // expiry drain re-saves the re-queued edit without any further event (the capped
            // backoff retry scheduled by the failure is a no-op afterwards - the buffer is empty)
            WaitUntil(() =>
                hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceA.LineId, out var entry) &&
                entry.Hotkey.Key == "N");

            hotkeyConfigProvider.ThrowOnNextSave.ShouldBeFalse();
            hotkeyConfigProvider.SaveCount.ShouldBe(1);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys
                .TryGetValue(deviceA.LineId, out var saved)
                .ShouldBeTrue();
            saved.Hotkey.Key.ShouldBe("N");
        }

        [Test]
        public void ShouldFlushPendingEditsOnExit()
        {
            vm.DeviceId = deviceA;

            // Capture a hotkey edit and a mode edit, then flush in the same UI work item before
            // the 250 ms throttle window can drain them: the exit flush must persist both
            // synchronously, because the throttle timers never get to run after exit
            bool? hotkeyPersisted = null;
            bool? modePersisted = null;
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                vm.MuteMode = MuteMode.PushToTalk;

                vm.FlushPendingEdits();

                // asserted inside the work item: a poll after it could just be the throttle's
                // own 250 ms drain, not the exit flush
                var hasEntry = hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceA.LineId, out var entry);
                hotkeyPersisted = hasEntry && entry.Hotkey.Key == "N";
                modePersisted = hasEntry && entry.MuteMode == MuteMode.PushToTalk;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + flush work item in time");
            hotkeyPersisted.ShouldBe(true);
            modePersisted.ShouldBe(true);
        }

        [Test]
        public void ShouldFlushPendingEditsOnExitWhenOneSaveFailsTransiently()
        {
            vm.DeviceId = deviceA;

            // one-shot failure injection: the first exit-flush save (hotkey bindings) throws,
            // the mode save then succeeds and clones a config without the re-queued hotkey edit.
            // The exit flush's retry pass must persist the hotkey edit on top of that config
            bool? hotkeyPersisted = null;
            bool? modePersisted = null;
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                vm.MuteMode = MuteMode.PushToTalk;
                hotkeyConfigProvider.ThrowOnNextSave = true;

                vm.FlushPendingEdits();

                var hasEntry = hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(deviceA.LineId, out var entry);
                hotkeyPersisted = hasEntry && entry.Hotkey.Key == "N";
                modePersisted = hasEntry && entry.MuteMode == MuteMode.PushToTalk;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + flush work item in time");
            hotkeyPersisted.ShouldBe(true);
            modePersisted.ShouldBe(true);
            // the injected failure was consumed by the first pass; the mode save and the retry
            // pass's hotkey save were the two successful saves
            hotkeyConfigProvider.ThrowOnNextSave.ShouldBeFalse();
            hotkeyConfigProvider.SaveCount.ShouldBe(2);
        }

        [Test]
        public void ShouldFlushAdvancedHotkeysFlagOnExit()
        {
            vm.DeviceId = deviceA;

            bool? flagPersisted = null;
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.IsEnabled = !vm.IsEnabled;
                vm.FlushPendingEdits();
                flagPersisted = hotkeyConfigProvider.ActualConfig.EnableAdvancedHotkeys == vm.IsEnabled;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + flush work item in time");
            flagPersisted.ShouldBe(true);
        }

        [Test]
        public void ShouldFlushDeviceSettingsOnExit()
        {
            // let the construction-time device/volume throttle drain settle first, so the dirty
            // flag is clear and the volume change below is the only thing that can set it (a
            // pre-assigned DeviceId would mark dirty through the same pipeline and mask a
            // broken volume trigger)
            Thread.Sleep(DebounceMargin);
            var savesBefore = configProvider.SaveCount;

            bool? persisted = null;
            int? savesAfter = null;
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.VolumeControlIsEnabled = !vm.VolumeControlIsEnabled;
                vm.FlushPendingEdits();
                persisted = configProvider.ActualConfig.VolumeControlEnabled == vm.VolumeControlIsEnabled;
                savesAfter = configProvider.SaveCount;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + flush work item in time");
            persisted.ShouldBe(true);
            // the flush itself saved synchronously, well before the throttle timer would fire
            savesAfter.ShouldBe(savesBefore + 1);
        }

        [Test]
        public void ShouldFlushDeviceSelectionOnExit()
        {
            // same clean-state setup as the volume test: the device selection change alone
            // must mark the device/volume pipeline dirty
            Thread.Sleep(DebounceMargin);
            var savesBefore = configProvider.SaveCount;

            bool? persisted = null;
            int? savesAfter = null;
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.DeviceId = deviceA;
                vm.FlushPendingEdits();
                persisted = configProvider.ActualConfig.MicrophoneLineId.LineId == deviceA.LineId;
                savesAfter = configProvider.SaveCount;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + flush work item in time");
            persisted.ShouldBe(true);
            // the flush itself saved synchronously, well before the throttle timer would fire
            savesAfter.ShouldBe(savesBefore + 1);
        }

        [Test]
        public void ShouldKeepPendingGlobalModeEditWhenResettingAllHotkeys()
        {
            // the config already holds an entry for A, so the reset has something to wipe
            var initial = new MicSwitchHotkeyConfig();
            initial.DeviceHotkeys[deviceA.LineId] = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "M" }
            };
            hotkeyConfigProvider.Replace(initial);

            // select "All devices": a mode edit there targets the config root (the global
            // defaults), not a per-device entry
            vm.DeviceId = MMDeviceId.All;

            // the global mode edit before the drain fires: captured under the shared global key
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.MuteMode = MuteMode.PushToTalk;
                return Disposable.Empty;
            });

            // reset before the drain fires: the global edit must survive - the reset only wipes
            // per-device entries, while the global mode lives in the config root it does not touch
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.ResetAllHotkeysCommand.Execute(null);
                return Disposable.Empty;
            });

            // poll for the spared global edit to land, then wait out the debounce window so a
            // resurrected per-device entry (there should be none) would show up
            WaitUntil(() => hotkeyConfigProvider.ActualConfig.MuteMode == MuteMode.PushToTalk);
            Thread.Sleep(DebounceMargin);

            // the global mode edit is persisted alongside the reset, the per-device entry stays wiped
            hotkeyConfigProvider.ActualConfig.MuteMode.ShouldBe(MuteMode.PushToTalk);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldBeEmpty();
        }

        [Test]
        public void ShouldDiscardPendingPerDeviceModeEditWhenResettingAllHotkeys()
        {
            var initial = new MicSwitchHotkeyConfig();
            initial.DeviceHotkeys[deviceA.LineId] = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "M" }
            };
            hotkeyConfigProvider.Replace(initial);
            vm.DeviceId = deviceA;

            // per-device mode edit on A (differs from the global default): captured under A's key
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.MuteMode = MuteMode.PushToTalk;
                return Disposable.Empty;
            });

            // reset before the drain fires: the per-device snapshot lives inside the entry the
            // reset wipes, so it must not survive (unlike the global edit - the other test)
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.ResetAllHotkeysCommand.Execute(null);
                return Disposable.Empty;
            });

            // wait out the debounce window: the per-device edit's drain must not resurrect the
            // entry the reset wiped, and the global default must stay untouched
            Thread.Sleep(DebounceMargin);

            // the override must not resurrect the wiped entry, and the global default stays untouched
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldBeEmpty();
            hotkeyConfigProvider.ActualConfig.MuteMode.ShouldBe(MuteMode.ToggleMute);
        }

        [Test]
        public void ShouldReloadEditorsToTheStoredBindingWhenTheResetSaveFails()
        {
            // the config already holds an entry for A, so the reset has something to wipe
            var initial = new MicSwitchHotkeyConfig();
            initial.DeviceHotkeys[deviceA.LineId] = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "M" }
            };
            hotkeyConfigProvider.Replace(initial);
            vm.DeviceId = deviceA;

            // an edit on A is pending in its throttle window, then a reset whose save throws:
            // the reset already discarded the pending edit, so without failure handling the
            // exception skips the reloads and leaves the editors stale on N while the persisted
            // config still holds M
            Key? editorKeyAfterReset = null;
            using var barrier = new ManualResetEventSlim(false);
            uiScheduler.Schedule(Unit.Default, (scheduler, state) =>
            {
                vm.Hotkey.Key = new HotkeyGesture(Key.N);
                hotkeyConfigProvider.ThrowOnNextSave = true;
                vm.ResetAllHotkeysCommand.Execute(null);

                editorKeyAfterReset = vm.Hotkey.Key.Key;
                barrier.Set();
                return Disposable.Empty;
            });

            barrier.Wait(TimeSpan.FromSeconds(5))
                .ShouldBeTrue("the UI scheduler did not run the edit + reset work item in time");

            // the injected failure was consumed by the reset save; the discarded pending edit
            // was not saved and the stored M entry is still there
            hotkeyConfigProvider.ThrowOnNextSave.ShouldBeFalse();
            hotkeyConfigProvider.SaveCount.ShouldBe(0);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceA.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceA.LineId].Hotkey.Key.ShouldBe("M");

            // the reloads still ran and restored the editors to the persisted binding
            editorKeyAfterReset.ShouldBe(Key.M);
        }

        /// <summary>
        ///     Config provider fake: listenables replay the current value on subscribe and push
        ///     on every save, like the real providers, so the VM's reload/save cascades behave
        ///     the way they do in the app. Records every save.
        /// </summary>
        private sealed class FakeConfigProvider<TConfig> : IConfigProvider<TConfig>
            where TConfig : IPoeEyeConfig, new()
        {
            private readonly List<Action<TConfig>> listeners = new();
            private readonly object sync = new();
            private readonly Subject<TConfig> whenChanged = new();
            private TConfig config = new();

            public int SaveCount { get; private set; }

            /// <summary>
            ///     When set, the next <see cref="Save"/> throws (one-shot) to inject a failing
            ///     flush: the reloads swallow the exception, so the test can assert the
            ///     switch-in-flight guards still recover instead of wedging
            /// </summary>
            public bool ThrowOnNextSave { get; set; }

            public TConfig ActualConfig => config;

            public IObservable<TConfig> WhenChanged => whenChanged;

            /// <summary>Swaps the stored config without counting as a save (test seeding).</summary>
            public void Replace(TConfig newConfig)
            {
                config = newConfig;
            }

            public void Save(TConfig newConfig)
            {
                if (ThrowOnNextSave)
                {
                    ThrowOnNextSave = false;
                    throw new IOException("Injected save failure");
                }

                SaveCount++;
                config = newConfig;
                whenChanged.OnNext(newConfig);

                Action<TConfig>[] snapshot;
                lock (sync)
                {
                    snapshot = listeners.ToArray();
                }

                foreach (var listener in snapshot)
                {
                    listener(newConfig);
                }
            }

            public IObservable<T> ListenTo<T>(Expression<Func<TConfig, T>> fieldToMonitor)
            {
                var field = fieldToMonitor.Compile();
                var subject = new Subject<T>();
                Action<TConfig> listener = value => subject.OnNext(field(value));
                lock (sync)
                {
                    listeners.Add(listener);
                }

                return Observable.Create<T>(observer =>
                {
                    // the real listenables replay, so the initial state arrives too
                    observer.OnNext(field(config));
                    var subscription = subject.Subscribe(observer);
                    return Disposable.Create(() =>
                    {
                        subscription.Dispose();
                        lock (sync)
                        {
                            listeners.Remove(listener);
                        }
                    });
                });
            }
        }

        /// <summary>
        ///     Reactive fake of <see cref="IMMDeviceControllerEx"/> - the extra member is the
        ///     ActiveController the VM reads on startup; it must never be null with a null
        ///     DeviceId, hence the preset.
        /// </summary>
        private sealed class TestDeviceControllerEx : DisposableReactiveObject, IMMDeviceControllerEx
        {
            private MMDeviceId deviceId = MMDeviceId.All;
            private bool? mute;
            private float? volume;
            private bool synchronizationIsEnabled;
            private bool isConnected;

            public MMDeviceId DeviceId
            {
                get => deviceId;
                set => RaiseAndSetIfChanged(ref deviceId, value);
            }

            public bool? Mute
            {
                get => mute;
                set => RaiseAndSetIfChanged(ref mute, value);
            }

            public float? Volume
            {
                get => volume;
                set => RaiseAndSetIfChanged(ref volume, value);
            }

            public bool IsConnected
            {
                get => isConnected;
                set => RaiseAndSetIfChanged(ref isConnected, value);
            }

            public bool SynchronizationIsEnabled
            {
                get => synchronizationIsEnabled;
                set => RaiseAndSetIfChanged(ref synchronizationIsEnabled, value);
            }

            public IMMDeviceController ActiveController => this;
        }
    }
}