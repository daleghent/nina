using FluentAssertions;
using Moq;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Equipment.Model;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.ViewModel.Equipment.Camera;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace NINA.Test.ViewModel {

    [TestFixture]
    [Apartment(ApartmentState.STA)]
    [NonParallelizable]
    public class CameraVMTest {
        private Mock<IProfileService> profileService;
        private Mock<IProfile> profile;
        private Mock<IApplicationSettings> applicationSettings;
        private Mock<ICameraSettings> cameraSettings;
        private Mock<ICameraMediator> cameraMediator;
        private Mock<IFilterWheelMediator> filterWheelMediator;
        private Mock<IApplicationStatusMediator> applicationStatusMediator;
        private Mock<IDeviceChooserVM> deviceChooser;

        [SetUp]
        public void SetUp() {
            EnsureApplicationResources();

            profileService = new Mock<IProfileService>();
            profile = new Mock<IProfile>();
            applicationSettings = new Mock<IApplicationSettings>();
            cameraSettings = new Mock<ICameraSettings>();
            cameraMediator = new Mock<ICameraMediator>();
            filterWheelMediator = new Mock<IFilterWheelMediator>();
            applicationStatusMediator = new Mock<IApplicationStatusMediator>();
            deviceChooser = new Mock<IDeviceChooserVM>();

            applicationSettings.SetupProperty(x => x.DevicePollingInterval, 0);
            cameraSettings.SetupProperty(x => x.Id, string.Empty);
            cameraSettings.SetupProperty(x => x.LastDeviceName, string.Empty);
            cameraSettings.SetupProperty(x => x.PixelSize, 0);
            cameraSettings.SetupProperty(x => x.Gain, null);
            cameraSettings.SetupProperty(x => x.Offset, null);
            cameraSettings.SetupProperty(x => x.USBLimit, null);
            cameraSettings.SetupProperty(x => x.CoolingDuration, 2);
            cameraSettings.SetupProperty(x => x.WarmingDuration, 3);
            cameraSettings.SetupProperty(x => x.Temperature, -15);
            profile.SetupGet(x => x.ApplicationSettings).Returns(applicationSettings.Object);
            profile.SetupGet(x => x.CameraSettings).Returns(cameraSettings.Object);
            profileService.SetupGet(x => x.ActiveProfile).Returns(profile.Object);
            deviceChooser.SetupGet(x => x.Devices).Returns(new List<IDevice>());
            deviceChooser.Setup(x => x.GetEquipment()).Returns(Task.CompletedTask);
            filterWheelMediator.Setup(x => x.GetInfo()).Returns(new FilterWheelInfo());
        }

        /// <summary>
        /// Verifies that a successful camera connection populates camera metadata, persists profile settings,
        /// broadcasts a connected snapshot, raises Connected, and exposes the unwrapped physical camera via GetDevice.
        /// This protects mediator consumers that need camera capabilities immediately after connection.
        /// </summary>
        [Test]
        public async Task Connect_WhenCameraConnects_PopulatesInfoPersistsProfileAndBroadcastsConnectedInfo() {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            bool connectedRaised = false;
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            vm.Connected += (_, _) => {
                connectedRaised = true;
                return Task.CompletedTask;
            };

            bool connected = await vm.Connect();

            connected.Should().BeTrue();
            connectedRaised.Should().BeTrue();
            vm.Cam.Should().NotBeNull();
            vm.GetDevice().Should().BeSameAs(camera.Object);
            vm.CameraInfo.Connected.Should().BeTrue();
            vm.CameraInfo.DeviceId.Should().Be("camera");
            vm.CameraInfo.DisplayName.Should().Be("Camera Display");
            vm.CameraInfo.PixelSize.Should().Be(3.76);
            vm.CameraInfo.XSize.Should().Be(6248);
            vm.CameraInfo.YSize.Should().Be(4176);
            vm.CameraInfo.DefaultGain.Should().Be(120);
            vm.CameraInfo.DefaultOffset.Should().Be(8);
            cameraSettings.Object.Id.Should().Be("camera");
            cameraSettings.Object.LastDeviceName.Should().Be("Camera Display");
            cameraSettings.Object.PixelSize.Should().Be(3.76);
            cameraMediator.Verify(x => x.RegisterHandler(vm), Times.Once);
            cameraMediator.Verify(x => x.Broadcast(It.Is<CameraInfo>(info => info.Connected && info.DeviceId == "camera" && info.XSize == 6248)), Times.AtLeastOnce);
            applicationStatusMediator.Verify(x => x.StatusUpdate(It.Is<ApplicationStatus>(status => status.Source == vm.Title && !string.IsNullOrEmpty(status.Status))), Times.Once);
            applicationStatusMediator.Verify(x => x.StatusUpdate(It.Is<ApplicationStatus>(status => status.Source == vm.Title && status.Status == string.Empty)), Times.Once);
        }

        /// <summary>
        /// Verifies that selecting the dummy "No_Device" camera choice persists the disabled-device state without connecting.
        /// This protects profiles that intentionally run without a camera attached.
        /// </summary>
        [Test]
        public async Task Connect_WhenNoDeviceSelected_PersistsNoDeviceAndDoesNotConnect() {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            camera.SetupGet(x => x.Id).Returns("No_Device");
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);

            bool connected = await vm.Connect();

            connected.Should().BeFalse();
            cameraSettings.Object.Id.Should().Be("No_Device");
            cameraSettings.Object.LastDeviceName.Should().BeEmpty();
            camera.Verify(x => x.Connect(It.IsAny<CancellationToken>()), Times.Never);
        }

        /// <summary>
        /// Verifies that a driver-reported camera connection failure leaves the VM disconnected and does not retain the camera reference.
        /// This protects retry behavior after a camera driver declines a connection without throwing.
        /// </summary>
        [Test]
        public async Task Connect_WhenCameraReturnsFalse_LeavesDisconnectedState() {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: false);
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);

            bool connected = await vm.Connect();

            connected.Should().BeFalse();
            vm.Cam.Should().BeNull();
            vm.CameraInfo.Connected.Should().BeFalse();
        }

        /// <summary>
        /// Verifies that disconnect resets the camera state, calls the driver disconnect method, raises Disconnected,
        /// and broadcasts a disconnected CameraInfo snapshot.
        /// This protects profile-change and shutdown cleanup paths.
        /// </summary>
        [Test]
        public async Task Disconnect_AfterConnected_ClearsStateAndBroadcastsDisconnectedInfo() {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            bool disconnectedRaised = false;
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            vm.Disconnected += (_, _) => {
                disconnectedRaised = true;
                return Task.CompletedTask;
            };
            await vm.Connect();

            await vm.Disconnect();

            disconnectedRaised.Should().BeTrue();
            vm.Cam.Should().BeNull();
            vm.CameraInfo.Connected.Should().BeFalse();
            camera.Verify(x => x.Disconnect(), Times.AtLeastOnce);
            cameraMediator.Verify(x => x.Broadcast(It.Is<CameraInfo>(info => !info.Connected)), Times.AtLeastOnce);
        }

        /// <summary>
        /// Verifies that common driver command calls are gated by connection state and forwarded only while connected.
        /// This protects plugin and diagnostics callers from sending commands to an absent camera.
        /// </summary>
        [Test]
        public async Task DriverCommands_AreForwardedOnlyWhenConnected() {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            camera.Setup(x => x.Action("cool", "now")).Returns("cooling");
            camera.Setup(x => x.SendCommandString(":GV#", true)).Returns("version");
            camera.Setup(x => x.SendCommandBool(":CHK#", false)).Returns(true);
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);

            vm.Action("cool", "now").Should().BeNull();
            vm.SendCommandString(":GV#").Should().BeNull();
            vm.SendCommandBool(":CHK#", false).Should().BeFalse();
            vm.SendCommandBlind(":STOP#", false);
            camera.Verify(x => x.SendCommandBlind(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);

            await vm.Connect();

            vm.Action("cool", "now").Should().Be("cooling");
            vm.SendCommandString(":GV#").Should().Be("version");
            vm.SendCommandBool(":CHK#", false).Should().BeTrue();
            vm.SendCommandBlind(":STOP#", false);
            camera.Verify(x => x.SendCommandBlind(":STOP#", false), Times.Once);
        }

        /// <summary>
        /// Verifies that camera setting helpers update both driver state and CameraInfo while broadcasting the updated snapshot.
        /// This protects UI controls and mediators that change readout mode, USB limit, and binning after connection.
        /// </summary>
        [Test]
        public async Task CameraSetters_WhenConnected_UpdateDriverInfoAndBroadcast() {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            short binX = 1;
            short binY = 1;
            int usbLimit = 40;
            short readoutMode = 0;
            camera.SetupGet(x => x.BinX).Returns(() => binX);
            camera.SetupGet(x => x.BinY).Returns(() => binY);
            camera.SetupSet(x => x.USBLimit = It.IsAny<int>()).Callback<int>(value => usbLimit = value);
            camera.SetupGet(x => x.USBLimit).Returns(() => usbLimit);
            camera.SetupSet(x => x.ReadoutMode = It.IsAny<short>()).Callback<short>(value => readoutMode = value);
            camera.SetupGet(x => x.ReadoutMode).Returns(() => readoutMode);
            camera.Setup(x => x.SetBinning(It.IsAny<short>(), It.IsAny<short>())).Callback<short, short>((x, y) => {
                binX = x;
                binY = y;
            });
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            await vm.Connect();

            vm.SetReadoutMode(1);
            vm.SetUSBLimit(80);
            vm.SetBinning(2, 2);

            vm.CameraInfo.ReadoutMode.Should().Be(1);
            vm.CameraInfo.USBLimit.Should().Be(80);
            vm.CameraInfo.BinX.Should().Be(2);
            vm.CameraInfo.BinY.Should().Be(2);
            camera.VerifySet(x => x.ReadoutMode = 1, Times.Once);
            camera.VerifySet(x => x.USBLimit = 80, Times.Once);
            camera.Verify(x => x.SetBinning(2, 2), Times.Once);
            cameraMediator.Verify(x => x.Broadcast(It.Is<CameraInfo>(info => info.Connected && info.BinX == 2 && info.BinY == 2)), Times.AtLeastOnce);
        }

        /// <summary>
        /// Verifies that SetBinning is a safe no-op before a camera is connected.
        /// This protects mediator callers and UI controls from null-reference failures when binning commands arrive while disconnected.
        /// </summary>
        [Test]
        public void SetBinning_WhenDisconnected_DoesNotThrowOrBroadcast() {
            CameraVM vm = CreateVm();

            Action setBinning = () => vm.SetBinning(2, 2);

            setBinning.Should().NotThrow();
            vm.CameraInfo.BinX.Should().Be(0);
            vm.CameraInfo.BinY.Should().Be(0);
            cameraMediator.Verify(x => x.Broadcast(It.Is<CameraInfo>(info => info.BinX == 2 && info.BinY == 2)), Times.Never);
        }

        [Test]
        [TestCase(0, -10)]
        [TestCase(-20, -10)]
        public async Task CoolCamera_WhenTemperatureStartsOutsideTolerance_WaitsInEitherDirection(double currentTemperature, double targetTemperature) {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            camera.SetupGet(x => x.Temperature).Returns(currentTemperature);
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            await vm.Connect();
            using CancellationTokenSource cancellationTokenSource = new();
            cancellationTokenSource.Cancel();

            Func<Task> coolCamera = () => vm.CoolCamera(
                targetTemperature,
                TimeSpan.Zero,
                new Progress<ApplicationStatus>(),
                cancellationTokenSource.Token);

            await coolCamera.Should().ThrowAsync<OperationCanceledException>();
            camera.VerifySet(x => x.TemperatureSetPoint = currentTemperature, Times.Once);
        }

        [Test]
        [TestCase(-11, -10)]
        [TestCase(-9, -10)]
        public async Task CoolCamera_WhenTemperatureIsAtToleranceBoundary_CompletesImmediately(double currentTemperature, double targetTemperature) {
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            camera.SetupGet(x => x.Temperature).Returns(currentTemperature);
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            await vm.Connect();
            using CancellationTokenSource cancellationTokenSource = new();
            cancellationTokenSource.Cancel();

            bool success = await vm.CoolCamera(
                targetTemperature,
                TimeSpan.Zero,
                new Progress<ApplicationStatus>(),
                cancellationTokenSource.Token);

            success.Should().BeTrue();
            camera.VerifySet(x => x.TemperatureSetPoint = targetTemperature, Times.Once);
        }

        [Test]
        public async Task CoolCamera_WhenTemperatureIsPastOppositeToleranceBoundary_ContinuesWaiting() {
            const double currentTemperature = -12;
            const double targetTemperature = -10;
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            camera.SetupGet(x => x.Temperature).Returns(currentTemperature);
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            await vm.Connect();
            using CancellationTokenSource cancellationTokenSource = new();
            cancellationTokenSource.Cancel();

            Func<Task> coolCamera = () => vm.CoolCamera(
                targetTemperature,
                TimeSpan.Zero,
                new Progress<ApplicationStatus>(),
                cancellationTokenSource.Token);

            await coolCamera.Should().ThrowAsync<OperationCanceledException>();
            camera.VerifySet(x => x.TemperatureSetPoint = currentTemperature, Times.Once);
        }

        [Test]
        public async Task CoolCamera_WhenRampIsShorterThanCheckpoint_AppliesExactTargetBeforeWaiting() {
            const double currentTemperature = 0;
            const double targetTemperature = -10;
            List<double> setPoints = new();
            CameraVM vm = CreateVm();
            Mock<ICamera> camera = CreateCamera(connects: true);
            camera.SetupGet(x => x.Temperature).Returns(currentTemperature);
            camera.SetupSet(x => x.TemperatureSetPoint = It.IsAny<double>()).Callback<double>(setPoint => setPoints.Add(setPoint));
            deviceChooser.SetupGet(x => x.SelectedDevice).Returns(camera.Object);
            await vm.Connect();
            using CancellationTokenSource cancellationTokenSource = new();
            cancellationTokenSource.Cancel();

            Func<Task> coolCamera = () => vm.CoolCamera(
                targetTemperature,
                TimeSpan.FromSeconds(10),
                new Progress<ApplicationStatus>(),
                cancellationTokenSource.Token);

            await coolCamera.Should().ThrowAsync<OperationCanceledException>();
            setPoints.Should().Equal(targetTemperature, currentTemperature);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RescanCommand_KeepsDeviceDiscoveryOffCallerThread(bool deferredDiscovery) {
            int callerThread = Environment.CurrentManagedThreadId;
            CameraVM vm = CreateVm();
            var command = (AsyncCommandBase)vm.RescanDevicesCommand;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5))) {
                while (!command.CanExecute(null)) {
                    await Task.Delay(10, timeout.Token);
                }
            }
            deviceChooser.Invocations.Clear();
            var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int resultThread = callerThread;
            deviceChooser.Setup(x => x.GetEquipment()).Returns(() => {
                started.TrySetResult(Environment.CurrentManagedThreadId);
                return deferredDiscovery ? release.Task : Task.CompletedTask;
            });
            deviceChooser.SetupGet(x => x.Devices).Returns(() => {
                resultThread = Environment.CurrentManagedThreadId;
                return new List<IDevice>();
            });

            Task execution = command.ExecuteAsync(null);
            try {
                (await started.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().NotBe(callerThread);
                if (deferredDiscovery) {
                    command.CanExecute(null).Should().BeFalse();
                }
                release.TrySetResult();
                await execution.WaitAsync(TimeSpan.FromSeconds(5));
                resultThread.Should().NotBe(callerThread);
                command.CanExecute(null).Should().BeTrue();
                deviceChooser.Verify(x => x.GetEquipment(), Times.Once);
            } finally {
                release.TrySetResult();
                await execution.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        [TestCase(CaptureSequence.ImageTypes.DARK)]
        [TestCase(CaptureSequence.ImageTypes.BIAS)]
        public async Task OpaqueCalibrationWaitsForConfirmedSlotBeforeExposing(string type) {
            var settings = new NINA.Profile.FilterWheelSettings { UseOpaqueFilterForDarkAndBias = true };
            var clear = new FilterInfo("arbitrary", 0, 0);
            var opaque = new FilterInfo("slot B", 0, 1) { FilterType = FilterType.Opaque };
            settings.FilterWheelFilters.Add(new FilterInfo("slot C", 0, 2) { FilterType = FilterType.Opaque });
            settings.FilterWheelFilters.Add(opaque);
            settings.FilterWheelFilters.Add(clear);
            profile.SetupGet(p => p.FilterWheelSettings).Returns(settings);
            var wheel = new FilterWheelInfo { Connected = true, SelectedFilter = clear };
            filterWheelMediator.Setup(w => w.GetInfo()).Returns(wheel);
            var move = new TaskCompletionSource<FilterInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            filterWheelMediator.Setup(w => w.ChangeFilter(opaque, It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>())).Returns(move.Task);
            filterWheelMediator.Setup(w => w.ChangeFilter(clear, CancellationToken.None, It.IsAny<IProgress<ApplicationStatus>>()))
                .ReturnsAsync(() => wheel.SelectedFilter = clear);
            var camera = CreateCamera(connects: true);
            deviceChooser.SetupGet(d => d.SelectedDevice).Returns(camera.Object);
            var vm = CreateVm();
            await vm.Connect();

            var sequence = new CaptureSequence(0.01, type, clear, new BinningMode(1, 1), 3) { ProgressExposureCount = 2 };
            var progress = new Progress<ApplicationStatus>();
            await using (OpaqueFilterSeries.Begin()) {
                var capture = vm.Capture(sequence, CancellationToken.None, progress);
                camera.Verify(c => c.StartExposure(It.IsAny<CaptureSequence>()), Times.Never);
                wheel.SelectedFilter = opaque;
                move.SetResult(opaque);
                await capture;
                await vm.Capture(sequence, CancellationToken.None, progress);
                wheel.SelectedFilter.Should().BeSameAs(opaque);
            }

            wheel.SelectedFilter.Should().BeSameAs(clear);
            filterWheelMediator.Verify(w => w.ChangeFilter(clear, CancellationToken.None, It.IsAny<IProgress<ApplicationStatus>>()), Times.Once);
            camera.Verify(c => c.StartExposure(It.Is<CaptureSequence>(s => s.ImageType == type
                && s.FilterType == opaque && s.ProgressExposureCount == 2)), Times.Exactly(2));
            filterWheelMediator.Verify(w => w.ChangeFilter(opaque, It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>()), Times.Once);
            sequence.FilterType.Should().BeSameAs(clear);
            await vm.Disconnect();
        }

        [Test]
        public async Task StopDuringOpaqueMoveWaitsForTheWheelAndRestoresWithoutExposing() {
            var original = new FilterInfo("green", 0, 0);
            var opaque = new FilterInfo("slide", 0, 1) { FilterType = FilterType.Opaque };
            var settings = new NINA.Profile.FilterWheelSettings { UseOpaqueFilterForDarkAndBias = true };
            settings.FilterWheelFilters.Add(original);
            settings.FilterWheelFilters.Add(opaque);
            profile.SetupGet(p => p.FilterWheelSettings).Returns(settings);
            var info = new FilterWheelInfo { Connected = true, SelectedFilter = original };
            filterWheelMediator.Setup(w => w.GetInfo()).Returns(info);
            var arrived = new TaskCompletionSource<FilterInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            filterWheelMediator.Setup(w => w.ChangeFilter(opaque, It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>()))
                .Returns((FilterInfo _, CancellationToken moveToken, IProgress<ApplicationStatus> _) => arrived.Task.WaitAsync(moveToken));
            filterWheelMediator.Setup(w => w.ChangeFilter(original, CancellationToken.None, It.IsAny<IProgress<ApplicationStatus>>()))
                .ReturnsAsync(() => info.SelectedFilter = original);
            var camera = CreateCamera(connects: true);
            deviceChooser.SetupGet(d => d.SelectedDevice).Returns(camera.Object);
            var vm = CreateVm();
            await vm.Connect();

            using var stop = new CancellationTokenSource();
            try {
                var capture = vm.Capture(new CaptureSequence { ImageType = CaptureSequence.ImageTypes.BIAS }, stop.Token, new Progress<ApplicationStatus>());
                stop.Cancel();
                capture.IsCompleted.Should().BeFalse();
                info.SelectedFilter = opaque;
                arrived.SetResult(opaque);

                Func<Task> finish = () => capture;
                await finish.Should().ThrowAsync<OperationCanceledException>();
                info.SelectedFilter.Should().BeSameAs(original);
                camera.Verify(c => c.StartExposure(It.IsAny<CaptureSequence>()), Times.Never);
            } finally {
                await vm.Disconnect();
            }
        }

        [TestCase("complete")]
        [TestCase("cancel")]
        [TestCase("failure")]
        [TestCase("already opaque")]
        [TestCase("manual selection")]
        [TestCase("wheel replaced")]
        [TestCase("return failed")]
        public async Task StandaloneDarkRestoresThePhysicalStartingSlot(string outcome) {
            var previous = new FilterInfo("green", 0, 3);
            var requested = new FilterInfo("red", 0, 1);
            var opaque = new FilterInfo("slide", 0, 2) { FilterType = FilterType.Opaque };
            var settings = new NINA.Profile.FilterWheelSettings { UseOpaqueFilterForDarkAndBias = true };
            settings.FilterWheelFilters.Add(previous);
            settings.FilterWheelFilters.Add(requested);
            settings.FilterWheelFilters.Add(opaque);
            profile.SetupGet(p => p.FilterWheelSettings).Returns(settings);
            var info = new FilterWheelInfo { Connected = true, DeviceId = "wheel", SelectedFilter = outcome == "already opaque" ? opaque : previous };
            filterWheelMediator.Setup(w => w.GetInfo()).Returns(info);
            var moves = new List<short>();
            filterWheelMediator.Setup(w => w.ChangeFilter(It.IsAny<FilterInfo>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>()))
                .ReturnsAsync((FilterInfo filter, CancellationToken token, IProgress<ApplicationStatus> _) => {
                    token.ThrowIfCancellationRequested();
                    moves.Add(filter.Position);
                    if (filter == previous && outcome == "return failed") {
                        return info.SelectedFilter;
                    }

                    return info.SelectedFilter = filter;
                });

            using var stop = new CancellationTokenSource();
            var camera = CreateCamera(connects: true);
            camera.Setup(c => c.StartExposure(It.IsAny<CaptureSequence>())).Callback(() => {
                info.SelectedFilter.Should().BeSameAs(opaque);
                switch (outcome) {
                    case "cancel":
                        stop.Cancel();
                        break;
                    case "failure":
                        throw new InvalidOperationException("camera failed");
                    case "manual selection":
                        info.SelectedFilter = requested;
                        break;
                    case "wheel replaced":
                        info.DeviceId = "replacement";
                        break;
                }
            });

            deviceChooser.SetupGet(d => d.SelectedDevice).Returns(camera.Object);
            var vm = CreateVm();
            await vm.Connect();
            try {
                var dark = new CaptureSequence(0.01, CaptureSequence.ImageTypes.DARK, requested, new BinningMode(1, 1), 1);
                Func<Task> capture = () => vm.Capture(dark, stop.Token, new Progress<ApplicationStatus>());
                if (outcome == "cancel") {
                    await capture.Should().ThrowAsync<OperationCanceledException>();
                } else if (outcome == "failure") {
                    await capture.Should().ThrowAsync<InvalidOperationException>();
                } else if (outcome is "wheel replaced" or "return failed") {
                    await capture.Should().ThrowAsync<NINA.Equipment.Exceptions.CameraExposureFailedException>();
                } else {
                    await capture();
                }

                if (outcome == "already opaque") {
                    moves.Should().BeEmpty();
                } else if (outcome is "manual selection" or "wheel replaced") {
                    moves.Should().Equal(opaque.Position);
                } else {
                    moves.Should().Equal(opaque.Position, previous.Position);
                }

                if (outcome is "complete" or "cancel" or "failure") {
                    info.SelectedFilter.Should().BeSameAs(previous);
                }
                dark.FilterType.Should().BeSameAs(requested);
            } finally {
                await vm.Disconnect();
            }
        }

        [TestCase(false, false, false)]
        [TestCase(true, true, false)]
        [TestCase(true, false, false)]
        [TestCase(true, false, true)]
        public async Task UnconfirmedOpaqueFilterPreventsDarkExposure(bool connected, bool moving, bool missing) {
            var settings = new NINA.Profile.FilterWheelSettings { UseOpaqueFilterForDarkAndBias = true };
            var opaque = new FilterInfo("blocked", 0, 2) { FilterType = FilterType.Opaque };
            if (!missing) {
                settings.FilterWheelFilters.Add(opaque);
            }

            profile.SetupGet(p => p.FilterWheelSettings).Returns(settings);
            var wheel = new FilterWheelInfo { Connected = connected, IsMoving = moving, SelectedFilter = moving ? opaque : null };
            filterWheelMediator.Setup(w => w.GetInfo()).Returns(wheel);
            filterWheelMediator.Setup(w => w.ChangeFilter(opaque, It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>())).ReturnsAsync(opaque);
            var camera = CreateCamera(connects: true);
            deviceChooser.SetupGet(d => d.SelectedDevice).Returns(camera.Object);
            var vm = CreateVm();
            await vm.Connect();

            Func<Task> capture = () => vm.Capture(new CaptureSequence { ImageType = CaptureSequence.ImageTypes.DARK },
                CancellationToken.None, new Progress<ApplicationStatus>());
            await capture.Should().ThrowAsync<NINA.Equipment.Exceptions.CameraExposureFailedException>();
            camera.Verify(c => c.StartExposure(It.IsAny<CaptureSequence>()), Times.Never);
            await vm.Disconnect();
        }

        [Test]
        public async Task FlatThroughOpaqueSlotIsSkippedAndDisabledDarkOptionLeavesWheelAlone() {
            var opaque = new FilterInfo("block", 0, 1) { FilterType = FilterType.Opaque };
            var settings = new NINA.Profile.FilterWheelSettings();
            settings.FilterWheelFilters.Add(opaque);
            profile.SetupGet(p => p.FilterWheelSettings).Returns(settings);
            var wheel = new FilterWheelInfo { Connected = true, SelectedFilter = new FilterInfo("driver name", 0, 1) };
            filterWheelMediator.Setup(w => w.GetInfo()).Returns(wheel);
            var camera = CreateCamera(connects: true);
            deviceChooser.SetupGet(d => d.SelectedDevice).Returns(camera.Object);
            var vm = CreateVm();
            await vm.Connect();
            var progress = new Progress<ApplicationStatus>();
            var sequence = new CaptureSequence { ImageType = CaptureSequence.ImageTypes.FLAT, ExposureTime = 0.01 };

            Func<Task> capture = () => vm.Capture(sequence, CancellationToken.None, progress);
            await capture.Should().ThrowAsync<SequenceItemSkippedException>();
            camera.Verify(c => c.StartExposure(It.IsAny<CaptureSequence>()), Times.Never);

            sequence.ImageType = CaptureSequence.ImageTypes.DARK;
            wheel.SelectedFilter = new FilterInfo("red", 0, 0);
            await capture();
            camera.Verify(c => c.StartExposure(It.Is<CaptureSequence>(s => s.FilterType.Position == 0)), Times.Once);
            filterWheelMediator.Verify(w => w.ChangeFilter(It.IsAny<FilterInfo>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>()), Times.Never);
            await vm.Disconnect();
        }

        private CameraVM CreateVm() {
            return new CameraVM(profileService.Object, cameraMediator.Object, filterWheelMediator.Object, applicationStatusMediator.Object, deviceChooser.Object);
        }

        private static Mock<ICamera> CreateCamera(bool connects) {
            Mock<ICamera> camera = new Mock<ICamera>();
            bool connected = false;
            camera.SetupGet(x => x.Id).Returns("camera");
            camera.SetupGet(x => x.Name).Returns("Camera");
            camera.SetupGet(x => x.DisplayName).Returns("Camera Display");
            camera.SetupGet(x => x.Description).Returns("Camera description");
            camera.SetupGet(x => x.DriverInfo).Returns("Driver info");
            camera.SetupGet(x => x.DriverVersion).Returns("1.2.3");
            camera.SetupGet(x => x.SupportedActions).Returns(new List<string> { "cool" });
            camera.SetupGet(x => x.Connected).Returns(() => connected);
            camera.SetupGet(x => x.BinX).Returns((short)1);
            camera.SetupGet(x => x.BinY).Returns((short)1);
            camera.SetupGet(x => x.BinningModes).Returns(new AsyncObservableCollection<BinningMode> { new BinningMode(1, 1), new BinningMode(2, 2) });
            camera.SetupGet(x => x.CameraState).Returns(CameraStates.Idle);
            camera.SetupGet(x => x.CanSubSample).Returns(true);
            camera.SetupGet(x => x.ExposureMin).Returns(0.001);
            camera.SetupGet(x => x.ExposureMax).Returns(3600);
            camera.SetupGet(x => x.CameraXSize).Returns(6248);
            camera.SetupGet(x => x.CameraYSize).Returns(4176);
            camera.SetupGet(x => x.CoolerOn).Returns(true);
            camera.SetupGet(x => x.CoolerPower).Returns(45.5);
            camera.SetupGet(x => x.HasDewHeater).Returns(true);
            camera.SetupGet(x => x.DewHeaterOn).Returns(false);
            camera.SetupGet(x => x.CanSetGain).Returns(true);
            camera.SetupGet(x => x.CanGetGain).Returns(true);
            camera.SetupGet(x => x.Gains).Returns(new List<int> { 0, 120, 240 });
            camera.SetupGet(x => x.GainMin).Returns(0);
            camera.SetupGet(x => x.GainMax).Returns(240);
            camera.SetupGet(x => x.Gain).Returns(120);
            camera.SetupGet(x => x.HasShutter).Returns(false);
            camera.SetupGet(x => x.CanSetTemperature).Returns(true);
            camera.SetupGet(x => x.EnableSubSample).Returns(false);
            camera.SetupGet(x => x.CanShowLiveView).Returns(true);
            camera.SetupGet(x => x.LiveViewEnabled).Returns(false);
            camera.SetupGet(x => x.CanSetOffset).Returns(true);
            camera.SetupGet(x => x.OffsetMin).Returns(0);
            camera.SetupGet(x => x.OffsetMax).Returns(50);
            camera.SetupGet(x => x.Offset).Returns(8);
            camera.SetupGet(x => x.PixelSizeX).Returns(3.76);
            camera.SetupGet(x => x.PixelSizeY).Returns(3.76);
            camera.SetupGet(x => x.Temperature).Returns(-10.2);
            camera.SetupGet(x => x.TemperatureSetPoint).Returns(-15);
            camera.SetupGet(x => x.HasBattery).Returns(true);
            camera.SetupGet(x => x.BatteryLevel).Returns(91);
            camera.SetupGet(x => x.BitDepth).Returns(16);
            camera.SetupGet(x => x.ElectronsPerADU).Returns(0.42);
            camera.SetupGet(x => x.ReadoutMode).Returns((short)0);
            camera.SetupGet(x => x.ReadoutModeForNormalImages).Returns((short)0);
            camera.SetupGet(x => x.ReadoutModeForSnapImages).Returns((short)1);
            camera.SetupGet(x => x.ReadoutModes).Returns(new List<string> { "Normal", "Fast" });
            camera.SetupGet(x => x.SensorType).Returns(SensorType.Monochrome);
            camera.SetupGet(x => x.BayerOffsetX).Returns((short)0);
            camera.SetupGet(x => x.BayerOffsetY).Returns((short)0);
            camera.SetupGet(x => x.USBLimitMin).Returns(40);
            camera.SetupGet(x => x.USBLimitMax).Returns(100);
            camera.SetupGet(x => x.USBLimit).Returns(40);
            camera.SetupGet(x => x.CanSetUSBLimit).Returns(true);
            camera.Setup(x => x.Connect(It.IsAny<CancellationToken>())).Returns(() => {
                connected = connects;
                return Task.FromResult(connects);
            });
            camera.Setup(x => x.Disconnect()).Callback(() => connected = false);
            return camera;
        }

        private static void EnsureApplicationResources() {
            var application = Application.Current ?? new Application {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };

            application.Resources["PuzzlePieceSVG"] = new GeometryGroup();
            application.Resources["CameraSVG"] = new GeometryGroup();
        }
    }
}
