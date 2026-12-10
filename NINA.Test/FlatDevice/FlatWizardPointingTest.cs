using FluentAssertions;
using Moq;
using NINA.Core.Interfaces;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Profile.Interfaces;
using NINA.ViewModel.FlatWizard;
using NINA.WPF.Base.Interfaces.Mediator;

namespace NINA.Test.FlatDevice {
    [TestFixture, NonParallelizable, Apartment(ApartmentState.STA)]
    public class FlatWizardPointingTest {
        [Test]
        public void CommandsAreDisabledBeforeFirstMountAndWheelUpdates() {
            using var profile = new NINA.Profile.Profile();
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            using var wizard = new FlatWizardVM(profiles, Mock.Of<IImagingVM>(), Mock.Of<ICameraMediator>(),
                Mock.Of<IFilterWheelMediator>(), Mock.Of<ITelescopeMediator>(), Mock.Of<IFlatDeviceMediator>(),
                Mock.Of<IImageGeometryProvider>(), Mock.Of<IApplicationStatusMediator>(), Mock.Of<IMyMessageBoxVM>(),
                null!, null!, Mock.Of<IImageSaveMediator>(), null!);
            wizard.UpdateDeviceInfo(new CameraInfo { Connected = true });

            wizard.SlewToZenithCommand.CanExecute(null).Should().BeFalse();
            wizard.SlewToZenithTooltipEnabled.Should().BeTrue();
            wizard.StartMultiFlatSequenceCommand.CanExecute(null).Should().BeFalse();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task RejectedZenithSlewReturnsFailureAndPreservesTracking(bool nativeAltAz) {
            using var profile = new NINA.Profile.Profile();
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            var mount = new Mock<ITelescopeMediator>();
            mount.Setup(t => t.GetInfo()).Returns(new TelescopeInfo { Connected = true, CanSlewAltAz = nativeAltAz });
            using var wizard = new FlatWizardVM(profiles, Mock.Of<IImagingVM>(), Mock.Of<ICameraMediator>(),
                Mock.Of<IFilterWheelMediator>(), mount.Object, Mock.Of<IFlatDeviceMediator>(), Mock.Of<IImageGeometryProvider>(),
                Mock.Of<IApplicationStatusMediator>(), Mock.Of<IMyMessageBoxVM>(), null!, null!, Mock.Of<IImageSaveMediator>(), null!);

#pragma warning disable CS0618 // The existing Wizard exposes this command through its legacy async command contract.
            var command = (AsyncCommand<bool>)wizard.SlewToZenithCommand;
#pragma warning restore CS0618
            await command.ExecuteAsync(null);
            command.Execution.Task.IsFaulted.Should().BeFalse();
            command.Execution.Result.Should().BeFalse();
            mount.Verify(t => t.SetTrackingEnabled(It.IsAny<bool>()), Times.Never);
        }
    }
}
