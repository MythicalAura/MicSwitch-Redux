using System;
using MicSwitch.MainWindow.Models;

namespace MicSwitch.Modularity
{
    /// <summary>
    ///     Per-device hotkey bindings: one entry per microphone device, keyed by
    ///     <see cref="PoeShared.Audio.Models.MMDeviceId.LineId"/> in
    ///     <see cref="MicSwitchHotkeyConfig.DeviceHotkeys"/>. Each slot mirrors the legacy
    ///     top-level hotkey fields, so every device (and the "All devices" pseudo-device) gets
    ///     its own primary and additional hotkeys.
    /// </summary>
    internal sealed class DeviceHotkeyBindings
    {
        public HotkeyConfig Hotkey { get; set; } = new();

        public HotkeyConfig HotkeyForToggle { get; set; } = new();

        public HotkeyConfig HotkeyForMute { get; set; } = new();

        public HotkeyConfig HotkeyForUnmute { get; set; } = new();

        public HotkeyConfig HotkeyForPushToTalk { get; set; } = new();

        public HotkeyConfig HotkeyForPushToMute { get; set; } = new();

        /// <summary>
        ///     Per-device override of the global mute mode; null means "use the global value"
        /// </summary>
        public MuteMode? MuteMode { get; set; }

        /// <summary>
        ///     Per-device override of the global initial microphone state; null means "use the global value"
        /// </summary>
        public MicrophoneState? InitialMicrophoneState { get; set; }

        /// <summary>
        ///     True when the entry carries nothing worth storing: every hotkey slot is unbound with
        ///     default flags, and neither per-device override is set. Both save paths use this so a
        ///     device's entry is only dropped when it is genuinely empty - clearing one kind of
        ///     setting must not delete the device's other overrides.
        /// </summary>
        public bool IsEmpty()
        {
            return IsSlotEmpty(Hotkey) && IsSlotEmpty(HotkeyForToggle) && IsSlotEmpty(HotkeyForMute) &&
                   IsSlotEmpty(HotkeyForUnmute) && IsSlotEmpty(HotkeyForPushToTalk) && IsSlotEmpty(HotkeyForPushToMute) &&
                   MuteMode == null && InitialMicrophoneState == null;
        }

        /// <summary>
        ///     The key <c>HotkeyConverter</c> serializes an empty gesture to (its private
        ///     <c>NoneHotkeyName</c>, mirrored here): a slot holding it is unbound, not a bind -
        ///     <c>DeviceHotkeyManager</c> converts it back to an empty gesture and registers nothing.
        /// </summary>
        private const string UnboundGestureKey = "None";

        private static bool IsSlotEmpty(HotkeyConfig slot)
        {
            return IsGestureKeyEmpty(slot?.Key) && IsGestureKeyEmpty(slot?.AlternativeKey) &&
                   !(slot?.Suppress ?? false) && !(slot?.IgnoreModifiers ?? false);
        }

        private static bool IsGestureKeyEmpty(string key)
        {
            return string.IsNullOrWhiteSpace(key) || string.Equals(key, UnboundGestureKey, StringComparison.Ordinal);
        }
    }
}
