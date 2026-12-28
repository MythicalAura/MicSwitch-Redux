using System;
using System.Threading;
using System.Threading.Tasks;
using MicSwitch.Modularity;
using MicSwitch.Services;
using Moq;
using NUnit.Framework;
using PoeShared.Audio.Services;
using Shouldly;

namespace MicSwitch.Tests.Services
{
    /// <summary>
    ///     Tests for <see cref="NotificationSoundPlayer"/> decision logic that does not need live
    ///     audio hardware: the notification cache, the skip rules (unknown/empty wave data), the
    ///     cancellation contract (a cancelled token never reaches the playback delegate, so no COM
    ///     endpoint is touched), the waveOut device-number resolution, the endpoint-name matching
    ///     and the volume-guard target decision. Actual WaveOut playback needs live endpoints and
    ///     is covered by the isolated smoke run instead.
    /// </summary>
    [TestFixture]
    public class NotificationSoundPlayerFixture
    {
        private Mock<ISoundLibrarySource> soundLibrary;
        private NotificationSoundPlayer player;

        [SetUp]
        public void SetUp()
        {
            soundLibrary = new Mock<ISoundLibrarySource>();
            player = new NotificationSoundPlayer(soundLibrary.Object);
        }

        private void SetupLibraryReturns(string name, byte[] data, bool succeed = true)
        {
            soundLibrary
                .Setup(x => x.TryToLoadSourceByName(name, out It.Ref<byte[]>.IsAny))
                .Returns((string _, out byte[] result) =>
                {
                    result = data;
                    return succeed;
                });
        }

        [Test]
        public void ShouldSkipPlaybackForUnknownNotification()
        {
            soundLibrary
                .Setup(x => x.TryToLoadSourceByName("Nope", out It.Ref<byte[]>.IsAny))
                .Returns((string _, out byte[] result) =>
                {
                    result = null;
                    return false;
                });

            var task = player.Play("Nope", 1f, WaveOutDevice.DefaultDevice);

            // completed synchronously: nothing was scheduled, no endpoint was touched
            task.IsCompleted.ShouldBeTrue();
            soundLibrary.Verify(x => x.TryToLoadSourceByName("Nope", out It.Ref<byte[]>.IsAny), Times.Once);
        }

        [Test]
        public void ShouldNotCacheUnknownNotifications()
        {
            soundLibrary
                .Setup(x => x.TryToLoadSourceByName("Nope", out It.Ref<byte[]>.IsAny))
                .Returns((string _, out byte[] result) =>
                {
                    result = null;
                    return false;
                });

            player.Play("Nope", 1f, WaveOutDevice.DefaultDevice);
            player.Play("Nope", 1f, WaveOutDevice.DefaultDevice);

            // a miss is not cached: every play asks the library again
            soundLibrary.Verify(x => x.TryToLoadSourceByName("Nope", out It.Ref<byte[]>.IsAny), Times.Exactly(2));
        }

        [Test]
        public void ShouldSkipPlaybackForEmptyWaveData()
        {
            // "Silence" is preloaded with an empty buffer: playback is skipped without a library hit
            var task = player.Play("Silence", 1f, WaveOutDevice.DefaultDevice);

            task.IsCompleted.ShouldBeTrue();
            soundLibrary.Verify(x => x.TryToLoadSourceByName("Silence", out It.Ref<byte[]>.IsAny), Times.Never);
        }

        [Test]
        public void ShouldCacheLoadedNotificationData()
        {
            var data = new byte[] { 1, 2, 3, 4 };
            SetupLibraryReturns("Beep300", data);

            player.TryToLoadNotification("Beep300", out var first).ShouldBeTrue();
            player.TryToLoadNotification("Beep300", out var second).ShouldBeTrue();

            first.ShouldBeSameAs(data);
            second.ShouldBeSameAs(data);
            // the second lookup was served from the cache
            soundLibrary.Verify(x => x.TryToLoadSourceByName("Beep300", out It.Ref<byte[]>.IsAny), Times.Once);
        }

        [Test]
        public void ShouldCancelPlaybackBeforeTouchingAudioHardware()
        {
            SetupLibraryReturns("Beep300", new byte[] { 1, 2, 3, 4 });
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var task = player.Play("Beep300", 1f, WaveOutDevice.DefaultDevice, cts.Token);

            // the cancellation token gates the queued work: the playback delegate never runs,
            // so no COM endpoint or WaveOut device is created
            task.IsCanceled.ShouldBeTrue();
            // and the cancellation check runs before the sound-library load, so a cancelled play
            // does no I/O at all
            soundLibrary.Verify(x => x.TryToLoadSourceByName("Beep300", out It.Ref<byte[]>.IsAny), Times.Never);
        }

        [Test]
        public void ShouldResolveWaveOutDeviceNumber()
        {
            // no selection: the CoreAudioOnly marker, which maps to the mapper default during playback
            NotificationSoundPlayer.ResolveDeviceNumber(null).ShouldBe(NotificationOutputDevices.CoreAudioOnlyDeviceNumber);
            // the default device keeps its -1 (the waveOut mapper's own default)
            NotificationSoundPlayer.ResolveDeviceNumber(WaveOutDevice.DefaultDevice).ShouldBe(-1);
            // a real device keeps its number
            NotificationSoundPlayer.ResolveDeviceNumber(new WaveOutDevice {DeviceNumber = 3}).ShouldBe(3);
        }

        [Test]
        public void ShouldMatchTruncatedWaveOutNameAgainstFullFriendlyName()
        {
            // waveOut product names are truncated while Core Audio friendly names are full: the
            // bidirectional prefix rule has to bridge them, or exact matching misses the selected
            // endpoint, playback falls back to the default and the volume guard protects the
            // wrong endpoint
            var full = "DELL S2721HGF (NVIDIA High Definition Audio)";
            var truncated = "DELL S2721HGF (NVIDIA High Defi";

            NotificationSoundPlayer.FindRenderEndpointMatch(new[] {full}, truncated).ShouldBe(0);
            // and in the other direction: a truncated stored name against a full selection
            NotificationSoundPlayer.FindRenderEndpointMatch(new[] {truncated}, full).ShouldBe(0);
        }

        [Test]
        public void ShouldPreferExactMatchOverPrefixMatch()
        {
            var names = new[] {"Speakers", "Speakers (Realtek Audio)"};

            // "Speakers" prefix-matches the selection too, but the exact hit must win
            NotificationSoundPlayer.FindRenderEndpointMatch(names, "Speakers (Realtek Audio)").ShouldBe(1);
            // an exact match on an earlier name still wins over any prefix candidate
            NotificationSoundPlayer.FindRenderEndpointMatch(names, "Speakers").ShouldBe(0);
        }

        [Test]
        public void ShouldNotMatchUnrelatedOrMissingNames()
        {
            NotificationSoundPlayer
                .FindRenderEndpointMatch(new[] {"Speakers (Realtek Audio)"}, "Headphones (USB)").ShouldBe(-1);
            NotificationSoundPlayer.FindRenderEndpointMatch(new[] {"Speakers (Realtek Audio)"}, null).ShouldBe(-1);
            NotificationSoundPlayer.FindRenderEndpointMatch(new[] {"Speakers (Realtek Audio)"}, "  ").ShouldBe(-1);
            NotificationSoundPlayer.FindRenderEndpointMatch(Array.Empty<string>(), "Speakers").ShouldBe(-1);
            // null entries (endpoints that throw on name access) are skipped, not matched
            NotificationSoundPlayer
                .FindRenderEndpointMatch(new[] {null, "Speakers (Realtek Audio)"}, "Speakers (Realtek Audio)")
                .ShouldBe(1);
        }

        [Test]
        public void ShouldRejectAmbiguousEndpointMatchesInsteadOfGuessingByOrder()
        {
            // duplicate friendly names: two endpoints answer to the same name; picking either
            // by COM enumeration order would be a coin toss, so the match is rejected (-1) -
            // ResolveVolumeGuardTarget then skips the guard for the unidentifiable selection
            // instead of protecting the default endpoint
            NotificationSoundPlayer
                .FindRenderEndpointMatch(
                    new[] {"Speakers (Realtek Audio)", "Speakers (Realtek Audio)"},
                    "Speakers (Realtek Audio)")
                .ShouldBe(-1);

            // case-insensitive duplicates are duplicates too
            NotificationSoundPlayer
                .FindRenderEndpointMatch(new[] {"Speakers", "SPEAKERS"}, "Speakers")
                .ShouldBe(-1);

            // a stored name that is a prefix of several endpoints: ambiguous at the prefix stage
            NotificationSoundPlayer
                .FindRenderEndpointMatch(new[] {"Speakers (Realtek Audio)", "Speakers (VDMS)"}, "Speakers")
                .ShouldBe(-1);
        }

        [Test]
        public void ShouldStillMatchUniqueEndpointsWhenOtherNamesAreAmbiguous()
        {
            // the ambiguity rule only rejects the genuinely ambiguous case: a unique exact hit
            // wins even though the other names prefix-match the selection too
            NotificationSoundPlayer
                .FindRenderEndpointMatch(new[] {"Speakers (VDMS)", "Speakers", "Speakers (Realtek Audio)"}, "Speakers")
                .ShouldBe(1);

            // a unique prefix candidate still wins among unrelated names
            NotificationSoundPlayer
                .FindRenderEndpointMatch(new[] {"Headphones (USB)", "Speakers (Realtek Audio)"}, "Speakers (Real")
                .ShouldBe(1);
        }

        [Test]
        public void ShouldGuardTheDefaultEndpointWhenPlaybackFallsBackToIt()
        {
            // deviceNumber <= 0: the CoreAudioOnly marker (0) or the default device (-1) - the
            // sound plays on the waveOut mapper's default, so the default render endpoint is what
            // must be guarded, whatever the selected name resolved to
            NotificationSoundPlayer
                .ResolveVolumeGuardTarget(0, selectedEndpointResolved: false)
                .ShouldBe(VolumeGuardTarget.Default);
            NotificationSoundPlayer
                .ResolveVolumeGuardTarget(0, selectedEndpointResolved: true)
                .ShouldBe(VolumeGuardTarget.Default);
            NotificationSoundPlayer
                .ResolveVolumeGuardTarget(-1, selectedEndpointResolved: false)
                .ShouldBe(VolumeGuardTarget.Default);
        }

        [Test]
        public void ShouldGuardTheSelectedEndpointWhenItsNameResolves()
        {
            // a real selection whose name matched exactly one endpoint: that endpoint is what
            // plays, so it is what gets guarded
            NotificationSoundPlayer
                .ResolveVolumeGuardTarget(3, selectedEndpointResolved: true)
                .ShouldBe(VolumeGuardTarget.Selected);
        }

        [Test]
        public void ShouldSkipTheGuardWhenTheSelectedEndpointCannotBeIdentified()
        {
            // a real selection whose name is ambiguous or stale: the sound still plays on the
            // selected device number, but the playing endpoint cannot be identified - guarding
            // the default instead would protect the wrong endpoint and could revert a genuine
            // user volume change to the default mid-playback, so the guard is skipped
            NotificationSoundPlayer
                .ResolveVolumeGuardTarget(3, selectedEndpointResolved: false)
                .ShouldBe(VolumeGuardTarget.Skip);
        }
    }
}