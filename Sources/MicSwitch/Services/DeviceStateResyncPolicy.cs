namespace MicSwitch.Services
{
    /// <summary>
    ///     Confirmation policy for the <see cref="MultimediaDeviceController"/> state-resync polling:
    ///     decides when a periodic live re-read of a device's mute/volume is trusted enough to be
    ///     raised to the UI. The controller's mute/volume display is driven by the endpoint's volume
    ///     notifications, but those are not guaranteed to arrive - after a sleep/resume transition the
    ///     driver may reset the endpoint state silently, and some devices never notify at all for
    ///     changes made outside the Windows volume API (hardware mute buttons). The poll re-reads the
    ///     live state as a safety net; this policy gates what the poll may raise.
    ///     <para>
    ///         A poll read that merely differs from the last raised value is not trusted on its own:
    ///         right after a resume the endpoint state can flap for a while (reads disagreeing between
    ///         polls, writes that do not stick), and raising every disagreement would flicker the UI
    ///         and replay the per-device notification sounds. A read is only confirmed after
    ///         <see cref="ConfirmReads"/> consecutive polls return the same differing value; any read
    ///         that breaks the streak (flips back, matches the last raised value, or fails with
    ///         <c>null</c> because the device is gone) resets the candidate. The notification stream
    ///         itself bypasses this policy and keeps applying immediately, as before.
    ///     </para>
    ///     <para>
    ///         Pure decision logic (no COM, no timers): the last raised values are passed in by the
    ///         caller, so the whole confirmation behavior is unit-testable without a live device.
    ///         Candidate state is only ever touched from the controller's polling stream, which is a
    ///         single sequential interval per controller instance.
    ///     </para>
    /// </summary>
    internal sealed class DeviceStateResyncPolicy
    {
        /// <summary>
        ///     Number of consecutive agreeing poll reads that confirm a state change. Two reads at the
        ///     poll interval surface a genuine change after roughly two intervals while absorbing the
        ///     post-resume flap (reads that disagree between polls never confirm).
        /// </summary>
        public const int ConfirmReads = 2;

        private bool? muteCandidate;
        private int muteCandidateCount;
        private float? volumeCandidate;
        private int volumeCandidateCount;

        /// <summary>
        ///     Clears both candidates. Called when the controller rebinds to another (or no) device:
        ///     a candidate collected against the old binding must not confirm against the new one.
        /// </summary>
        public void Reset()
        {
            muteCandidate = null;
            muteCandidateCount = 0;
            volumeCandidate = null;
            volumeCandidateCount = 0;
        }

        /// <summary>
        ///     Feeds one poll read of the device's mute state. Returns the value to raise when
        ///     <see cref="ConfirmReads"/> consecutive reads confirmed it, <c>null</c> otherwise.
        ///     <paramref name="lastRaisedMute"/> is the value the UI currently believes (the last one
        ///     raised), as tracked by the controller.
        /// </summary>
        public bool? ObserveMute(bool? read, bool? lastRaisedMute)
        {
            if (!read.HasValue)
            {
                // The device could not be read (disconnected, COM failure): no evidence either way
                ResetMuteCandidate();
                return null;
            }

            if (lastRaisedMute.HasValue && read.Value.Equals(lastRaisedMute.Value))
            {
                // The device agrees with what the UI already shows: nothing to confirm, and any
                // candidate collected before this read is broken
                ResetMuteCandidate();
                return null;
            }

            if (muteCandidate.HasValue && muteCandidate.Value.Equals(read.Value))
            {
                muteCandidateCount++;
                if (muteCandidateCount >= ConfirmReads)
                {
                    var confirmed = read;
                    ResetMuteCandidate();
                    return confirmed;
                }

                return null;
            }

            muteCandidate = read;
            muteCandidateCount = 1;
            return null;
        }

        /// <summary>
        ///     Feeds one poll read of the device's master volume. Same confirmation rules as
        ///     <see cref="ObserveMute"/>: <see cref="ConfirmReads"/> consecutive agreeing reads that
        ///     differ from <paramref name="lastRaisedVolume"/> confirm; anything else resets.
        /// </summary>
        public float? ObserveVolume(float? read, float? lastRaisedVolume)
        {
            if (!read.HasValue)
            {
                ResetVolumeCandidate();
                return null;
            }

            if (lastRaisedVolume.HasValue && read.Value.Equals(lastRaisedVolume.Value))
            {
                ResetVolumeCandidate();
                return null;
            }

            if (volumeCandidate.HasValue && volumeCandidate.Value.Equals(read.Value))
            {
                volumeCandidateCount++;
                if (volumeCandidateCount >= ConfirmReads)
                {
                    var confirmed = read;
                    ResetVolumeCandidate();
                    return confirmed;
                }

                return null;
            }

            volumeCandidate = read;
            volumeCandidateCount = 1;
            return null;
        }

        private void ResetMuteCandidate()
        {
            muteCandidate = null;
            muteCandidateCount = 0;
        }

        private void ResetVolumeCandidate()
        {
            volumeCandidate = null;
            volumeCandidateCount = 0;
        }
    }
}
