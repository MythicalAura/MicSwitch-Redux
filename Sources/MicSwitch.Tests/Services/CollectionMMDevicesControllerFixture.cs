using System.Threading;
using MicSwitch.Services;
using NUnit.Framework;
using PoeShared.Audio.Models;
using PoeShared.Scaffolding;
using Shouldly;

namespace MicSwitch.Tests.Services
{
    /// <summary>
    ///     Tests for <see cref="CollectionMMDevicesController"/> - the "All devices"
    ///     controller that keeps a collection of <see cref="IMMDeviceController"/>s in sync.
    ///     Uses the real <see cref="ReadOnlyObservableCollectionEx{T}"/> and a reactive fake
    ///     device controller (INPC is required for the property-change propagation paths).
    /// </summary>
    [TestFixture]
    [Apartment(ApartmentState.STA)]
    public class CollectionMMDevicesControllerFixture
    {
        private ReadOnlyObservableCollectionEx<IMMDeviceController> devices;
        private CollectionMMDevicesController controller;

        [SetUp]
        public void SetUp()
        {
            devices = new ReadOnlyObservableCollectionEx<IMMDeviceController>();
            controller = new CollectionMMDevicesController(devices);
        }

        [TearDown]
        public void TearDown()
        {
            controller.Dispose();
            devices.Dispose();
        }

        [Test]
        public void ShouldApplyCurrentStateToNewlyJoinedDevice()
        {
            controller.SynchronizationIsEnabled = true;
            controller.Mute = true;
            controller.Volume = 0.5f;

            var device = CreateDevice("dev-1");
            devices.Add(device);

            device.SynchronizationIsEnabled.ShouldBeTrue();
            device.Mute.ShouldBe(true);
            device.Volume.ShouldBe(0.5f);
        }

        [Test]
        public void ShouldPropagateMuteAndVolumeChangesToAllDevices()
        {
            controller.SynchronizationIsEnabled = true;
            var dev1 = CreateDevice("dev-1");
            var dev2 = CreateDevice("dev-2");
            devices.Add(dev1);
            devices.Add(dev2);

            controller.Mute = true;
            dev1.Mute.ShouldBe(true);
            dev2.Mute.ShouldBe(true);

            controller.Volume = 0.7f;
            dev1.Volume.ShouldBe(0.7f);
            dev2.Volume.ShouldBe(0.7f);

            controller.Mute = false;
            dev1.Mute.ShouldBe(false);
            dev2.Mute.ShouldBe(false);
        }

        [Test]
        public void ShouldPropagateMuteButGateVolumeWhenSynchronizationIsDisabled()
        {
            // SynchronizationIsEnabled defaults to false: Mute is always propagated to the devices
            // (see IMMDeviceController docs), while Volume stays gated by the synchronization flag
            var device = CreateDevice("dev-1");
            devices.Add(device);

            controller.Mute = true;
            controller.Volume = 0.5f;
            device.Mute.ShouldBe(true);    // mute reaches the device even with sync off
            device.Volume.ShouldBeNull();  // volume is gated

            // once synchronization is on, volume propagates too
            controller.SynchronizationIsEnabled = true;
            controller.Volume = 0.7f;
            device.Volume.ShouldBe(0.7f);
        }

        [Test]
        public void ShouldPropagateDeviceChangesBackToController()
        {
            controller.SynchronizationIsEnabled = true;
            var device = CreateDevice("dev-1");
            devices.Add(device);

            device.Mute = true;
            controller.Mute.ShouldBe(true);

            device.Volume = 0.3f;
            controller.Volume.ShouldBe(0.3f);
        }

        [Test]
        public void ShouldReflectDeviceMuteBackButGateVolumeWhenSynchronizationIsDisabled()
        {
            // Mute is always reflected back to the collection (see IMMDeviceController docs), while
            // Volume stays gated by the synchronization flag (SynchronizationIsEnabled defaults to false)
            var device = CreateDevice("dev-1");
            devices.Add(device);

            device.Mute = true;
            device.Volume = 0.3f;
            controller.Mute.ShouldBe(true);    // mute reflects back even with sync off
            controller.Volume.ShouldBeNull();  // volume is gated

            // and an un-mute reflects back too
            device.Mute = false;
            controller.Mute.ShouldBe(false);
        }

        [Test]
        public void ShouldPropagateExternalDeviceMuteToAllDevicesWhenSynchronizationIsDisabled()
        {
            // Accepted consequence of always applying Mute: a device muted outside MicSwitch in
            // All-devices mode reflects back to the collection, which then mutes the other devices too
            var dev1 = CreateDevice("dev-1");
            var dev2 = CreateDevice("dev-2");
            devices.Add(dev1);
            devices.Add(dev2);

            dev1.Mute = true;   // external mute of a single device

            controller.Mute.ShouldBe(true);
            dev2.Mute.ShouldBe(true);   // cascades to the other device
        }

        [Test]
        public void ShouldApplyMuteButNotVolumeToNewlyJoinedDeviceWhenSynchronizationIsDisabled()
        {
            // A device joining while synchronization is off inherits the collection's Mute (always
            // applied, see IMMDeviceController docs) but keeps its own volume, since volume is only
            // synchronized when the flag is on
            controller.Mute = true;
            controller.Volume = 0.5f;

            var device = CreateDevice("dev-1");
            devices.Add(device);

            device.SynchronizationIsEnabled.ShouldBeFalse();
            device.Mute.ShouldBe(true);    // mute is inherited even with sync off
            device.Volume.ShouldBeNull();  // volume is gated
        }

        [Test]
        public void ShouldAggregateIsConnectedFromDevices()
        {
            controller.IsConnected.ShouldBeFalse();

            var device = CreateDevice("dev-1");
            devices.Add(device);
            controller.IsConnected.ShouldBeFalse();

            device.IsConnected = true;
            controller.IsConnected.ShouldBeTrue();

            device.IsConnected = false;
            controller.IsConnected.ShouldBeFalse();
        }

        private static TestDeviceController CreateDevice(string id) => new()
        {
            DeviceId = new MMDeviceId(id, $"Device {id}")
        };
    }

    /// <summary>
    ///     Reactive fake of <see cref="IMMDeviceController"/> - raises property changed
    ///     notifications so the collection controller's propagation paths can be observed.
    ///     <see cref="DisposableReactiveObject"/> provides Anchors, INPC and Dispose.
    /// </summary>
    internal sealed class TestDeviceController : DisposableReactiveObject, IMMDeviceController
    {
        private bool? mute;
        private float? volume;
        private bool synchronizationIsEnabled;
        private bool isConnected;

        public MMDeviceId DeviceId { get; set; }

        public bool? Mute
        {
            get => mute;
            set => RaiseAndSetIfChanged(ref mute, value);
        }

        public float? Volume
        {
            get => volume;
            set => RaiseAndSetIfChanged(ref volume, value);
        }

        public bool IsConnected
        {
            get => isConnected;
            set => RaiseAndSetIfChanged(ref isConnected, value);
        }

        public bool SynchronizationIsEnabled
        {
            get => synchronizationIsEnabled;
            set => RaiseAndSetIfChanged(ref synchronizationIsEnabled, value);
        }
    }
}