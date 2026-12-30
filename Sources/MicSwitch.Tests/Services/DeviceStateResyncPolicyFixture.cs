using MicSwitch.Services;
using NUnit.Framework;
using Shouldly;

namespace MicSwitch.Tests.Services
{
    /// <summary>
    ///     Tests for <see cref="DeviceStateResyncPolicy"/> - the confirmation gate the
    ///     <see cref="MultimediaDeviceController"/> state-resync polling runs through. The policy
    ///     exists because endpoint volume notifications are not guaranteed to reflect the device's
    ///     real state (a silent driver reset around sleep/resume leaves the UI frozen on the
    ///     pre-sleep state), while raising every poll disagreement would flicker the UI and replay
    ///     notification sounds during the post-resume flap. Every scenario here has a matching
    ///     negative check: what the poll must NOT raise.
    /// </summary>
    [TestFixture]
    public class DeviceStateResyncPolicyFixture
    {
        [Test]
        public void ShouldNotConfirmOnFirstDifferingRead()
        {
            var policy = new DeviceStateResyncPolicy();

            // a single read disagreeing with the raised state is not trusted on its own
            policy.ObserveMute(true, false).ShouldBeNull();
        }

        [Test]
        public void ShouldConfirmAfterSecondConsecutiveAgreeingRead()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBe(true);
        }

        [Test]
        public void ShouldResetCandidateWhenReadMatchesLastRaised()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveMute(true, false).ShouldBeNull();
            // the device came back to the raised value: the candidate breaks
            policy.ObserveMute(false, false).ShouldBeNull();
            // the differing read restarts the streak from one - without the reset above this read
            // would have been the candidate's second and confirmed immediately
            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBe(true);
        }

        [Test]
        public void ShouldNeverConfirmAlternatingReads()
        {
            var policy = new DeviceStateResyncPolicy();

            // the post-resume flap: reads disagreeing between polls never confirm, in either
            // direction - the streak is broken before it can ever reach the confirm count
            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveMute(false, false).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveMute(false, false).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBeNull();
        }

        [Test]
        public void ShouldResetCandidateOnNullRead()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveMute(true, false).ShouldBeNull();
            // the device went away (read failed): no evidence either way, candidate breaks
            policy.ObserveMute(null, false).ShouldBeNull();
            // the differing read restarts from one - without the reset above this read would have
            // confirmed immediately
            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBe(true);
        }

        [Test]
        public void ShouldNeverConfirmNullReads()
        {
            var policy = new DeviceStateResyncPolicy();

            // a disconnected device (every read null) never confirms, whatever the raised state is
            for (var i = 0; i < 5; i++)
            {
                policy.ObserveMute(null, false).ShouldBeNull();
                policy.ObserveMute(null, true).ShouldBeNull();
            }
        }

        [Test]
        public void ShouldConfirmDifferingReadAgainstNullBaseline()
        {
            var policy = new DeviceStateResyncPolicy();

            // nothing raised yet (right after a bind): two agreeing reads give the UI its first value
            policy.ObserveMute(true, null).ShouldBeNull();
            policy.ObserveMute(true, null).ShouldBe(true);
        }

        [Test]
        public void VolumeShouldNotConfirmOnFirstDifferingRead()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();
        }

        [Test]
        public void VolumeShouldConfirmAfterSecondConsecutiveAgreeingRead()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.8f).ShouldBe(0.5f);
        }

        [Test]
        public void VolumeShouldResetCandidateOnNullReadAndFlap()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();
            // a failed read breaks the streak ...
            policy.ObserveVolume(null, 0.8f).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.8f).ShouldBe(0.5f);

            // ... and so does a read matching the raised value
            policy.ObserveVolume(0.6f, 0.5f).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.5f).ShouldBeNull();
            policy.ObserveVolume(0.6f, 0.5f).ShouldBeNull();
            policy.ObserveVolume(0.6f, 0.5f).ShouldBe(0.6f);
        }

        [Test]
        public void ShouldConfirmMuteAndVolumeIndependently()
        {
            var policy = new DeviceStateResyncPolicy();

            // the candidates never cross-feed: one property's streak does not confirm the other
            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBe(true);
            policy.ObserveVolume(0.5f, 0.8f).ShouldBe(0.5f);
        }

        [Test]
        public void ResetShouldClearCandidates()
        {
            var policy = new DeviceStateResyncPolicy();

            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();

            // a rebind discards the collected candidates: without the reset the next agreeing
            // read would have confirmed against the old binding's streak
            policy.Reset();

            policy.ObserveMute(true, false).ShouldBeNull();
            policy.ObserveVolume(0.5f, 0.8f).ShouldBeNull();
            policy.ObserveMute(true, false).ShouldBe(true);
            policy.ObserveVolume(0.5f, 0.8f).ShouldBe(0.5f);
        }
    }
}