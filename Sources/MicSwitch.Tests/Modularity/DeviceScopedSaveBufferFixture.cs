using MicSwitch.Modularity;
using NUnit.Framework;
using Shouldly;

namespace MicSwitch.Tests.Modularity
{
    /// <summary>
    ///     Tests for <see cref="DeviceScopedSaveBuffer{TSnapshot}"/> - the per-device edit buffer
    ///     the save pipelines capture into at edit time and drain when the debounce fires: the
    ///     latest edit per device must win, edits of different devices must survive side by side,
    ///     and a drain must hand everything over exactly once.
    /// </summary>
    [TestFixture]
    public class DeviceScopedSaveBufferFixture
    {
        [Test]
        public void ShouldStartWithoutPendingEdits()
        {
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.HasPending.ShouldBeFalse();
            buffer.Drain().ShouldBeEmpty();
        }

        [Test]
        public void ShouldCaptureLatestSnapshotPerDevice()
        {
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.Capture("device-a", "first");
            buffer.Capture("device-a", "second");
            buffer.Capture("device-b", "other");

            buffer.HasPending.ShouldBeTrue();
            var drained = buffer.Drain();
            drained["device-a"].ShouldBe("second");
            drained["device-b"].ShouldBe("other");
        }

        [Test]
        public void ShouldDrainEverythingExactlyOnce()
        {
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.Capture("device-a", "value");

            buffer.Drain().ShouldHaveSingleItem();
            buffer.HasPending.ShouldBeFalse();
            buffer.Drain().ShouldBeEmpty();
        }

        [Test]
        public void ShouldNormalizeNullDeviceIdToEmptyKey()
        {
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.Capture(null, "global");

            var drained = buffer.Drain();
            drained[string.Empty].ShouldBe("global");
        }

        [Test]
        public void ShouldKeepEditsOfDifferentDevicesSideBySide()
        {
            // The point of capturing at edit time: a switch between two edits must not lose either
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.Capture("device-a", "edit on a");
            buffer.Capture("device-b", "edit on b");
            buffer.Capture("device-a", "second edit on a");

            var drained = buffer.Drain();
            drained.Count.ShouldBe(2);
            drained["device-a"].ShouldBe("second edit on a");
            drained["device-b"].ShouldBe("edit on b");
        }

        [Test]
        public void ShouldDiscardPendingEditsOnClear()
        {
            // A deliberate reset (Reset-all-hotkeys) cancels the in-flight edits: they must not
            // survive to be saved and resurrect what the reset just wiped
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.Capture("device-a", "edit");
            buffer.Capture("device-b", "other");

            buffer.Clear();

            buffer.HasPending.ShouldBeFalse();
            buffer.Drain().ShouldBeEmpty();
            // a clear discards rather than hands over: every later drain stays empty too
            buffer.Drain().ShouldBeEmpty();
        }

        [Test]
        public void ShouldAcceptCapturesAfterClear()
        {
            var buffer = new DeviceScopedSaveBuffer<string>();
            buffer.Capture("device-a", "discarded");
            buffer.Clear();

            buffer.Capture("device-a", "fresh");

            buffer.Drain()["device-a"].ShouldBe("fresh");
        }
    }
}