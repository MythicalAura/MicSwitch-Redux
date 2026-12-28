using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MicSwitch.Modularity;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PoeShared.Audio.Services;

namespace MicSwitch.Services
{
    /// <summary>
    ///     Which endpoint the notification playback's volume guard (<see cref="EndpointVolumeGuard"/>)
    ///     should protect: the guard must protect the endpoint the sound actually plays on, or
    ///     nothing at all when that endpoint cannot be identified - guarding a different endpoint
    ///     would protect the wrong one and could revert a genuine user volume change mid-playback
    /// </summary>
    internal enum VolumeGuardTarget
    {
        /// <summary>
        ///     Playback sounds on the waveOut mapper's default endpoint (deviceNumber <= 0: the
        ///     CoreAudioOnly marker or the default device): guard the default render endpoint
        /// </summary>
        Default,

        /// <summary>
        ///     Playback sounds on the selected endpoint and its name identified exactly one
        ///     endpoint: guard that endpoint
        /// </summary>
        Selected,

        /// <summary>
        ///     Playback sounds on the selected endpoint but its name identified no unique endpoint
        ///     (ambiguous/duplicate friendly names, stale stored name): skip the guard - the
        ///     playing endpoint cannot be identified
        /// </summary>
        Skip
    }

    internal sealed class NotificationSoundPlayer : DisposableReactiveObject, INotificationSoundPlayer
    {
        private static readonly IFluentLog Log = typeof(NotificationSoundPlayer).PrepareLogger();

        // The waveOut mapper's default device: -1 sticks to the current default endpoint even when it
        // changes (NAudio's own WaveOut.DeviceNumber default), matching the notification preview path
        private const int DefaultWaveOutDeviceNumber = -1;

        private readonly ConcurrentDictionary<string, byte[]> knownNotifications = new(StringComparer.OrdinalIgnoreCase);
        private readonly ISoundLibrarySource soundLibrarySource;

        public NotificationSoundPlayer(ISoundLibrarySource soundLibrarySource)
        {
            Guard.ArgumentNotNull(soundLibrarySource, nameof(soundLibrarySource));
            this.soundLibrarySource = soundLibrarySource;
            knownNotifications[AudioNotificationType.Silence.ToString()] = Array.Empty<byte>();
        }

        public Task Play(string notificationName, float volume, WaveOutDevice outputDevice)
        {
            return Play(notificationName, volume, outputDevice, CancellationToken.None);
        }

        public Task Play(string notificationName, float volume, WaveOutDevice outputDevice, CancellationToken cancellationToken)
        {
            Guard.ArgumentNotNull(notificationName, nameof(notificationName));
            // Check the token first: an already-cancelled play must not do any work (sound-library
            // load, logging) and must not schedule anything at all - StartNew's own cancellation
            // transition is asynchronous, so the caller could otherwise observe a WaitingToRun task
            // that never plays
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            if (!TryToLoadNotification(notificationName, out var waveData) || waveData.Length == 0)
            {
                Log.Warn($"Unknown or empty notification - {notificationName}, skipping playback");
                return Task.CompletedTask;
            }

            var deviceNumber = ResolveDeviceNumber(outputDevice);
            var deviceName = outputDevice?.Name;
            Log.Debug(() => $"Playing notification '{notificationName}' ({waveData.Length}b) on output '{deviceName}' (device number: {deviceNumber}, volume: {volume})");

            return Task.Factory.StartNew(
                () => PlayInternal(notificationName, waveData, volume, deviceNumber, deviceName, cancellationToken),
                cancellationToken,
                TaskCreationOptions.None,
                TaskScheduler.Default);
        }

        private void PlayInternal(string notificationName, byte[] waveData, float volume, int deviceNumber, string deviceName, CancellationToken cancellationToken)
        {
            try
            {
                using var rawStream = new MemoryStream(waveData);
                using var waveStream = new WaveFileReader(rawStream);
                using var blockAlignedStream = new BlockAlignReductionStream(waveStream);

                // Guard the endpoint the notification actually sounds on for the whole playback,
                // because the audio stack on some machines resets its master volume when a playback
                // session starts (see EndpointVolumeGuard). Playback sounds on the selected endpoint
                // when it has a waveOut device number, and on the waveOut mapper's default otherwise
                // (deviceNumber <= 0: the CoreAudioOnly marker or the default device)
                using var deviceEnumerator = new MMDeviceEnumerator();
                var resolvedEndpoint = deviceNumber > 0 ? ResolveRenderEndpoint(deviceEnumerator, deviceName) : null;
                var renderEndpoint = ResolveVolumeGuardTarget(deviceNumber, resolvedEndpoint != null) switch
                {
                    VolumeGuardTarget.Default => deviceEnumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia),
                    VolumeGuardTarget.Selected => resolvedEndpoint,
                    _ => null
                };

                // Always the legacy waveOut mapper, the same path the notification preview uses:
                // starting a WASAPI session on some machines (USB audio drivers, virtual-audio
                // middleware) resets the endpoint's master volume to full scale and blasts the
                // notification. Core Audio-only endpoints cannot be targeted via waveOut; like the
                // preview they fall back to the default mapper device
                if (deviceNumber == NotificationOutputDevices.CoreAudioOnlyDeviceNumber)
                {
                    Log.Debug(
                        $"Output '{deviceName}' is not exposed by the waveOut mapper, playing on the default device instead");
                }

                if (renderEndpoint == null)
                {
                    // The selected endpoint's name identified no unique endpoint (ambiguous or
                    // stale): the sound still plays on the selected device number, but there is no
                    // endpoint to guard. Guarding the default instead would protect the wrong
                    // endpoint and could revert a genuine user volume change to the default
                    // mid-playback
                    Log.Debug(
                        $"Output '{deviceName}' cannot be matched to exactly one endpoint, playing on device number {deviceNumber} without the volume guard");
                }

                // The guard is released (restoring the volume if anything moved it) before the endpoint
                // itself is, so the restore never touches a disposed device. With the guard skipped
                // (renderEndpoint null) both using statements are no-ops
                using (renderEndpoint)
                using (var volumeGuard = renderEndpoint == null ? null : new EndpointVolumeGuard(renderEndpoint, Log))
                {
                    using var waveOut = new WaveOut(WaveCallbackInfo.FunctionCallback());
                    waveOut.DeviceNumber = deviceNumber > 0 ? deviceNumber : DefaultWaveOutDeviceNumber;
                    PlayAndWait(waveOut, blockAlignedStream, volume, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Log.Debug($"Notification playback '{notificationName}' was canceled");
            }
            catch (Exception e)
            {
                Log.Debug($"Failed to play notification '{notificationName}' on output '{deviceName}'", e);
            }
        }

        private static void PlayAndWait(IWavePlayer player, IWaveProvider waveStream, float volume, CancellationToken cancellationToken)
        {
            player.Init(waveStream);
            player.Volume = volume;
            using var playbackAnchor = new ManualResetEvent(false);
            EventHandler<StoppedEventArgs> playbackStoppedHandler = (sender, args) => playbackAnchor.Set();
            try
            {
                player.PlaybackStopped += playbackStoppedHandler;
                player.Play();
                WaitHandle.WaitAny(new[] { (WaitHandle) playbackAnchor, cancellationToken.WaitHandle });
                if (cancellationToken.IsCancellationRequested)
                {
                    player.Stop();
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                player.PlaybackStopped -= playbackStoppedHandler;
            }
        }

        private static MMDevice ResolveRenderEndpoint(MMDeviceEnumerator deviceEnumerator, string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
            {
                return null;
            }

            var endpoints = deviceEnumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var devices = new List<MMDevice>();
            var names = new List<string>();
            foreach (var endpoint in endpoints)
            {
                devices.Add(endpoint);
                try
                {
                    names.Add(endpoint.FriendlyName);
                }
                catch (Exception e)
                {
                    // Some endpoints throw on property access; they cannot be the match anyway
                    Log.Debug("Failed to read the friendly name of an output endpoint", e);
                    names.Add(null);
                }
            }

            var matchIndex = FindRenderEndpointMatch(names, deviceName);

            // Only the matched endpoint survives: the caller owns it for the duration of the playback
            for (var i = 0; i < devices.Count; i++)
            {
                if (i == matchIndex)
                {
                    continue;
                }

                try
                {
                    devices[i].Dispose();
                }
                catch (Exception e)
                {
                    Log.Warn("Failed to dispose an output endpoint", e);
                }
            }

            return matchIndex < 0 ? null : devices[matchIndex];
        }

        /// <summary>
        ///     Resolves the waveOut device number to play on: the selected device's number when there
        ///     is one, otherwise the CoreAudioOnly marker (0), which PlayInternal maps to the mapper
        ///     default. Extracted so the resolution is testable without live audio endpoints.
        /// </summary>
        internal static int ResolveDeviceNumber(WaveOutDevice outputDevice)
        {
            return outputDevice?.DeviceNumber ?? NotificationOutputDevices.CoreAudioOnlyDeviceNumber;
        }

        /// <summary>
        ///     Which endpoint the volume guard should protect for a playback that sounds on
        ///     <paramref name="deviceNumber"/>: the waveOut mapper's default when playback falls
        ///     back to it (deviceNumber <= 0: the CoreAudioOnly marker or the default device), the
        ///     selected endpoint when its name resolved to exactly one, and nothing when it did
        ///     not - the sound still plays on the selected device number, but guarding the default
        ///     instead would protect the wrong endpoint and could revert a genuine user volume
        ///     change to the default mid-playback. Extracted so the decision is testable without
        ///     live audio endpoints.
        /// </summary>
        internal static VolumeGuardTarget ResolveVolumeGuardTarget(int deviceNumber, bool selectedEndpointResolved)
        {
            if (deviceNumber <= 0)
            {
                return VolumeGuardTarget.Default;
            }

            return selectedEndpointResolved ? VolumeGuardTarget.Selected : VolumeGuardTarget.Skip;
        }

        /// <summary>
        ///     Index of the render endpoint whose friendly name matches the selected device name:
        ///     an exact (case-insensitive) match first, then the bidirectional prefix rule the
        ///     output-device list uses via <see cref="NotificationOutputDevices.DeviceNamesMatch"/>.
        ///     Exact matching alone would miss the selected endpoint whenever the stored waveOut
        ///     name is truncated, and the playback would fall back to the default endpoint - the
        ///     volume guard would then protect the wrong endpoint. Extracted so the rule is
        ///     testable without live COM endpoints; nameless entries (endpoints that throw on
        ///     property access) are skipped, never matched.
        ///     A name that matches more than one endpoint (duplicate friendly names, or a stored
        ///     name that is a prefix of several) is ambiguous: no endpoint can be identified
        ///     reliably, so the match is rejected (-1) instead of guessed by COM enumeration
        ///     order. <see cref="ResolveVolumeGuardTarget"/> then decides what the guard does with
        ///     the unidentifiable selection: it is skipped for a real device number (the sound
        ///     plays on it regardless) rather than guarding the default endpoint.
        /// </summary>
        internal static int FindRenderEndpointMatch(IReadOnlyList<string> friendlyNames, string deviceName)
        {
            if (string.IsNullOrWhiteSpace(deviceName))
            {
                return -1;
            }

            // Exact stage: a unique hit wins outright
            var exactMatch = -1;
            var exactCount = 0;
            for (var i = 0; i < friendlyNames.Count; i++)
            {
                if (string.Equals(friendlyNames[i], deviceName, StringComparison.OrdinalIgnoreCase))
                {
                    exactCount++;
                    exactMatch = i;
                }
            }

            if (exactCount == 1)
            {
                return exactMatch;
            }

            if (exactCount > 1)
            {
                // Duplicate names: the endpoint is unidentifiable, do not pick one by order
                return -1;
            }

            // Prefix stage: same ambiguity rule - the bidirectional prefix rule can match
            // several endpoints (a stored name that is a prefix of more than one)
            var prefixMatch = -1;
            var prefixCount = 0;
            for (var i = 0; i < friendlyNames.Count; i++)
            {
                if (NotificationOutputDevices.DeviceNamesMatch(friendlyNames[i], deviceName))
                {
                    prefixCount++;
                    prefixMatch = i;
                }
            }

            return prefixCount == 1 ? prefixMatch : -1;
        }

        /// <summary>
        ///     Loads the notification wave data, caching it by name so repeated plays of the same
        ///     notification hit the sound library at most once. Internal for testing.
        /// </summary>
        internal bool TryToLoadNotification(string notificationName, out byte[] waveData)
        {
            if (knownNotifications.TryGetValue(notificationName, out waveData))
            {
                return true;
            }

            if (soundLibrarySource.TryToLoadSourceByName(notificationName, out waveData))
            {
                knownNotifications[notificationName] = waveData;
                return true;
            }

            waveData = null;
            return false;
        }
    }
}
