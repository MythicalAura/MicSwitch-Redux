using AutoCompleteTextBox.Editors;
using MicSwitch.MainWindow.Models;
using MicSwitch.Modularity;
using MicSwitch.Services;
using NAudio.CoreAudioApi;
using PoeShared.Audio.Models;

namespace MicSwitch.MainWindow.ViewModels;

internal sealed class MicrophoneControllerViewModel : MediaControllerBase<MicSwitchHotkeyConfig>, IMicrophoneControllerViewModel
{
    private readonly IConfigProvider<MicSwitchConfig> configProvider;
    private readonly IConfigProvider<MicSwitchHotkeyConfig> hotkeyConfigProvider;
    private static readonly Binder<MicrophoneControllerViewModel> Binder = new();

    private readonly List<(Func<DeviceHotkeyBindings, HotkeyConfig> Get, Action<DeviceHotkeyBindings, HotkeyConfig> Set, IHotkeyEditorViewModel Editor)> hotkeySlots = new();
    private readonly ObservableCollection<MMDeviceId> selectableDevices = new();
    private readonly DeviceScopedSaveBuffer<DeviceHotkeyBindings> pendingHotkeyBindings = new();
    private readonly DeviceScopedSaveBuffer<DeviceModeEdit> pendingModeSettings = new();

    private readonly IScheduler uiScheduler;

    // A failed drain re-queues its edits and schedules a capped-backoff retry: the throttle
    // window whose drain failed is consumed by the failure, so without a retry the re-queued
    // edits would wait for the next user edit or reload to be persisted
    private readonly ConfigSaveRetry hotkeySaveRetry;
    private readonly ConfigSaveRetry modeSaveRetry;

    // A transiently failed exit flush is retried once after the remaining pipelines ran, so
    // their successful saves (which clone the config) cannot overwrite the failed pipeline's
    // re-queued/dirty edits
    private const int FlushAttempts = 2;

    // Set by the throttled fire-time pipelines when an emission passed: FlushPendingEdits runs
    // these saves too, so an edit still inside its throttle window is not lost on exit
    private bool isAdvancedHotkeysFlagDirty;
    private bool isDeviceSettingsDirty;

    // Set while config-driven reloads write their values into the UI: the property emissions those
    // assignments produce are echoes of the config, not user edits, and the save pipelines filter
    // them out instead of scheduling a redundant (or, mid-switch, misdirected) save
    private bool isReloadingFromConfig;

    // Set while a device switch's queued reloads are still pending: until each pipeline's reload
    // has re-populated its editors for the new device, their values are the previous device's, and
    // a capture made in that window would write them under the new device's key
    private bool isHotkeyEditorReloadPending;
    private bool isModeReloadPending;

    // Set by the exit flush: a save failure during exit has nowhere left to retry, so the
    // catch skips scheduling another attempt
    private bool isExiting;

    public MicrophoneControllerViewModel(
        IMMCaptureDeviceProvider deviceProvider,
        IFactory<IMMDeviceControllerEx, IMMDeviceProvider> deviceControllerFactory,
        IFactory<IHotkeyTracker> hotkeyTrackerFactory,
        IFactory<IHotkeyEditorViewModel> hotkeyEditorFactory,
        IConfigProvider<MicSwitchConfig> configProvider,
        IConfigProvider<MicSwitchHotkeyConfig> hotkeyConfigProvider,
        [Dependency(WellKnownSchedulers.UI)] IScheduler uiScheduler) : base(deviceProvider, deviceControllerFactory.Create(deviceProvider), hotkeyTrackerFactory, hotkeyEditorFactory, hotkeyConfigProvider, uiScheduler)
    {
        this.configProvider = configProvider;
        this.hotkeyConfigProvider = hotkeyConfigProvider;
        this.uiScheduler = uiScheduler;
        hotkeySaveRetry = new ConfigSaveRetry(uiScheduler, SavePendingHotkeyBindings, Log).AddTo(Anchors);
        modeSaveRetry = new ConfigSaveRetry(uiScheduler, SavePendingModeSettings, Log).AddTo(Anchors);

        // The hotkey editors always show and edit the bindings of the currently selected device
        Hotkey = PrepareDeviceHotkey("Mute/Un-mute microphone (selected device)", x => x.Hotkey, (entry, value) => entry.Hotkey = value);
        HotkeyToggle = PrepareDeviceHotkey("Toggle microphone state", x => x.HotkeyForToggle, (entry, value) => entry.HotkeyForToggle = value);
        HotkeyMute = PrepareDeviceHotkey("Mute microphone", x => x.HotkeyForMute, (entry, value) => entry.HotkeyForMute = value);
        HotkeyUnmute = PrepareDeviceHotkey("Un-mute microphone", x => x.HotkeyForUnmute, (entry, value) => entry.HotkeyForUnmute = value);
        HotkeyPushToMute = PrepareDeviceHotkey("Push-To-Mute", x => x.HotkeyForPushToMute, (entry, value) => entry.HotkeyForPushToMute = value);
        HotkeyPushToTalk = PrepareDeviceHotkey("Push-To-Talk", x => x.HotkeyForPushToTalk, (entry, value) => entry.HotkeyForPushToTalk = value);

        ResetAllHotkeysCommand = CommandWrapper.Create<object>(_ => ResetAllHotkeys());

        // Device list shown in the combo: live devices plus devices that only exist in the stored
        // bindings (labelled as disconnected), so their hotkeys stay viewable and editable
        SelectableDevices = new AutoCompleteSuggestionProvider<MMDeviceId>(selectableDevices);
        Devices.ToObservableChangeSet()
            .ObserveOn(uiScheduler)
            .SubscribeSafe(_ => RefreshSelectableDevices(), Log.HandleUiException)
            .AddTo(Anchors);

        hotkeyConfigProvider.ListenTo(x => x.DeviceHotkeys)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(_ => RefreshSelectableDevices(), Log.HandleUiException)
            .AddTo(Anchors);

        // Device-switch transition guard: the flag rides the DeviceId notification synchronously
        // (no ObserveOn), so it is set before the queued reloads get a chance to run. Captures
        // made in that window are skipped: the editors still show the previous device's values,
        // and capturing them under the new device's key would write one device's settings onto
        // another. Every DeviceId setter runs on the UI side (the config listenable below is
        // already on the UI scheduler, the combo binding is UI-thread)
        this.ObservableForProperty(x => x.DeviceId, skipInitial: true)
            .SubscribeSafe(_ =>
            {
                isHotkeyEditorReloadPending = true;
                isModeReloadPending = true;
            }, Log.HandleUiException)
            .AddTo(Anchors);

        Observable.Merge(
                this.WhenAnyValue(x => x.DeviceId).ToUnit(),
                hotkeyConfigProvider.ListenTo(x => x.DeviceHotkeys).ToUnit())
            .ObserveOn(uiScheduler)
            .SubscribeSafe(_ => ReloadDeviceHotkeyEditors(), Log.HandleUiException)
            .AddTo(Anchors);

        // Every config-driven update and save is marshalled to the UI scheduler: a save cascades
        // synchronously through the config provider's events into the device controllers and other
        // operators, so running these pipelines on worker threads races them against each other
        // (and against the UI thread's own saves)
        Observable.Merge(hotkeySlots.Select(slot => slot.Editor.ObservableForProperty(x => x.Properties, skipInitial: true)
                // A reload (Load) re-emits the stored values: those echoes are not user edits and
                // must not reach the save stream - acting on one is what recreated inert all-"None"
                // entries right after "Reset all hotkeys". The switch-in-flight flag skips the gap
                // between the selection changing and the queued reload running, where the editors
                // still show the previous device's values
                .Where(_ => !slot.Editor.IsLoading && !isHotkeyEditorReloadPending)
                // The edit is captured against the device selected at that moment, so a switch
                // inside the debounce window can no longer make the save read the new device's
                // state and drop the edit made on the old one
                .Do(_ => CaptureHotkeyBindingsEdit())))
            .Throttle(ConfigPersistence.ThrottlingTimeout)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(() => SavePendingHotkeyBindings(), Log.HandleUiException)
            .AddTo(Anchors);

        // The mute mode and initial state editors show the selected device's effective values:
        // reload on device switch and on config changes (the listenables replay, so the initial
        // state arrives too)
        Observable.Merge(
                this.ObservableForProperty(x => x.DeviceId, skipInitial: true).ToUnit(),
                hotkeyConfigProvider.ListenTo(x => x.MuteMode).ToUnit(),
                hotkeyConfigProvider.ListenTo(x => x.InitialMicrophoneState).ToUnit(),
                hotkeyConfigProvider.ListenTo(x => x.DeviceHotkeys).ToUnit())
            .ObserveOn(uiScheduler)
            .SubscribeSafe(_ => ReloadDeviceModeSettings(), Log.HandleUiException)
            .AddTo(Anchors);

        hotkeyConfigProvider.ListenTo(x => x.EnableAdvancedHotkeys)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(x => IsEnabled = x, Log.HandleException)
            .AddTo(Anchors);

        configProvider.ListenTo(x => x.VolumeControlEnabled)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(x => VolumeControlIsEnabled = x, Log.HandleException)
            .AddTo(Anchors);

        // The device switch itself rebinds the device controllers, so it must not run on a
        // config-refresh thread
        configProvider.ListenTo(x => x.MicrophoneLineId)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(x => DeviceId = x, Log.HandleException)
            .AddTo(Anchors);

        this.WhenAnyValue(x => x.MuteMode, x => x.InitialMicrophoneState)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(_ =>
            {
                Log.Debug($"Processing muteMode: {MuteMode}, {Controller}.Mute: {Controller.Mute}");
                var mute = MuteModePolicy.GetInitialMute(MuteMode, InitialMicrophoneState);
                if (mute.HasValue)
                {
                    Log.Debug($"{MuteMode} mute mode is enabled, {(mute.Value ? "muting" : "un-muting")} microphone");
                    Controller.Mute = mute;
                }
                else
                {
                    Log.Debug($"{MuteMode} enabled, action is not needed");
                }
            }, Log.HandleUiException)
            .AddTo(Anchors);

        Observable.Merge(
                this.ObservableForProperty(x => x.MuteMode, skipInitial: true).ToUnit(),
                this.ObservableForProperty(x => x.InitialMicrophoneState, skipInitial: true).ToUnit())
            .Where(_ => !isReloadingFromConfig && !isModeReloadPending)
            .Do(_ => CaptureModeSettingsEdit())
            .Throttle(ConfigPersistence.ThrottlingTimeout)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(() => SavePendingModeSettings(), Log.HandleUiException)
            .AddTo(Anchors);

        // The advanced-hotkeys flag is global rather than per-device: no capture needed - the
        // fire-time read is always the current value, and config-driven echoes are deduped
        this.ObservableForProperty(x => x.IsEnabled, skipInitial: true)
            .Do(_ => isAdvancedHotkeysFlagDirty = true)
            .Throttle(ConfigPersistence.ThrottlingTimeout)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(SaveAdvancedHotkeysFlag, Log.HandleUiException)
            .AddTo(Anchors);

        // The device/volume settings intentionally keep their fire-time read: the microphone
        // selection is inherently "whatever is selected now" (persisting a stale selection would
        // be wrong), and the volume mirrors the active controller's value; config-driven echoes
        // of these properties are deduped by SaveIfChanged
        Observable.Merge(
                this.ObservableForProperty(x => x.DeviceId, skipInitial: true).ToUnit(),
                this.ObservableForProperty(x => x.Volume, skipInitial: true).ToUnit(),
                this.ObservableForProperty(x => x.VolumeControlIsEnabled, skipInitial: true).ToUnit())
            .Do(_ => isDeviceSettingsDirty = true)
            .Throttle(ConfigPersistence.ThrottlingTimeout)
            .ObserveOn(uiScheduler)
            .SubscribeSafe(SaveDeviceSettings, Log.HandleUiException)
            .AddTo(Anchors);

        if (VolumeControlIsEnabled && configProvider.ActualConfig.Volume != null)
        {
            Log.Debug(() => $"Setting initial Volume of {Controller} to {configProvider.ActualConfig.Volume}");
            Controller.Volume = configProvider.ActualConfig.Volume;
        }

        Controller.WhenAnyValue(x => x.ActiveController)
            .WithPrevious()
            .Subscribe(x =>
            {
                if (x.Current.DeviceId.LineId != MMDeviceId.All.LineId || x.Previous == null)
                {
                    return;
                }

                if (VolumeControlIsEnabled)
                {
                    Log.Debug(() => $"Propagating volume from previous controller {x.Previous}: {x.Previous.Volume}");
                    x.Current.Volume = x.Previous.Volume;
                }

                Log.Debug(() => $"Propagating Mute state from previous controller {x.Previous}: {x.Previous.Mute}");
                x.Current.Mute = x.Previous.Mute;
            }, Log.HandleUiException)
            .AddTo(Anchors);

        Binder.Attach(this).AddTo(Anchors);
    }

    public MuteMode MuteMode { get; set; }

    public IHotkeyEditorViewModel Hotkey { get; }

    public IHotkeyEditorViewModel HotkeyToggle { get; }

    public IHotkeyEditorViewModel HotkeyMute { get; }

    public IHotkeyEditorViewModel HotkeyUnmute { get; }

    public IHotkeyEditorViewModel HotkeyPushToTalk { get; }

    public IHotkeyEditorViewModel HotkeyPushToMute { get; }

    public MicrophoneState InitialMicrophoneState { get; set; }

    /// <summary>
    ///     Suggestions for the microphone combo: live devices plus devices that only exist in the
    ///     stored per-device bindings (suffixed with "(disconnected)"), so stored hotkeys can still
    ///     be reviewed and edited while a device is unplugged.
    /// </summary>
    public IComboSuggestionProvider SelectableDevices { get; }

    public CommandWrapper ResetAllHotkeysCommand { get; }

    private IHotkeyEditorViewModel PrepareDeviceHotkey(
        string description,
        Func<DeviceHotkeyBindings, HotkeyConfig> getter,
        Action<DeviceHotkeyBindings, HotkeyConfig> setter)
    {
        var editor = HotkeyEditorFactory.Create();
        editor.Description = description;
        hotkeySlots.Add((getter, setter, editor));
        editor.AddTo(Anchors);
        return editor;
    }

    private void ReloadDeviceHotkeyEditors()
    {
        try
        {
            // Flush the captured edits before reading the config: a reload triggered mid-debounce
            // (a device switch, another pipeline's save) would otherwise re-populate the editors
            // with the stored values, and the next capture would overwrite the pending snapshot
            // with them - the edit made before the switch would be lost
            SavePendingHotkeyBindings();

            var entry = CurrentDeviceBindings();
            foreach (var slot in hotkeySlots)
            {
                slot.Editor.Load(slot.Get(entry ?? new DeviceHotkeyBindings()));
            }
        }
        finally
        {
            // The editors now show the current device's bindings: captures made from here on are
            // current-device edits again. The flag is cleared even when the flush or the load
            // threw - SubscribeSafe only logs and swallows, so a stuck flag would silently drop
            // every later edit until the next successful reload
            isHotkeyEditorReloadPending = false;
        }
    }

    private DeviceHotkeyBindings CurrentDeviceBindings()
    {
        if (DeviceId.IsEmpty)
        {
            return null;
        }

        return hotkeyConfigProvider.ActualConfig.DeviceHotkeys != null &&
               hotkeyConfigProvider.ActualConfig.DeviceHotkeys.TryGetValue(DeviceId.LineId, out var entry)
            ? entry
            : null;
    }

    private void CaptureHotkeyBindingsEdit()
    {
        if (DeviceId.IsEmpty)
        {
            return;
        }

        var snapshot = new DeviceHotkeyBindings();
        foreach (var slot in hotkeySlots)
        {
            slot.Set(snapshot, slot.Editor.Properties);
        }

        pendingHotkeyBindings.Capture(DeviceId.LineId, snapshot);
        Log.Debug(() => $"Captured per-device hotkey edit for '{DeviceId.LineId}'");
    }

    /// <summary>
    ///     Persists every edit still pending in this controller: the hotkey/mode save buffers
    ///     (inside their throttle window or re-queued after a failed drain) and the fire-time
    ///     advanced-hotkeys/device settings still inside their throttle window. Called by the
    ///     app on exit: the throttle timers and capped-backoff retries would otherwise never
    ///     get to run. Pending retries are cancelled; a save that fails transiently is retried
    ///     once after the remaining pipelines ran, so their successful saves (which clone the
    ///     config) cannot overwrite the re-queued edits. Whatever still fails after the last
    ///     attempt stays pending in memory and is logged.
    /// </summary>
    public void FlushPendingEdits()
    {
        isExiting = true;
        hotkeySaveRetry.Cancel();
        modeSaveRetry.Cancel();

        for (var attempt = 0; attempt < FlushAttempts && HasPendingEdits; attempt++)
        {
            TryFlush(nameof(SavePendingHotkeyBindings), SavePendingHotkeyBindings);
            TryFlush(nameof(SavePendingModeSettings), SavePendingModeSettings);
            if (isAdvancedHotkeysFlagDirty)
            {
                TryFlush(nameof(SaveAdvancedHotkeysFlag), SaveAdvancedHotkeysFlag);
            }
            if (isDeviceSettingsDirty)
            {
                TryFlush(nameof(SaveDeviceSettings), SaveDeviceSettings);
            }
        }
    }

    private bool HasPendingEdits =>
        pendingHotkeyBindings.HasPending ||
        pendingModeSettings.HasPending ||
        isAdvancedHotkeysFlagDirty ||
        isDeviceSettingsDirty;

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

    private void SaveAdvancedHotkeysFlag()
    {
        var hotkeyConfig = hotkeyConfigProvider.ActualConfig.CloneJson();
        hotkeyConfig.EnableAdvancedHotkeys = IsEnabled;
        ConfigPersistence.SaveIfChanged(hotkeyConfigProvider, hotkeyConfig, Log, "Advanced hotkeys flag");
        isAdvancedHotkeysFlagDirty = false;
    }

    private void SaveDeviceSettings()
    {
        var config = configProvider.ActualConfig.CloneJson();
        config.MicrophoneLineId = DeviceId;
        config.VolumeControlEnabled = VolumeControlIsEnabled;
        config.Volume = VolumeControlIsEnabled ? Volume : null;
        ConfigPersistence.SaveIfChanged(configProvider, config, Log, "Device / volume settings");
        isDeviceSettingsDirty = false;
    }

    private void SavePendingHotkeyBindings()
    {
        var pending = pendingHotkeyBindings.Drain();
        if (pending.Count == 0)
        {
            // Nothing left to persist (e.g. a reset cleared the buffer while a retry was
            // scheduled): reset the attempt budget so the next failure starts at the first
            // delay again instead of continuing from a stale attempt count
            hotkeySaveRetry.Reset();
            return;
        }

        // Every edit was captured against the device selected when it happened (the reload echoes
        // are filtered at the editor), so a fast device switch can no longer make the save read the
        // new device's state and lose the edit made on the old one. An entry is dropped entirely
        // when nothing is left worth storing - unbound devices would otherwise accumulate inert
        // all-"None" entries (and phantom "(disconnected)" combo suggestions later on). A device
        // keeps its entry as long as any slot, flag or mode/initial-state override is set, so
        // clearing the hotkeys alone no longer deletes the device's other per-device settings
        var config = hotkeyConfigProvider.ActualConfig.CloneJson();
        var bindings = config.DeviceHotkeys;

        foreach (var (lineId, snapshot) in pending)
        {
            DeviceHotkeyBindings entry = null;
            if (bindings != null)
            {
                bindings.TryGetValue(lineId, out entry);
            }

            entry ??= new DeviceHotkeyBindings();
            foreach (var slot in hotkeySlots)
            {
                slot.Set(entry, slot.Get(snapshot));
            }

            if (entry.IsEmpty())
            {
                if (bindings != null && bindings.Remove(lineId))
                {
                    Log.Debug(() => $"Per-device hotkey bindings of '{lineId}' were cleared (nothing left to store)");
                }
            }
            else
            {
                bindings ??= new Dictionary<string, DeviceHotkeyBindings>();
                bindings[lineId] = entry;
            }
        }

        config.DeviceHotkeys = bindings;
        try
        {
            ConfigPersistence.SaveIfChanged(hotkeyConfigProvider, config, Log, "Per-device hotkey bindings");
            hotkeySaveRetry.Reset();
        }
        catch (Exception e)
        {
            // The provider rejected the save: re-queue every drained edit instead of losing it.
            // The snapshots are the UI state captured at edit time (independent of the editors)
            // keyed by the device they were made on, so the capped-backoff retry persists them
            // under the right device. Not rethrown on purpose: the reload must continue to load
            // the new device's state; a failed flush that left the editors stale while the
            // switch guard cleared would let the next capture snapshot the previous device's
            // values under the new device's key
            foreach (var (lineId, snapshot) in pending)
            {
                pendingHotkeyBindings.Capture(lineId, snapshot);
            }

            Log.Warn($"Failed to save per-device hotkey bindings, re-queued {pending.Count} edit(s) for a retry", e);
            if (!isExiting)
            {
                hotkeySaveRetry.ScheduleNextAttempt();
            }
        }
    }

    private void ResetAllHotkeys()
    {
        // Cancel the in-flight per-device hotkey edits first: a snapshot captured within the
        // debounce window would otherwise resurrect the entries this reset just wiped when the
        // drain fires. Reset is the latest user intent
        pendingHotkeyBindings.Clear();
        // The reset supersedes any queued retry of the edits it just discarded
        hotkeySaveRetry.Reset();

        // The mode buffer needs more care: a per-device mode edit lives inside the DeviceHotkeys
        // entry this reset wipes, so it must be discarded like the hotkey edits (a surviving
        // snapshot would resurrect the wiped entry) - but a GLOBAL mode edit is stored in the
        // config root, which the reset does not touch, so discarding it would throw away an edit
        // the reset does not invalidate. Spared instead: the ReloadDeviceModeSettings flush
        // below saves it alongside the reset
        var pendingModeEdits = pendingModeSettings.Drain();
        foreach (var (lineId, edit) in pendingModeEdits.Where(x => DeviceModePolicy.IsGlobalTarget(x.Key)))
        {
            pendingModeSettings.Capture(lineId, edit);
        }
        if (!pendingModeSettings.HasPending)
        {
            // No spared global edit left to retry: cancel any pending mode retry
            modeSaveRetry.Reset();
        }

        var config = hotkeyConfigProvider.ActualConfig.CloneJson();
        var hadEntries = config.DeviceHotkeys?.Count > 0;
        config.DeviceHotkeys = new Dictionary<string, DeviceHotkeyBindings>();
        if (hadEntries)
        {
            try
            {
                // SaveIfChanged rather than a raw Save: an already-empty reset must not emit a
                // redundant config event (and null -> {} would count as a change)
                ConfigPersistence.SaveIfChanged(hotkeyConfigProvider, config, Log, "Reset all hotkeys");
            }
            catch (Exception e)
            {
                // Same failure-tolerant behavior as the other pipelines: log the failure and
                // let the reloads below restore the editors to whatever the persisted config
                // still holds instead of skipping them (the reset itself was not persisted)
                Log.Warn("Failed to save per-device hotkey reset", e);
            }
        }

        ReloadDeviceHotkeyEditors();
        ReloadDeviceModeSettings();
        Log.Info("All per-device hotkey bindings were reset");
    }

    /// <summary>
    ///     Loads the selected device's effective mute mode and initial state (its own overrides or
    ///     the global defaults) into the editors
    /// </summary>
    private void ReloadDeviceModeSettings()
    {
        try
        {
            // Flush the captured edits before reading the config (same reasoning as the hotkey
            // reload: a mid-debounce reload must not re-populate the editors with stored values).
            // Inside the try so a throwing flush save cannot wedge isModeReloadPending -
            // SubscribeSafe only logs and swallows, and the stuck flag would silently drop
            // every later edit
            SavePendingModeSettings();

            // The assignments below are config echoes, not user edits: the flag lets the save pipeline
            // filter their emissions instead of scheduling a redundant save
            isReloadingFromConfig = true;
            var config = hotkeyConfigProvider.ActualConfig;
            var muteMode = DeviceModePolicy.GetMuteMode(config, DeviceId.LineId);
            var initialState = DeviceModePolicy.GetInitialMicrophoneState(config, DeviceId.LineId);
            Log.Debug($"Applying mute mode/initial state for '{DeviceId}' (global defaults: {DeviceModePolicy.IsGlobalTarget(DeviceId.LineId)}): mode={muteMode}, state={initialState}");
            MuteMode = muteMode;
            InitialMicrophoneState = initialState;
        }
        finally
        {
            isReloadingFromConfig = false;
            isModeReloadPending = false;
        }
    }

    /// <summary>A captured mute-mode/initial-state edit: the UI values at edit time.</summary>
    private sealed record DeviceModeEdit(MuteMode Mode, MicrophoneState State);

    private void CaptureModeSettingsEdit()
    {
        // Global targets ("All devices"/empty) share one buffer key so their edits collapse into
        // the latest value instead of racing each other at save time
        var lineId = DeviceModePolicy.IsGlobalTarget(DeviceId.LineId) ? MMDeviceId.All.LineId : DeviceId.LineId;
        pendingModeSettings.Capture(lineId, new DeviceModeEdit(MuteMode, InitialMicrophoneState));
        Log.Debug(() => $"Captured mute-mode/initial-state edit for '{lineId}'");
    }

    /// <summary>
    ///     Persists the captured mute-mode/initial-state edits: each device's own overrides, or the
    ///     global values for the "All devices"/empty selection. Overrides equal to the global values
    ///     are not stored (null means "use the global"). The write goes through
    ///     <see cref="ConfigPersistence.SaveIfChanged"/> so a redundant save never feeds back.
    /// </summary>
    private void SavePendingModeSettings()
    {
        var pending = pendingModeSettings.Drain();
        if (pending.Count == 0)
        {
            // Nothing left to persist: reset the attempt budget (same reasoning as the hotkey
            // pipeline's empty drain)
            modeSaveRetry.Reset();
            return;
        }

        var hotkeyConfig = hotkeyConfigProvider.ActualConfig.CloneJson();
        // Global defaults first: the per-device pruning below compares against them
        foreach (var (lineId, edit) in pending)
        {
            if (DeviceModePolicy.IsGlobalTarget(lineId))
            {
                hotkeyConfig.MuteMode = edit.Mode;
                hotkeyConfig.InitialMicrophoneState = edit.State;
            }
        }

        foreach (var (lineId, edit) in pending)
        {
            if (DeviceModePolicy.IsGlobalTarget(lineId))
            {
                continue;
            }

            var bindings = hotkeyConfig.DeviceHotkeys ??= new Dictionary<string, DeviceHotkeyBindings>();
            var hasEntry = bindings.TryGetValue(lineId, out var entry);
            var muteOverride = edit.Mode == hotkeyConfig.MuteMode ? (MuteMode?) null : edit.Mode;
            var stateOverride = edit.State == hotkeyConfig.InitialMicrophoneState ? (MicrophoneState?) null : edit.State;
            if (hasEntry)
            {
                entry.MuteMode = muteOverride;
                entry.InitialMicrophoneState = stateOverride;
                if (entry.IsEmpty())
                {
                    // Nothing left worth storing (no gestures, flags or mode/initial-state overrides):
                    // drop the entry instead of keeping an inert record
                    bindings.Remove(lineId);
                }
            }
            else if (muteOverride != null || stateOverride != null)
            {
                bindings[lineId] = new DeviceHotkeyBindings { MuteMode = muteOverride, InitialMicrophoneState = stateOverride };
            }
        }

        try
        {
            ConfigPersistence.SaveIfChanged(hotkeyConfigProvider, hotkeyConfig, Log, "Mute mode/initial state");
            modeSaveRetry.Reset();
        }
        catch (Exception e)
        {
            // Same failure-tolerant flush as the hotkey pipeline: re-queue the drained edits
            // (immutable snapshots) so the capped-backoff retry persists them under the right
            // device, and let the reload continue to load the new device's settings instead of
            // propagating - a stale UI plus a cleared guard would misdirect the next capture
            foreach (var (lineId, edit) in pending)
            {
                pendingModeSettings.Capture(lineId, edit);
            }

            Log.Warn($"Failed to save mute mode/initial state edits, re-queued {pending.Count} edit(s) for a retry", e);
            if (!isExiting)
            {
                modeSaveRetry.ScheduleNextAttempt();
            }
        }
    }

    private void RefreshSelectableDevices()
    {
        selectableDevices.Clear();
        foreach (var device in Devices)
        {
            selectableDevices.Add(device);
        }

        var live = new HashSet<string>(Devices.Select(x => x.LineId));
        var bindings = hotkeyConfigProvider.ActualConfig.DeviceHotkeys;
        if (bindings == null)
        {
            return;
        }

        foreach (var lineId in bindings.Keys)
        {
            if (live.Contains(lineId))
            {
                continue;
            }

            selectableDevices.Add(new MMDeviceId(lineId, $"{lineId} (disconnected)"));
        }
    }
}
