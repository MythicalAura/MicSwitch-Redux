using System.ComponentModel;
using System.Drawing;
using System.Windows;
using System.Windows.Input;
using MaterialDesignColors;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using MicSwitch.MainWindow.Models;
using MicSwitch.Modularity;
using MicSwitch.Services;
using PoeShared.Audio.Models;
using PoeShared.Audio.Services;
using PoeShared.Squirrel.Updater;
using Application = System.Windows.Application;
using Size = System.Windows.Size;

namespace MicSwitch.MainWindow.ViewModels
{
    internal class MainWindowViewModel : DisposableReactiveObject, IMainWindowViewModel
    {
        private static readonly IFluentLog Log = typeof(MainWindowViewModel).PrepareLogger();

        private static readonly string ExplorerExecutablePath = Environment.ExpandEnvironmentVariables(@"%WINDIR%\explorer.exe");
        private static readonly Process CurrentProcess = Process.GetCurrentProcess();
        
        private readonly IWindowTracker mainWindowTracker;
        private readonly IConfigProvider<MicSwitchConfig> configProvider;
        private readonly IConfigProvider<MicSwitchOverlayConfig> overlayConfigProvider;
        private readonly IAudioNotificationsManager notificationsManager;
        private readonly INotificationSoundPlayer soundPlayer;
        private readonly IWindowViewController viewController;
        private readonly IRandomNumberGenerator rng;

        private readonly IStartupManager startupManager;
        private readonly IAppArguments appArguments;
        private readonly IApplicationAccessor applicationAccessor;
        private readonly DeviceScopedSaveBuffer<DeviceNotificationEdit> pendingNotificationSettings = new();

        private readonly IScheduler uiScheduler;

        // A failed drain re-queues its edits and schedules a capped-backoff retry: the throttle
        // window whose drain failed is consumed by the failure, so without a retry the re-queued
        // edits would wait for the next user edit or reload to be persisted
        private readonly ConfigSaveRetry notificationSaveRetry;

        // Set while ReloadNotificationUi writes the config's values into the UI: the property
        // emissions those assignments produce are echoes of the config, not user edits, and the
        // save pipeline filters them out instead of scheduling a redundant (or, mid-switch,
        // misdirected) save
        private bool isReloadingNotifications;

        // Set while a device switch's queued reload is still pending: until ReloadNotificationUi
        // has re-populated the selectors for the new device, their values are the previous
        // device's, and a capture made in that window would write them under the new device's key
        private bool isNotificationReloadPending;

        // Set by the exit flush: a save failure during exit has nowhere left to retry, so the
        // catch skips scheduling another attempt
        private bool isExiting;

        // A transiently failed exit flush is retried once after the remaining pipeline ran, so
        // its successful save (which clones the config) cannot overwrite the re-queued/dirty edits
        private const int FlushAttempts = 2;

        // Set by the throttled main-window-settings pipeline when an emission passed:
        // FlushPendingEdits runs its save too, so an edit still inside its throttle window is
        // not lost on exit
        private bool isMainWindowSettingsDirty;

        private static readonly Binder<MainWindowViewModel> Binder = new();

        static MainWindowViewModel()
        {
            Binder.Bind(x => x.MicrophoneController.Controller).To(x => x.Overlay.MicrophoneDeviceController);
            Binder.Bind(x => x.MicrophoneController.Controller).To(x => x.ImageProvider.MicrophoneDeviceController);
        }
        
        public MainWindowViewModel(
            IAppArguments appArguments,
            IApplicationAccessor applicationAccessor,
            IFactory<IStartupManager, StartupManagerArgs> startupManagerFactory,
            IMicSwitchOverlayViewModel overlay,
            IMicrophoneControllerViewModel microphoneController,
            IOverlayWindowController overlayWindowController,
            IWaveOutDeviceSelectorViewModel waveOutDeviceSelector,
            IFactory<IAudioNotificationSelectorViewModel> audioSelectorFactory,
            IApplicationUpdaterViewModel appUpdater,
            [Dependency(WellKnownWindows.MainWindow)] IWindowTracker mainWindowTracker,
            IConfigProvider<MicSwitchConfig> configProvider,
            IConfigProvider<MicSwitchOverlayConfig> overlayConfigProvider,
            IImageProvider imageProvider,
            IErrorMonitorViewModel errorMonitor,
            IAudioNotificationsManager notificationsManager,
            INotificationSoundPlayer soundPlayer,
            IWindowViewController viewController,
            IRandomNumberGenerator rng,
            [Dependency(WellKnownSchedulers.UI)] IScheduler uiScheduler)
        {
            Title = $"{(appArguments.IsDebugMode ? "[D] " : string.Empty)}{(appArguments.IsIsolated() ? $"[ISOLATED:{appArguments.Profile}] " : string.Empty)}{appArguments.AppName} v{PublicVersion.Format(appArguments.Version)}";

            this.appArguments = appArguments;
            this.applicationAccessor = applicationAccessor;
            this.mainWindowTracker = mainWindowTracker;
            this.configProvider = configProvider;
            this.overlayConfigProvider = overlayConfigProvider;
            this.notificationsManager = notificationsManager;
            this.soundPlayer = soundPlayer;
            this.viewController = viewController;
            this.rng = rng;
            this.uiScheduler = uiScheduler;
            notificationSaveRetry = new ConfigSaveRetry(uiScheduler, SavePendingNotificationSettings, Log).AddTo(Anchors);

            MicrophoneController = microphoneController.AddTo(Anchors);
            ApplicationUpdater = appUpdater.AddTo(Anchors);
            WaveOutDeviceSelector = waveOutDeviceSelector;
            ImageProvider = imageProvider;
            ErrorMonitor = errorMonitor;
            AudioSelectorWhenMuted = audioSelectorFactory.Create().AddTo(Anchors);
            AudioSelectorWhenUnmuted = audioSelectorFactory.Create().AddTo(Anchors);
            WindowState = WindowState.Minimized;
            Overlay = overlay.AddTo(Anchors);

            try
            {
                var startupManagerArgs = new StartupManagerArgs
                {
                    UniqueAppName = $"{appArguments.AppName}{(appArguments.IsDebugMode ? "-debug" : string.Empty)}",
                    ExecutablePath = appUpdater.LauncherExecutable.FullName,
                    CommandLineArgs = appArguments.StartupArgs,
                    AutostartFlag = appArguments.AutostartFlag
                };
                this.startupManager = startupManagerFactory.Create(startupManagerArgs);
            }
            catch (Exception e)
            {
                Log.Warn("Failed to initialize startup manager", e);
            }

            this.RaiseWhenSourceValue(x => x.IsActive, mainWindowTracker, x => x.IsActive, uiScheduler).AddTo(Anchors);
            if (startupManager != null)
            {
                this.RaiseWhenSourceValue(x => x.RunAtLogin, startupManager, x => x.IsRegistered, uiScheduler).AddTo(Anchors);
            }
            this.RaiseWhenSourceValue(x => x.ShowOverlaySettings, Overlay, x => x.OverlayVisibilityMode).AddTo(Anchors);

            this.WhenAnyValue(x => x.AudioNotificationVolume)
                .Subscribe(x =>
                {
                    AudioSelectorWhenUnmuted.Volume = AudioSelectorWhenMuted.Volume = x;
                })
                .AddTo(Anchors);
            
            // Device-switch transition guard: the flag rides the DeviceId notification
            // synchronously (no ObserveOn), so it is set before the queued reload gets a chance
            // to run; captures made in that window are skipped (the selectors still show the
            // previous device's values, and capturing them under the new device's key would
            // write one device's settings onto another)
            MicrophoneController.ObservableForProperty(x => x.DeviceId, skipInitial: true)
                .SubscribeSafe(_ => isNotificationReloadPending = true, Log.HandleUiException)
                .AddTo(Anchors);

            // The notification UI always shows the selected device's settings (sounds, volume and
            // output device): reload on device switch and on config changes (the listenables replay,
            // so the initial state arrives too)
            Observable.Merge(
                    MicrophoneController.ObservableForProperty(x => x.DeviceId, skipInitial: true).ToUnit(),
                    configProvider.ListenTo(x => x.Notifications).ToUnit(),
                    configProvider.ListenTo(x => x.NotificationVolume).ToUnit(),
                    configProvider.ListenTo(x => x.DeviceNotifications).ToUnit(),
                    configProvider.ListenTo(x => x.OutputDeviceId).ToUnit())
                .ObserveOn(uiScheduler)
                .SubscribeSafe(_ => ReloadNotificationUi(), Log.HandleException)
                .AddTo(Anchors);

            // Edits to the selectors/volume/output device are persisted back to the selected device's
            // entry (or the global values for the "All devices"/empty selection). Every edit is
            // captured against the device selected at that moment, so a switch inside the debounce
            // window can no longer make the save read the new device's state and drop the edit made
            // on the old one; the reload echoes are filtered out instead
            Observable.Merge(
                    AudioSelectorWhenMuted.ObservableForProperty(x => x.SelectedValue, skipInitial: true).ToUnit(),
                    AudioSelectorWhenUnmuted.ObservableForProperty(x => x.SelectedValue, skipInitial: true).ToUnit(),
                    WaveOutDeviceSelector.ObservableForProperty(x => x.SelectedItem, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.AudioNotificationVolume, skipInitial: true).ToUnit())
                .Where(_ => !isReloadingNotifications && !isNotificationReloadPending)
                .Do(_ => CaptureNotificationSettingsEdit())
                .Throttle(ConfigPersistence.ThrottlingTimeout)
                // On the UI scheduler like every other config pipeline: the save cascades
                // synchronously through the config provider's events, and a worker-thread save
                // racing the other pipelines interleaved its stale clone with newer writes
                .ObserveOn(uiScheduler)
                .SubscribeSafe(() => SavePendingNotificationSettings(), Log.HandleUiException)
                .AddTo(Anchors);

            this.WhenAnyValue(x => x.WindowState)
                .SubscribeSafe(x => ShowInTaskbar = x != WindowState.Minimized, Log.HandleUiException)
                .AddTo(Anchors);
            
            viewController
                .WhenClosing
                .SubscribeSafe(x => HandleWindowClosing(viewController, x), Log.HandleUiException)
                .AddTo(Anchors);

            ToggleOverlayLockCommand = CommandWrapper.Create(ToggleOverlayCommandExecuted);
            ExitAppCommand = CommandWrapper.Create(ExitAppCommandExecuted);
            ShowAppCommand = CommandWrapper.Create(ShowAppCommandExecuted);
            OpenAppDataDirectoryCommand = CommandWrapper.Create(OpenAppDataDirectory);
            ResetOverlayPositionCommand = CommandWrapper.Create(ResetOverlayPositionCommandExecuted);
            RunAtLoginToggleCommand = CommandWrapper.Create<bool>(
                RunAtLoginCommandExecuted,
                startupManager != null ? startupManager.WhenAnyValue(x => x.IsReady) : Observable.Return(false));
            SelectMicrophoneIconCommand = CommandWrapper.Create(SelectMicrophoneIconCommandExecuted);
            SelectMutedMicrophoneIconCommand = CommandWrapper.Create(SelectMutedMicrophoneIconCommandExecuted);
            ResetMicrophoneIconsCommand = CommandWrapper.Create(ResetMicrophoneIconsCommandExecuted);
            AddSoundCommand = CommandWrapper.Create(AddSoundCommandExecuted);
            PlaySoundCommand = CommandWrapper.Create(PlaySoundCommandExecuted);

            configProvider.ListenTo(x => x.MinimizeOnClose)
                .ObserveOn(uiScheduler)
                .SubscribeSafe(x => MinimizeOnClose = x, Log.HandleException)
                .AddTo(Anchors);
            
            viewController
                .WhenLoaded
                .Take(1)
                .Select(_ => configProvider.ListenTo(y => y.StartMinimized))
                .Switch()
                .Take(1)
                .ObserveOn(uiScheduler)
                .SubscribeSafe(
                    x =>
                    {
                        if (x)
                        {
                            Log.Debug($"StartMinimized option is active - minimizing window, current state: {WindowState}");
                            StartMinimized = true;
                            viewController.Hide();
                        }
                        else
                        {
                            Log.Debug($"StartMinimized option is not active - showing window as Normal, current state: {WindowState}");
                            StartMinimized = false;
                            viewController.Show();
                        }
                    }, Log.HandleUiException)
                .AddTo(Anchors);

            // The output device selection is owned by the notification save pipeline (it is saved per
            // device), so this pipeline no longer mirrors it into the global config field
            Observable.Merge(
                    microphoneController.ObservableForProperty(x => x.MuteMode, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.MinimizeOnClose, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.Width, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.Height, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.Top, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.Left, skipInitial: true).ToUnit(),
                    this.ObservableForProperty(x => x.StartMinimized, skipInitial: true).ToUnit())
                .Do(_ => isMainWindowSettingsDirty = true)
                .Throttle(ConfigPersistence.ThrottlingTimeout)
                .ObserveOn(uiScheduler)
                .SubscribeSafe(SaveMainWindowSettings, Log.HandleUiException)
                .AddTo(Anchors);

            viewController.WhenLoaded
                .SubscribeSafe(() =>
                {
                    Log.Debug($"Main window loaded - loading overlay, current process({CurrentProcess.ProcessName} 0x{CurrentProcess.Id:x8}) main window: {CurrentProcess.MainWindowHandle} ({CurrentProcess.MainWindowTitle})");
                    overlayWindowController.RegisterChild(Overlay).AddTo(Anchors);
                    Log.Debug("Overlay loaded successfully");
                }, Log.HandleUiException)
                .AddTo(Anchors);

            configProvider.ListenTo(x => x.MainWindowBounds)
                .WithPrevious()
                .ObserveOn(uiScheduler)
                .SubscribeSafe(x =>
                {
                    Log.Debug($"Main window config bounds updated: {x}");

                    Rect bounds;
                    if (x.Current == null)
                    {
                        var monitorBounds = UnsafeNative.GetMonitorBounds(Rectangle.Empty).ScaleToWpf();
                        var monitorCenter = monitorBounds.Center();
                        bounds = new Rect(
                            monitorCenter.X - DefaultSize.Width / 2f,
                            monitorCenter.Y - DefaultSize.Height / 2f,
                            DefaultSize.Width,
                            DefaultSize.Height);
                    }
                    else
                    {
                        bounds = x.Current.Value;
                    }

                    Left = bounds.Left;
                    Top = bounds.Top;
                    Width = bounds.Width;
                    Height = bounds.Height;
                }, Log.HandleUiException)
                .AddTo(Anchors);
            
            var theme = Theme.Create(
                Theme.Light, 
                primary: SwatchHelper.Lookup[(MaterialDesignColor)PrimaryColor.BlueGrey], 
                accent: SwatchHelper.Lookup[(MaterialDesignColor) SecondaryColor.LightBlue]);
            var paletteHelper = new PaletteHelper();
            paletteHelper.SetTheme(theme);
            
            Binder.Attach(this).AddTo(Anchors);
        }

        public bool IsElevated => appArguments.IsElevated;

        /// <summary>
        ///     True for debug builds (Debug configuration): the title-bar badge marks the run as a
        ///     development build. Debug builds run unelevated by design (asInvoker manifest), so
        ///     the badge tooltip also carries the "not all features may work" caveat the old
        ///     USER-MODE badge had. Note: appArguments.IsDebugMode is profile-based (-d / -p debug)
        ///     and says nothing about the build configuration, so the badge must not use it
        /// </summary>
        public bool IsDebugBuild
        {
            get
            {
#if DEBUG
                return true;
#else
                return false;
#endif
            }
        }

        /// <summary>
        ///     True when the application runs with a custom profile (-p &lt;name&gt;): autostart registration and
        ///     auto-updater are disabled, so the UI elements related to them must be greyed out
        /// </summary>
        public bool IsIsolatedMode => appArguments.IsIsolated();

        public ICommand ToggleOverlayLockCommand { get; }

        public ICommand ResetOverlayPositionCommand { get; }

        public ICommand ExitAppCommand { get; }

        public ICommand ShowAppCommand { get; }

        public ICommand SelectMutedMicrophoneIconCommand { get; }

        public ICommand SelectMicrophoneIconCommand { get; }

        public ICommand ResetMicrophoneIconsCommand { get; }

        public CommandWrapper OpenAppDataDirectoryCommand { get; }

        public CommandWrapper RunAtLoginToggleCommand { get; }

        public IMicSwitchOverlayViewModel Overlay { get; }

        public IAudioNotificationSelectorViewModel AudioSelectorWhenUnmuted { get; }

        public IAudioNotificationSelectorViewModel AudioSelectorWhenMuted { get; }

        public IMicrophoneControllerViewModel MicrophoneController { get; }

        public bool IsActive => mainWindowTracker.IsActive;

        public bool RunAtLogin => startupManager?.IsRegistered ?? false;

        public Size MinSize { get; } = new Size(600, 430);

        /// <summary>
        ///     The Y cap is the height at which the settings content fits exactly and the ScrollViewer's
        ///     vertical scrollbar disappears (measured at 96 DPI: 645 px; below that the content scrolls).
        ///     A taller cap only stretched the rows and left dead space above the bottom button row, so
        ///     vertical growth stops where the scrollbar disappears. Re-measure after layout changes by
        ///     resizing the window until the scrollbar goes away.
        /// </summary>
        public Size MaxSize { get; } = new Size(900, 645);

        // The default opens at the cap: the "everything fits, no scrollbar" size
        public Size DefaultSize { get; } = new Size(600, 645);

        private async Task PlaySoundCommandExecuted()
        {
            var notifications = new[] {AudioSelectorWhenMuted, AudioSelectorWhenUnmuted}
                .Where(x => !string.IsNullOrEmpty(x.SelectedValue))
                .ToArray();

            var notificationToPlay = notifications.Any() ? notifications.PickRandom().SelectedValue : AudioNotificationType.Bell.ToString();
            // The preview plays on the output device currently shown in the selector (the selected
            // microphone's effective device, or the global default for "All devices")
            await soundPlayer.Play(notificationToPlay, AudioNotificationVolume, WaveOutDeviceSelector.SelectedItem ?? WaveOutDevice.DefaultDevice);
        }

        /// <summary>
        ///     Loads the notification settings of the currently selected device into the UI: the
        ///     device's own entry, or the global defaults when it has none (or the selection is
        ///     empty / "All devices"). The assignments below are config echoes, not user edits -
        ///     the flag lets the save pipeline filter their emissions instead of scheduling a
        ///     redundant save.
        /// </summary>
        private void ReloadNotificationUi()
        {
            try
            {
                // Flush the captured edits before reading the config (same reasoning as the
                // microphone controller reloads: a mid-debounce reload must not re-populate the
                // selectors with stored values and have the next capture overwrite the pending
                // snapshot with them). Inside the try so a throwing flush save cannot wedge
                // isNotificationReloadPending - SubscribeSafe only logs and swallows, and the
                // stuck flag would silently drop every later edit
                SavePendingNotificationSettings();

                isReloadingNotifications = true;
                var deviceId = MicrophoneController.DeviceId;
                var config = configProvider.ActualConfig;
                var settings = DeviceNotificationPolicy.GetEffective(config, deviceId.LineId);
                var outputDeviceId = DeviceNotificationPolicy.GetOutputDeviceId(config, deviceId.LineId);
                Log.Debug($"Applying notification settings for '{deviceId}' (global defaults: {DeviceNotificationPolicy.IsGlobalTarget(deviceId.LineId)}): on={settings.On}, off={settings.Off}, volume={settings.Volume}, output={outputDeviceId}");
                AudioSelectorWhenUnmuted.SelectedValue = settings.On;
                AudioSelectorWhenMuted.SelectedValue = settings.Off;
                AudioNotificationVolume = settings.Volume;
                WaveOutDeviceSelector.SelectById(outputDeviceId);
            }
            finally
            {
                isReloadingNotifications = false;
                // The selectors now show the current device's settings: captures made from here
                // on are current-device edits again
                isNotificationReloadPending = false;
            }
        }

        /// <summary>A captured notification-settings edit: the UI values at edit time.</summary>
        private sealed record DeviceNotificationEdit(string On, string Off, float Volume, string Output);

        private void CaptureNotificationSettingsEdit()
        {
            var deviceId = MicrophoneController.DeviceId;
            // Global targets ("All devices"/empty) share one buffer key so their edits collapse
            // into the latest value instead of racing each other at save time
            var lineId = DeviceNotificationPolicy.IsGlobalTarget(deviceId.LineId) ? MMDeviceId.All.LineId : deviceId.LineId;
            pendingNotificationSettings.Capture(lineId, new DeviceNotificationEdit(
                AudioSelectorWhenUnmuted.SelectedValue,
                AudioSelectorWhenMuted.SelectedValue,
                AudioNotificationVolume,
                WaveOutDeviceSelector.SelectedItem?.Id));
            Log.Debug(() => $"Captured notification-settings edit for '{lineId}'");
        }

        /// <summary>
        ///     Persists the captured notification-settings edits: each device's own entry, or the
        ///     global defaults for the "All devices"/empty selection. An entry that merely
        ///     duplicates the global defaults is pruned instead of stored. The write goes through
        ///     <see cref="ConfigPersistence.SaveIfChanged"/> so a redundant save never feeds back.
        /// </summary>
        private void SavePendingNotificationSettings()
        {
            var pending = pendingNotificationSettings.Drain();
            if (pending.Count == 0)
            {
                // Nothing left to persist: reset the attempt budget so the next failure starts
                // at the first delay again instead of continuing from a stale attempt count
                notificationSaveRetry.Reset();
                return;
            }

            var config = configProvider.ActualConfig.CloneJson();
            // Global defaults first: the per-device pruning below compares against them
            foreach (var (lineId, edit) in pending.Where(x => DeviceNotificationPolicy.IsGlobalTarget(x.Key)))
            {
                Log.Debug($"Saving global notification defaults: on={edit.On}, off={edit.Off}, volume={edit.Volume}, output={edit.Output}");
                config.Notifications = new TwoStateNotification {On = edit.On, Off = edit.Off};
                config.NotificationVolume = edit.Volume;
                // The selector never resolves to null in practice (it falls back to the default
                // device); if it ever does, keep the stored value instead of wiping it
                config.OutputDeviceId = edit.Output ?? config.OutputDeviceId;
            }

            foreach (var (lineId, edit) in pending.Where(x => !DeviceNotificationPolicy.IsGlobalTarget(x.Key)))
            {
                // hand-edited configs may carry an explicit null (the startup repair normally
                // replaces it already): treat it as empty instead of crashing
                config.DeviceNotifications ??= new Dictionary<string, DeviceNotificationSettings>();
                var outputDeviceId = edit.Output ?? DeviceNotificationPolicy.GetOutputDeviceId(config, lineId);
                Log.Debug($"Saving notification settings for '{lineId}': on={edit.On}, off={edit.Off}, volume={edit.Volume}, output={outputDeviceId}");
                var settings = new DeviceNotificationSettings {On = edit.On, Off = edit.Off, Volume = edit.Volume, OutputDevice = outputDeviceId};
                if (DeviceNotificationPolicy.IsGlobalDefault(settings, config))
                {
                    config.DeviceNotifications.Remove(lineId);
                }
                else
                {
                    config.DeviceNotifications[lineId] = settings;
                }
            }

            try
            {
                ConfigPersistence.SaveIfChanged(configProvider, config, Log, "Notification settings");
                notificationSaveRetry.Reset();
            }
            catch (Exception e)
            {
                // Same failure-tolerant flush as the microphone controller pipelines: re-queue
                // the drained edits (immutable snapshots) so the capped-backoff retry persists
                // them, and let the reload continue to load the current device's settings
                // instead of propagating - a stale UI plus a cleared guard would misdirect the
                // next capture
                foreach (var (lineId, edit) in pending)
                {
                    pendingNotificationSettings.Capture(lineId, edit);
                }

                Log.Warn($"Failed to save notification settings, re-queued {pending.Count} edit(s) for a retry", e);
                if (!isExiting)
                {
                    notificationSaveRetry.ScheduleNextAttempt();
                }
            }
        }

        /// <summary>
        ///     Persists every edit still pending in the main window: notification settings in the
        ///     save buffer (inside their throttle window or re-queued after a failed drain) and
        ///     the fire-time main-window settings still inside their throttle window. Called by
        ///     the app on exit: the throttle timers and capped-backoff retries would otherwise
        ///     never get to run. A pending retry is cancelled; a save that fails transiently is
        ///     retried once after the remaining pipeline ran, so its successful save (which
        ///     clones the config) cannot overwrite the re-queued edits.
        /// </summary>
        public void FlushPendingEdits()
        {
            isExiting = true;
            notificationSaveRetry.Cancel();

            for (var attempt = 0; attempt < FlushAttempts && HasPendingEdits; attempt++)
            {
                TryFlush(nameof(SavePendingNotificationSettings), SavePendingNotificationSettings);
                if (isMainWindowSettingsDirty)
                {
                    TryFlush(nameof(SaveMainWindowSettings), SaveMainWindowSettings);
                }
            }
        }

        private bool HasPendingEdits =>
            pendingNotificationSettings.HasPending || isMainWindowSettingsDirty;

        private void TryFlush(string name, Action flush)
        {
            try
            {
                flush();
            }
            catch (Exception e)
            {
                Log.Warn($"Failed to flush {name} on exit, the edits stay pending", e);
            }
        }

        private void SaveMainWindowSettings()
        {
            var config = configProvider.ActualConfig.CloneJson();
            config.StartMinimized = StartMinimized;
            config.MinimizeOnClose = MinimizeOnClose;
            config.MainWindowBounds = new Rect(Left, Top, Width, Height);
            // Config values were applied from the config file itself (e.g. window bounds
            // round-trip) - nothing actually changed, skip the redundant write and any
            // resulting feedback loop
            ConfigPersistence.SaveIfChanged(configProvider, config, Log, "Main configuration");
            isMainWindowSettingsDirty = false;
        }

        public WindowState WindowState { get; set; }

        public bool ShowOverlaySettings => Overlay.OverlayVisibilityMode != OverlayVisibilityMode.Never;

        public Visibility Visibility { get; set; }

        public bool StartMinimized { get; set; }

        public bool MinimizeOnClose { get; set; }

        public Visibility TrayIconVisibility { get; set; }

        public bool ShowInTaskbar { get; set; }

        public string Title { get; }

        public IWaveOutDeviceSelectorViewModel WaveOutDeviceSelector { get; }
        
        public IImageProvider ImageProvider { get; }
        
        public IErrorMonitorViewModel ErrorMonitor { get; }

        public CommandWrapper AddSoundCommand { get; }
        
        public CommandWrapper PlaySoundCommand { get; }
        
        public string LastOpenedDirectory { get; private set; }

        public double Width { get; set; }

        public double Height { get; set; }

        public double Left { get; set; }

        public double Top { get; set; }

        public float AudioNotificationVolume { get; set; }

        public IApplicationUpdaterViewModel ApplicationUpdater { get; }

        public bool IsDebugMode => appArguments.IsDebugMode;
        
        private Task ToggleOverlayCommandExecuted()
        {
            if (Overlay.IsLocked && Overlay.UnlockWindowCommand.CanExecute(null))
            {
                Overlay.UnlockWindowCommand.Execute(null);
            }
            else if (!Overlay.IsLocked && Overlay.LockWindowCommand.CanExecute(null))
            {
                Overlay.LockWindowCommand.Execute(null);
            }
            return Task.CompletedTask;
        }

        private Task ExitAppCommandExecuted()
        {
            Log.Debug("Closing application");
            configProvider.Save(configProvider.ActualConfig);
            Application.Current.Shutdown();
            return Task.CompletedTask;
        }

        private Task ShowAppCommandExecuted()
        {
            if (Visibility != Visibility.Visible)
            {
                Log.Debug($"Showing application, currents state: {Visibility}");
                viewController.Show();
            }
            else
            {
                Log.Debug($"Hiding application, currents state: {Visibility}");
                viewController.Hide();
            }
            return Task.CompletedTask;
        }

        private void HandleWindowClosing(IViewController viewController, CancelEventArgs args)
        {
            Log.Info($"Main window is closing(cancel: {args.Cancel}), {nameof(Visibility)}: {Visibility}, {nameof(MicSwitchConfig.MinimizeOnClose)}: {configProvider.ActualConfig.MinimizeOnClose}, {nameof(applicationAccessor.IsExiting)}: {applicationAccessor.IsExiting}");
            if (MinimizeOnClose && !applicationAccessor.IsExiting)
            {
                Log.Info("Cancelling main window closure (will be ignored during app shutdown)");
                args.Cancel = true;
                viewController.Hide();
            }
        }

        private async Task SelectMicrophoneIconCommandExecuted()
        {
            var icon = await SelectIcon();
            if (icon == null)
            {
                return;
            }

            var config = overlayConfigProvider.ActualConfig.CloneJson();
            config.MicrophoneIcon = icon;
            overlayConfigProvider.Save(config);
        }
        
        private async Task SelectMutedMicrophoneIconCommandExecuted()
        {
            var icon = await SelectIcon();
            if (icon == null)
            {
                return;
            }

            var config = overlayConfigProvider.ActualConfig.CloneJson();
            config.MutedMicrophoneIcon = icon;
            overlayConfigProvider.Save(config);
        }

        private Task ResetMicrophoneIconsCommandExecuted()
        {
            var config = overlayConfigProvider.ActualConfig.CloneJson();
            config.MicrophoneIcon = null;
            config.MutedMicrophoneIcon = null;
            overlayConfigProvider.Save(config);
            return Task.CompletedTask;
        }

        private Task RunAtLoginCommandExecuted(bool runAtLogin)
        {
            if (appArguments.IsIsolated())
            {
                Log.Warn("Autostart registration is disabled in isolated mode");
                return Task.CompletedTask;
            }

            if (startupManager == null)
            {
                Log.Warn("Startup manager is not initialized, autostart toggle is unavailable");
                return Task.CompletedTask;
            }

            if (runAtLogin)
            {
                if (!startupManager.Register())
                {
                    Log.Warn("Failed to add application to Auto-start");
                }
                else
                {
                    Log.Info($"Application successfully added to Auto-start");
                }
            }
            else
            {
                if (!startupManager.Unregister())
                {
                    Log.Warn("Failed to remove application from Auto-start");
                }
                else
                {
                    Log.Info("Application successfully removed from Auto-start");
                }
            }
            return Task.CompletedTask;
        }

        private Task ResetOverlayPositionCommandExecuted()
        {
            Log.Debug($"Resetting overlay position, current size: {Overlay.NativeBounds}");
            Overlay.ResetToDefault();
            return Task.CompletedTask;
        }

        private async Task OpenAppDataDirectory()
        {
            await Task.Run(() => Process.Start(ExplorerExecutablePath, appArguments.AppDataDirectory));
        }

        private Task AddSoundCommandExecuted()
        {
            Log.Info($"Showing OpenFileDialog to user");

            var op = new OpenFileDialog
            {
                Title = "Select a sound", 
                InitialDirectory = !string.IsNullOrEmpty(LastOpenedDirectory) && Directory.Exists(LastOpenedDirectory) 
                    ? LastOpenedDirectory
                    : Environment.GetFolderPath(Environment.SpecialFolder.CommonMusic),
                CheckPathExists = true,
                Multiselect = false,
                Filter = "All supported sound files|*.wav;*.mp3|All files|*.*"
            };

            if (op.ShowDialog() != true)
            {
                return Task.CompletedTask;
            }

            Log.Debug($"Adding notification {op.FileName}");
            LastOpenedDirectory = Path.GetDirectoryName(op.FileName);
            var notification = notificationsManager.AddFromFile(new FileInfo(op.FileName));
            Log.Debug($"Added notification {notification}, list of notifications: {notificationsManager.Notifications.JoinStrings(", ")}");
            return Task.CompletedTask;
        }

        private static async Task<byte[]> SelectIcon()
        {
            Log.Info($"Showing OpenFileDialog to user");

            var op = new OpenFileDialog
            {
                Title = "Select an icon",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.CommonPictures),
                CheckPathExists = true,
                Multiselect = false,
                Filter = "All supported graphics|*.jpg;*.jpeg;*.png;*.bmp;*.gif|All files|*.*"
            };

            if (op.ShowDialog() != true)
            {
                Log.Info("User cancelled OpenFileDialog");
                return null;
            }

            Log.Debug($"Opening image {op.FileName}");
            return await File.ReadAllBytesAsync(op.FileName);
        }
    }
}