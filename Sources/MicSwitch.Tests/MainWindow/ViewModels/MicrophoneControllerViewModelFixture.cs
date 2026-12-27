using System;
using System.Collections.Generic;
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
    ///     an edit that races a deliberate reset, and (added with the flush-before-reload fix) a
    ///     device switch away-and-back inside the window. The drain runs on a thread-pool timer,
    ///     so the timing-sensitive assertions wait it out instead of mocking the clock.
    /// </summary>
    [TestFixture]
    [Apartment(ApartmentState.STA)]
    public class MicrophoneControllerViewModelFixture
    {
        // The reloads a device switch queues run on the UI scheduler within a few milliseconds;
        // the settle delay leaves room for that, the drain wait covers the 250ms throttle plus margin
        private static readonly TimeSpan SettleDelay = TimeSpan.FromMilliseconds(150);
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
            Thread.Sleep(SettleDelay);

            // the user rebinds the first slot to N: the edit is captured synchronously, its
            // drain sits inside the 250ms throttle window
            vm.Hotkey.Key = new HotkeyGesture(Key.N);

            // reset before the drain fires: the pending snapshot must not survive to recreate
            // the entry the reset just wiped
            vm.ResetAllHotkeysCommand.Execute(null);
            Thread.Sleep(DrainWait);

            // only the reset saved; the stale snapshot must not have resurrected the entry
            hotkeyConfigProvider.SaveCount.ShouldBe(1);
            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldBeEmpty();
        }

        [Test]
        public void ShouldKeepBothEditsWhenSwitchingAwayAndBackWithinTheDebounceWindow()
        {
            vm.DeviceId = deviceA;
            Thread.Sleep(SettleDelay);

            // edit 1 on A: captured, its drain sits inside the throttle window
            vm.Hotkey.Key = new HotkeyGesture(Key.M);

            // switch away and back before the drain fires: the reloads the switch queues must
            // flush the pending edit first, so switching back re-populates the editors from
            // the fresh config instead of the stale one
            vm.DeviceId = deviceB;
            vm.DeviceId = deviceA;
            Thread.Sleep(SettleDelay);

            // edit 2 on A: its capture reads the whole UI - with the flush in place the first
            // edit is back in the editors, so the snapshot keeps both
            vm.HotkeyToggle.Key = new HotkeyGesture(Key.N);
            Thread.Sleep(DrainWait);

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldContainKey(deviceA.LineId);
            var entry = hotkeyConfigProvider.ActualConfig.DeviceHotkeys[deviceA.LineId];
            entry.Hotkey.Key.ShouldBe("M");
            entry.HotkeyForToggle.Key.ShouldBe("N");
        }

        [Test]
        public void ShouldSkipStaleCapturesMadeWhileTheDeviceSwitchReloadIsStillPending()
        {
            // Occupy the UI scheduler with a long-running item: the reloads the device switch
            // queues cannot run until it finishes, so the switch-in-flight flag is guaranteed
            // to still be set when the stale emission below fires (without the blocker the
            // outcome would depend on a sub-millisecond scheduling race)
            uiScheduler.Schedule(
                Unit.Default,
                TimeSpan.FromMilliseconds(0),
                (scheduler, state) =>
                {
                    Thread.Sleep(400);
                    return Disposable.Empty;
                });

            vm.DeviceId = deviceB;
            // the editors still show the previous (empty) state - this emission is a stale-
            // device edit and must not be captured under device B's key
            vm.Hotkey.Key = new HotkeyGesture(Key.M);

            // let the blocker finish and the queued reloads run; no throttled drain can fire
            // (the stale emission never reached the throttle), so the config must stay clean
            Thread.Sleep(DrainWait + TimeSpan.FromMilliseconds(300));

            hotkeyConfigProvider.ActualConfig.DeviceHotkeys.ShouldNotContainKey(deviceB.LineId);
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

            public TConfig ActualConfig => config;

            public IObservable<TConfig> WhenChanged => whenChanged;

            /// <summary>Swaps the stored config without counting as a save (test seeding).</summary>
            public void Replace(TConfig newConfig)
            {
                config = newConfig;
            }

            public void Save(TConfig newConfig)
            {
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
