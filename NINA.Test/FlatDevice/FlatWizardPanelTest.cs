using FluentAssertions;
using Moq;
using NINA.Core.Enum;
using NINA.Core.Interfaces;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyFlatDevice;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Model;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Logic;
using NINA.Test.Sequencer.SequenceItem.FlatDevice;
using NINA.ViewModel.FlatWizard;
using System.Windows;

namespace NINA.Test.FlatDevice {
    [TestFixture, NonParallelizable]
    public class FlatWizardPanelTest {
        private NINA.Profile.Profile profile = null!;
        private DirectoryInfo output = null!;
        private Mock<ICameraMediator> camera = null!;
        private Mock<IFlatDeviceMediator> panel = null!;
        private Mock<IImagingMediator> preview = null!;
        private Mock<IMyMessageBoxVM> prompts = null!;
        private FlatDeviceInfo device = null!;
        private SymbolBroker symbols = null!;
        private FlatWizardVM wizard = null!;

        [SetUp]
        public void SetUp() {
            output = Directory.CreateTempSubdirectory();
            profile = new NINA.Profile.Profile();
            profile.ImageFileSettings.FilePath = output.FullName;
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            var wheel = Mock.Of<IFilterWheelMediator>(w => w.GetInfo() == new FilterWheelInfo { Connected = true });
            camera = new Mock<ICameraMediator>();
            camera.Setup(c => c.GetInfo()).Returns(new CameraInfo { Connected = true, BitDepth = 16 });
            camera.Setup(c => c.IsFreeToCapture(It.IsAny<ICameraConsumer>())).Returns(true);
            preview = new Mock<IImagingMediator>();
            prompts = new Mock<IMyMessageBoxVM>();
            device = new FlatDeviceInfo { Connected = true, SupportsOpenClose = true, SupportsOnOff = true, MaxBrightness = 100 };
            panel = new Mock<IFlatDeviceMediator>();
            panel.Setup(p => p.GetInfo()).Returns(device);
            panel.Setup(p => p.OpenCover(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Callback(() => device.CoverState = CoverState.Open);
            panel.Setup(p => p.CloseCover(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Callback(() => device.CoverState = CoverState.Closed);
            panel.Setup(p => p.ToggleLight(It.IsAny<bool>(), It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Callback((bool on, IProgress<ApplicationStatus> _, CancellationToken _) => device.LightOn = on);
            panel.Setup(p => p.SetBrightness(It.IsAny<int>(), It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Callback((int value, IProgress<ApplicationStatus> _, CancellationToken _) => device.Brightness = value);

            var filters = profile.FilterWheelSettings.FilterWheelFilters;
            foreach (var name in new[] { "Red", "Green", "Blue" }) {
                filters.Add(new FilterInfo(name, 0, (short)filters.Count));
            }

            symbols = new SymbolBroker(profiles, Mock.Of<ISwitchMediator>(), Mock.Of<IWeatherDataMediator>(), camera.Object,
                Mock.Of<IDomeMediator>(), panel.Object, wheel, Mock.Of<IRotatorMediator>(), Mock.Of<ISafetyMonitorMediator>(),
                Mock.Of<IFocuserMediator>(), Mock.Of<ITelescopeMediator>(), Mock.Of<IGuiderMediator>(), preview.Object);
            symbols.UpdateDeviceInfo(wheel.GetInfo());
            wizard = FlatWizardTestFactory.Create(profiles, camera.Object, wheel, device: panel.Object,
                preview: preview.Object, symbols: symbols, prompts: prompts.Object);
            wizard.UpdateDeviceInfo(camera.Object.GetInfo());
            wizard.UpdateDeviceInfo(wheel.GetInfo());
            wizard.UpdateDeviceInfo(device);
            wizard.FlatCount = 1;
            wizard.DarkFlatCount = 1;

            foreach (var row in wizard.Filters) {
                row.IsChecked = true;
                row.Settings.MinFlatExposureTime = 1;
                row.Settings.MaxFlatExposureTime = 3;
                row.Settings.MaxAbsoluteFlatDeviceBrightness = 60;
                row.Settings.HistogramMeanTarget = 0.5;
            }
        }

        [TearDown]
        public void TearDown() {
            wizard?.Dispose();
            symbols.Dispose();
            profile.Dispose();
            output.Delete(true);
        }

        [TestCase(FlatWizardMode.DYNAMICEXPOSURE, true, false, 2)]
        [TestCase(FlatWizardMode.DYNAMICBRIGHTNESS, false, true, 3)]
        [TestCase(FlatWizardMode.DYNAMICEXPOSURE, false, false, 2)]
        public async Task FailedFilterIsSkippedAndSuccessfulFiltersSupplyTheirOwnDarkFlats(
            FlatWizardMode mode, bool openForDarks, bool openWhenDone, double expectedExposure) {
            wizard.FlatWizardMode = mode;
            profile.FlatWizardSettings.OpenForDarkFlats = openForDarks;
            profile.FlatWizardSettings.OpenWhenDone = openWhenDone;
            prompts.Setup(p => p.Show(It.IsAny<string>(), It.IsAny<string>(), MessageBoxButton.OKCancel, MessageBoxResult.OK))
                .Returns(MessageBoxResult.OK);
            var metered = new List<string>();
            var darks = new List<(string Filter, double Exposure, CoverState Cover)>();
            preview.Setup(p => p.CaptureImage(
                    It.Is<CaptureSequence>(s => s.ImageType == CaptureSequence.ImageTypes.FLAT),
                    It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>(), ""))
                .ReturnsAsync((CaptureSequence sequence, CancellationToken _, IProgress<ApplicationStatus> _, string _) => {
                    metered.Add(sequence.FilterType.Name);
                    if (sequence.FilterType.Name == "Red") {
                        throw new IOException("Simulated readout failure");
                    }

                    return SkyFlatTest.CreateExposureData(32768);
                });
            preview.Setup(p => p.CaptureImage(
                    It.Is<CaptureSequence>(s => s.ImageType == CaptureSequence.ImageTypes.DARK),
                    It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>(), ""))
                .ReturnsAsync((CaptureSequence sequence, CancellationToken _, IProgress<ApplicationStatus> _, string _) => {
                    sequence.ImageType.Should().Be(CaptureSequence.ImageTypes.DARK);
                    device.LightOn.Should().BeFalse();
                    darks.Add((sequence.FilterType.Name, sequence.ExposureTime, device.CoverState));
                    return SkyFlatTest.CreateExposureData(0);
                });
            wizard.Filters.Last().Settings.MinFlatExposureTime += 2;
            wizard.Filters.Last().Settings.MaxFlatExposureTime += 2;

            var result = await wizard.StartFlatMagic(wizard.Filters, default);

            result.Should().BeTrue();
            metered.Should().Equal("Red", "Green", "Blue");
            var darkCover = openWhenDone || openForDarks ? CoverState.Open : CoverState.Closed;
            darks.Should().Equal(("Green", expectedExposure, darkCover), ("Blue", expectedExposure + 2, darkCover));
            wizard.CalculatedExposureTime.Should().Be(expectedExposure + 2);
            wizard.CalculatedHistogramMean.Should().Be(32768);
            device.CoverState.Should().Be(openWhenDone ? CoverState.Open : CoverState.Closed);
            panel.Verify(p => p.OpenCover(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()),
                Times.Exactly(openWhenDone || openForDarks ? 2 : 0));
        }

        [Test]
        public async Task SingleDynamicExposureCanMeterAManuallyIlluminatedSource() {
            device.Connected = false;
            wizard.UpdateDeviceInfo(device);
            wizard.FlatWizardMode = FlatWizardMode.DYNAMICEXPOSURE;
            wizard.DarkFlatCount = 0;
            wizard.SelectedFilter = wizard.Filters[1].Filter;
            wizard.SingleFlatWizardFilterSettings.Settings.MinFlatExposureTime = 1;
            wizard.SingleFlatWizardFilterSettings.Settings.MaxFlatExposureTime = 5;
            preview.Setup(p => p.CaptureImage(
                    It.IsAny<CaptureSequence>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>(), ""))
                .ReturnsAsync(SkyFlatTest.CreateExposureData(32768));

            var result = await wizard.StartFlatMagic([wizard.SingleFlatWizardFilterSettings], default);

            result.Should().BeTrue();
            wizard.CalculatedExposureTime.Should().Be(3);
            wizard.CalculatedHistogramMean.Should().Be(32768);
            panel.Verify(p => p.SetBrightness(
                It.IsAny<int>(), It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Test]
        public async Task CancellingFilterPreparationReleasesTheCaptureBlock() {
            wizard.PauseBetweenFilters = true;
            prompts.Setup(p => p.Show(It.IsAny<string>(), It.IsAny<string>(), MessageBoxButton.OKCancel, MessageBoxResult.OK))
                .Returns(MessageBoxResult.Cancel);

#pragma warning disable CS0618 // The wizard exposes the existing async command contract.
            var command = (AsyncCommand<bool>)wizard.StartMultiFlatSequenceCommand;
#pragma warning restore CS0618
            await command.ExecuteAsync(null);

            command.Execution.Result.Should().BeTrue();
            camera.Verify(c => c.RegisterCaptureBlock(wizard), Times.Once);
            camera.Verify(c => c.ReleaseCaptureBlock(wizard), Times.Once);
            preview.Verify(p => p.CaptureImage(
                    It.IsAny<CaptureSequence>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>(), ""), Times.Never);
        }
    }
}
