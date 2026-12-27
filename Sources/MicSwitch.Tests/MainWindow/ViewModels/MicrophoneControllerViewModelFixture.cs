using System;
using System.Collections.Generic;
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
    ///     window, and a stale emission made while a switch's reload is still pending.
    ///     Ordering is structural, not sleep-based: every edit, switch and command is marshalled
    ///     as a work item on the UI scheduler, so an item queued later (an edit made after a
    ///     switch) is guaranteed to run after the work items the earlier step queued (its
    ///     reloads) - the ordering the single UI thread gives in production. The only remaining
    ///     wait is the production throttle's drain: Throttle debounces on a real-time timer
    ///     (CurrentThreadScheduler) that no test scheduler can virtualize.
    /// </summary>
    [TestFixture]
    [Apartment(ApartmentState.STA)]
    public class MicrophoneControllerViewModelFixture
    {
        // The production throttle debounces on a real-time timer; this wait covers it with margin.
        // The ordering of the test steps themselves is structural (work items on the UI scheduler)
        private static readonly TimeSpan DrainWait = TimeSpan.FromMilliseconds(600);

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
        }

        [TearDown]
        public void TearDown()
        {
            vm?.Dispose();
            deviceController?.Dispose();
            devices?.Dispose();
            uiScheduler?.Dispose();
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
            Thread.Sleep(DrainWait);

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
            Thread.Sleep(DrainWait);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceA.LineId);
            var entry = hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceA.LineId];
            entry.Hotkey.Key.ShouldBe("M");
            entry.HotkeyForToggle.Key.ShouldBe("N");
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

            // let the blocker finish and the queued reloads run; no throttled drain can fire
            // (the stale emission never reached the throttle), so the config must stay clean
            Thread.Sleep(DrainWait);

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
            Thread.Sleep(DrainWait);

            // edit 2 must have been captured and saved despite the failed flush before it
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceB.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceB.LineId].HotkeyForToggle.Key
                .ShouldBe("OemPlus");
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
            Thread.Sleep(DrainWait);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceB.LineId);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceB.LineId].MuteMode
                .ShouldBe(MuteMode.PushToMute);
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
            Thread.Sleep(DrainWait);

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
            Thread.Sleep(DrainWait);

            // the override must not resurrect the wiped entry, and the global default stays untouched
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldBeEmpty();
            hotkeyConfigProvider.ActualConfig.MuteMode.ShouldBe(MuteMode.ToggleMute);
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
