using MicSwitch.Modularity;
using NAudio.CoreAudioApi;
using PoeShared.Audio.Models;
using PropertyChanged;

namespace MicSwitch.Services
{
    internal sealed class MultimediaDeviceController : DisposableReactiveObject, IMMDeviceController
    {
        private static readonly Binder<MultimediaDeviceController> Binder = new();

        private static readonly IFluentLog Log = typeof(MultimediaDeviceController).PrepareLogger();
        private static readonly TimeSpan SamplingInterval = TimeSpan.FromMilliseconds(50);

        // Safety-net polling interval for the live state re-read (see BuildObservationStream): one
        // cheap local COM read pair per tick per bound device, and the confirmation policy
        // (DeviceStateResyncPolicy) tolerates the cadence
        private static readonly TimeSpan PollingInterval = TimeSpan.FromSeconds(1);

        private readonly IMMDeviceProvider deviceProvider;

        // Decides which periodic poll reads may be raised to the UI (see BuildObservationStream)
        private readonly DeviceStateResyncPolicy resyncPolicy = new();

        // Tracks the last values raised as property-changed notifications so that the 50 ms sampling
        // loop does not churn downstream subscribers when the device state has not actually changed.
        // Updated by the notification path (the sampling timer's thread-pool thread), by the
        // poll-confirmation path (the polling timer thread) and reset on rebinds; the paths never
        // synchronized, as before - a lost update only delays a raise by one tick.
        private bool? lastRaisedMute;
        private float? lastRaisedVolume;

        static MultimediaDeviceController()
        {
            Binder.Bind(x => x.MixerControl != null).To(x => x.IsConnected);
        }

        public MultimediaDeviceController(IMMDeviceProvider deviceProvider)
        {
            this.deviceProvider = deviceProvider;

            this.WhenAnyValue(x => x.MixerControl)
                .DisposePrevious()
                .Do(mixer =>
                {
                    if (mixer == null)
                    {
                        if (!DeviceId.IsEmpty)
                        {
                            Log.Info($"Unbound controller from line #{DeviceId}");
                        }
                    }
                    else
                    {
                        Log.Info($"Successfully bound to line #{DeviceId}, volume: {Volume}, isOn: {Mute}");
                    }
                })
                .Select(mixer => mixer != null
                    ? BuildObservationStream(mixer)
                    : Observable.Never<StateObservation>())
                .Switch()
                .SubscribeSafe(OnStateObservation, Log.HandleException)
                .AddTo(Anchors);

            this.WhenAnyValue(x => x.DeviceId)
                .Select(x => x.IsEmpty ? Observable.Return(default(MMDevice)) : deviceProvider.DevicesById.WatchCurrentValue(x))
                .Switch()
                .Subscribe(x =>
                {
                    Volume = null;
                    Mute = null;
                    // Force the first notification of the newly bound device to be raised
                    lastRaisedVolume = null;
                    lastRaisedMute = null;
                    // A poll candidate collected against the old binding must not confirm
                    // against the new one
                    resyncPolicy.Reset();
                    MixerControl = x;
                }, Log.HandleException)
                .AddTo(Anchors);
            
            Binder.Attach(this).AddTo(Anchors);
            Disposable.Create(() => Log.Debug(() => $"Controller of multimedia device {DeviceId} was disposed")).AddTo(Anchors);
        }

        public MMDevice MixerControl { get; private set; }

        public bool IsConnected { get; [UsedImplicitly] private set; }

        public bool SynchronizationIsEnabled { get; set; }

        [DoNotNotify]
        public float? Volume
        {
            get
            {
                try
                {
                    return MixerControl?.AudioEndpointVolume?.MasterVolumeLevelScalar;
                }
                catch (Exception ex)
                {
                    Log.WithSuffix(DeviceId).Warn("Failed to read Volume from the device (device might be disconnected)", ex);
                    return null;
                }
            }
            set
            {
                if (value == null || value.Equals(Volume))
                {
                    return;
                }
                if (!SynchronizationIsEnabled)
                {
                    // Mute is always applied (see IMMDeviceController docs); volume changes are ignored
                    // when two-way synchronization is disabled. Callers normally guard this themselves,
                    // so this is a defensive no-op rather than a crash.
                    Log.WithSuffix(DeviceId).Warn($"Ignoring volume change to {value.Value}: synchronization is disabled for device {DeviceId}");
                    return;
                }
                
                var endpoint = MixerControl?.AudioEndpointVolume;
                if (endpoint == null)
                {
                    return;
                }

                Log.WithSuffix(DeviceId).Debug($"Setting volume to {value.Value} (current: {Volume})");
                endpoint.MasterVolumeLevelScalar = value.Value;
            }
        }

        public MMDeviceId DeviceId { get; set; }
        
        [DoNotNotify]
        public bool? Mute
        {
            get
            {
                try
                {
                    return MixerControl?.AudioEndpointVolume?.Mute;
                }
                catch (Exception ex)
                {
                    Log.WithSuffix(DeviceId).Warn("Failed to read Mute state from the device (device might be disconnected)", ex);
                    return null;
                }
            }
            set
            {
                if (value == null || value.Equals(Mute))
                {
                    return;
                }
                
                var endpoint = MixerControl?.AudioEndpointVolume;
                if (endpoint == null)
                {
                    return;
                }

                if (value.Value)
                {
                    Log.WithSuffix(DeviceId).Debug($"Disabling mic");
                    endpoint.Mute = true;
                }
                else
                {
                    Log.WithSuffix(DeviceId).Debug($"Enabling mic");
                    endpoint.Mute = false;
                }
            }
        }

        /// <summary>
        ///     One state observation flowing into <see cref="OnStateObservation"/>: either an endpoint
        ///     volume notification (<see cref="IsPoll"/> = false, applied immediately as before) or a
        ///     periodic live re-read (= true, gated by <see cref="DeviceStateResyncPolicy"/>).
        /// </summary>
        private readonly record struct StateObservation(bool IsPoll, bool? Mute, float? Volume);

        /// <summary>
        ///     Builds the state observation stream for a bound device: the endpoint's volume
        ///     notifications merged with a periodic live re-read safety net. The notifications alone
        ///     are not guaranteed to reflect the device's real state - around a sleep/resume
        ///     transition the driver may reset the endpoint silently (no notification is delivered,
        ///     leaving the UI frozen on the pre-sleep state), and changes made outside the Windows
        ///     volume API (hardware mute buttons) never notify at all. The poll re-reads the live
        ///     state every <see cref="PollingInterval"/> and lets
        ///     <see cref="DeviceStateResyncPolicy"/> confirm what may be raised. Sampling stays on
        ///     the notification branch only, so a poll tick can never drop a notification and vice
        ///     versa - the two streams are merged after sampling.
        /// </summary>
        private IObservable<StateObservation> BuildObservationStream(MMDevice mixer)
        {
            var notifications = Observable
                .FromEvent<AudioEndpointVolumeNotificationDelegate, AudioVolumeNotificationData>(
                    h => mixer.AudioEndpointVolume.OnVolumeNotification += h,
                    h => mixer.AudioEndpointVolume.OnVolumeNotification -= h)
                .StartWith(new AudioVolumeNotificationData(mixer.AudioEndpointVolume.NotificationGuid, mixer.AudioEndpointVolume.Mute, mixer.AudioEndpointVolume.MasterVolumeLevel, new float[0], Guid.Empty))
                .Sample(SamplingInterval)
                .Select(data => new StateObservation(false, data.Muted, data.MasterVolume));

            // The safe property getters return null when the device cannot be read (disconnected,
            // COM failure): the policy treats a null read as "no evidence" and resets its candidate
            var polling = Observable
                .Interval(PollingInterval)
                .Select(_ => new StateObservation(true, Mute, Volume));

            return Observable.Merge(notifications, polling);
        }

        private void OnStateObservation(StateObservation observation)
        {
            if (observation.IsPoll)
            {
                ApplyConfirmedPollState(observation);
                return;
            }

            if (Log.IsDebugEnabled)
            {
                Log.WithSuffix(DeviceId).Debug($"Volume notification: {{ Muted = {observation.Mute}, MasterVolume = {observation.Volume} }}");
            }

            Update(observation.Mute, observation.Volume);
        }

        /// <summary>
        ///     Applies one poll read: only values confirmed by <see cref="DeviceStateResyncPolicy"/>
        ///     (consecutive agreeing reads that differ from the last raised ones) are raised, so the
        ///     post-resume endpoint flap cannot flicker the UI or replay the per-device notification
        ///     sounds. The confirmed raise mirrors <see cref="Update"/>'s dedup - the last raised
        ///     values are kept in sync, so a later notification carrying the same value stays silent.
        /// </summary>
        private void ApplyConfirmedPollState(StateObservation observation)
        {
            var confirmedMute = resyncPolicy.ObserveMute(observation.Mute, lastRaisedMute);
            var confirmedVolume = resyncPolicy.ObserveVolume(observation.Volume, lastRaisedVolume);
            if (!confirmedMute.HasValue && !confirmedVolume.HasValue)
            {
                return;
            }

            Log.WithSuffix(DeviceId).Debug(
                $"Poll confirmed a state change: Mute {lastRaisedMute} -> {confirmedMute ?? lastRaisedMute}, Volume {lastRaisedVolume} -> {confirmedVolume ?? lastRaisedVolume}");

            if (confirmedMute.HasValue)
            {
                lastRaisedMute = confirmedMute;
                this.RaisePropertyChanged(nameof(Mute));
            }

            if (confirmedVolume.HasValue)
            {
                lastRaisedVolume = confirmedVolume;
                this.RaisePropertyChanged(nameof(Volume));
            }
        }

        private void Update(bool? muted, float? volume)
        {
            // Device notifications are sampled every 50 ms regardless of whether anything changed.
            // Raise PropertyChanged only for the property whose value actually changed.
            if (lastRaisedMute == null || !lastRaisedMute.Value.Equals(muted))
            {
                lastRaisedMute = muted;
                this.RaisePropertyChanged(nameof(Mute));
            }

            if (lastRaisedVolume == null || !lastRaisedVolume.Value.Equals(volume))
            {
                lastRaisedVolume = volume;
                this.RaisePropertyChanged(nameof(Volume));
            }
        }

        protected override void FormatToString(ToStringBuilder builder)
        {
            base.FormatToString(builder);
            builder.AppendParameter(nameof(DeviceId), DeviceId);
            try
            {
                builder.AppendParameter(nameof(Volume), Volume);
            }
            catch (Exception e)
            {
                builder.AppendParameter(nameof(Volume), $"Error: {e.Message}");
            }
            try
            {
                builder.AppendParameter(nameof(Mute), Mute);
            }
            catch (Exception e)
            {
                builder.AppendParameter(nameof(Mute), $"Error: {e.Message}");
            }
        }
    }
}