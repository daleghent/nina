using FluentAssertions;
using Moq;
using NINA.Core.Enum;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;

namespace NINA.Test.FlatDevice {
    [TestFixture, NonParallelizable, Apartment(ApartmentState.STA)]
    public class FlatWizardPointingTest {
        [Test]
        public void CommandsAreDisabledBeforeFirstMountAndWheelUpdates() {
            using var profile = new NINA.Profile.Profile();
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            using var wizard = FlatWizardTestFactory.Create(profiles);
            wizard.UpdateDeviceInfo(new CameraInfo { Connected = true });

            wizard.SlewToZenithCommand.CanExecute(null).Should().BeFalse();
            wizard.SlewToZenithTooltipEnabled.Should().BeTrue();
            wizard.StartMultiFlatSequenceCommand.CanExecute(null).Should().BeFalse();
        }

        [Test]
        public void ParkedMountCanStartSkyFlatsWhenUnparkingIsEnabled() {
            using var profile = new NINA.Profile.Profile();
            profile.FilterWheelSettings.FilterWheelFilters.Add(new FilterInfo("Red", 0, 0));
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            var camera = Mock.Of<ICameraMediator>(c => c.IsFreeToCapture(It.IsAny<ICameraConsumer>()) == true);
            using var wizard = FlatWizardTestFactory.Create(profiles, camera: camera);
            wizard.FlatWizardMode = FlatWizardMode.SKYFLAT;
            wizard.Filters.Single().IsChecked = true;
            wizard.UpdateDeviceInfo(new CameraInfo { Connected = true });
            wizard.UpdateDeviceInfo(new TelescopeInfo { Connected = true, AtPark = true });
            wizard.UpdateDeviceInfo(new FilterWheelInfo { Connected = true });

            wizard.StartFlatSequenceCommand.CanExecute(null).Should().BeFalse();
            wizard.Sky.Settings.UnparkBeforeSlew = true;
            wizard.StartFlatSequenceCommand.CanExecute(null).Should().BeTrue();
            wizard.StartMultiFlatSequenceCommand.CanExecute(null).Should().BeTrue();
            wizard.Sky.Settings.UnparkBeforeSlew = false;
            wizard.StartMultiFlatSequenceCommand.CanExecute(null).Should().BeFalse();
        }

        [Test]
        public void SwitchingProfilesRebindsSkySettingsAndClearsSessionState() {
            using var first = new NINA.Profile.Profile();
            using var second = new NINA.Profile.Profile();
            second.FlatWizardSettings.FlatWizardMode = FlatWizardMode.SKYFLAT;
            var profiles = new Mock<IProfileService>();
            profiles.SetupGet(p => p.ActiveProfile).Returns(first);
            using var wizard = FlatWizardTestFactory.Create(profiles.Object);
            wizard.Sky.Note = "First profile";
            var previous = wizard.Sky.Settings;

            profiles.SetupGet(p => p.ActiveProfile).Returns(second);
            profiles.Raise(p => p.ProfileChanged += null, EventArgs.Empty);

            wizard.FlatWizardMode.Should().Be(FlatWizardMode.SKYFLAT);
            wizard.Sky.Note.Should().BeNull();
            wizard.Sky.Settings.Should().BeSameAs(((NINA.Profile.IHasSkyFlatSettings)second.FlatWizardSettings).SkyFlats);
            var changed = new List<string?>();
            wizard.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            previous.UnparkBeforeSlew = true;
            changed.Should().BeEmpty();
            wizard.Sky.Settings.UnparkBeforeSlew = true;
            changed.Should().Contain(nameof(wizard.StartFlatExposureTooltip));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task RejectedZenithSlewReturnsFailureAndPreservesTracking(bool nativeAltAz) {
            using var profile = new NINA.Profile.Profile();
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            var mount = new Mock<ITelescopeMediator>();
            mount.Setup(t => t.GetInfo()).Returns(new TelescopeInfo { Connected = true, CanSlewAltAz = nativeAltAz });
            using var wizard = FlatWizardTestFactory.Create(profiles, mount: mount.Object);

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
