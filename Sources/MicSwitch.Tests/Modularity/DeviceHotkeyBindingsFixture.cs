using MicSwitch.MainWindow.Models;
using MicSwitch.Modularity;
using NUnit.Framework;
using Shouldly;

namespace MicSwitch.Tests.Modularity
{
    /// <summary>
    ///     Tests for <see cref="DeviceHotkeyBindings.IsEmpty"/> - the shared predicate both save
    ///     paths use to decide when a per-device entry may be dropped. It must account for every
    ///     piece of stored data (all six hotkey slots with their flags, plus the mute-mode /
    ///     initial-state overrides), so clearing one kind of setting never deletes the device's
    ///     other settings.
    /// </summary>
    [TestFixture]
    public class DeviceHotkeyBindingsFixture
    {
        [Test]
        public void ShouldTreatFreshEntryAsEmpty()
        {
            new DeviceHotkeyBindings().IsEmpty().ShouldBeTrue();
        }

        [Test]
        public void ShouldTreatEntryWithGestureAsNotEmpty()
        {
            var entry = new DeviceHotkeyBindings { Hotkey = new HotkeyConfig { Key = "Ctrl+M" } };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithAlternativeGestureAsNotEmpty()
        {
            var entry = new DeviceHotkeyBindings { HotkeyForMute = new HotkeyConfig { AlternativeKey = "Ctrl+Shift+M" } };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithSuppressFlagOnlyAsNotEmpty()
        {
            // No gesture, but a non-default flag is still per-device data worth keeping
            var entry = new DeviceHotkeyBindings { HotkeyForPushToTalk = new HotkeyConfig { Suppress = true } };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithIgnoreModifiersFlagOnlyAsNotEmpty()
        {
            var entry = new DeviceHotkeyBindings { HotkeyForUnmute = new HotkeyConfig { IgnoreModifiers = true } };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithMuteModeOverrideAsNotEmpty()
        {
            var entry = new DeviceHotkeyBindings { MuteMode = MuteMode.PushToTalk };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithInitialStateOverrideAsNotEmpty()
        {
            var entry = new DeviceHotkeyBindings { InitialMicrophoneState = MicrophoneState.Mute };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithGestureAndOverrideAsNotEmpty()
        {
            var entry = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "Ctrl+M" },
                MuteMode = MuteMode.PushToTalk
            };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithAllSlotsEmptyAndNoOverridesAsEmpty()
        {
            var entry = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig(),
                HotkeyForToggle = new HotkeyConfig(),
                HotkeyForMute = new HotkeyConfig(),
                HotkeyForUnmute = new HotkeyConfig(),
                HotkeyForPushToTalk = new HotkeyConfig(),
                HotkeyForPushToMute = new HotkeyConfig()
            };
            entry.IsEmpty().ShouldBeTrue();
        }

        [Test]
        public void ShouldTreatEntryWithAllSlotsSerializedAsNoneAsEmpty()
        {
            // The editor serializes an unbound slot as "None" (HotkeyConverter's empty-gesture
            // name), so an entry whose slots are all "None" carries nothing worth storing - it
            // must be dropped like an all-null-keys entry, not kept as an inert record
            AllSlotsSerializedAsNone().IsEmpty().ShouldBeTrue();
        }

        [Test]
        public void ShouldTreatEntryWithNoneSlotsAndMuteModeOverrideAsNotEmpty()
        {
            var entry = AllSlotsSerializedAsNone();
            entry.MuteMode = MuteMode.PushToTalk;
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithNoneSlotsAndInitialStateOverrideAsNotEmpty()
        {
            var entry = AllSlotsSerializedAsNone();
            entry.InitialMicrophoneState = MicrophoneState.Mute;
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatEntryWithGestureAmongNoneSlotsAsNotEmpty()
        {
            var entry = AllSlotsSerializedAsNone();
            entry.HotkeyForMute = new HotkeyConfig { Key = "Ctrl+M" };
            entry.IsEmpty().ShouldBeFalse();
        }

        [Test]
        public void ShouldTreatMixedNoneAndNullSlotsAsEmpty()
        {
            // "None", null/whitespace keys and default flags are all the same thing: unbound
            var entry = new DeviceHotkeyBindings
            {
                Hotkey = new HotkeyConfig { Key = "None", AlternativeKey = "None" },
                HotkeyForToggle = new HotkeyConfig(),
                HotkeyForMute = new HotkeyConfig { Key = "None" },
                HotkeyForUnmute = new HotkeyConfig { AlternativeKey = "None" },
                HotkeyForPushToTalk = new HotkeyConfig { Key = "  ", AlternativeKey = string.Empty },
                HotkeyForPushToMute = new HotkeyConfig()
            };
            entry.IsEmpty().ShouldBeTrue();
        }

        private static DeviceHotkeyBindings AllSlotsSerializedAsNone()
        {
            return new DeviceHotkeyBindings
            {
                Hotkey = NoneSlot(),
                HotkeyForToggle = NoneSlot(),
                HotkeyForMute = NoneSlot(),
                HotkeyForUnmute = NoneSlot(),
                HotkeyForPushToTalk = NoneSlot(),
                HotkeyForPushToMute = NoneSlot()
            };
        }

        private static HotkeyConfig NoneSlot()
        {
            return new HotkeyConfig { Key = "None", AlternativeKey = "None" };
        }
    }
}