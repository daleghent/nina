using Moq;
using NINA.Astrometry.Interfaces;
using NINA.Core.Interfaces;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Logic;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.ViewModel.FlatWizard;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;

namespace NINA.Test.FlatDevice {
    internal static class FlatWizardTestFactory {
        public static FlatWizardVM Create(
            IProfileService profiles,
            ICameraMediator? camera = null,
            IFilterWheelMediator? wheel = null,
            ITelescopeMediator? mount = null,
            IFlatDeviceMediator? device = null,
            IImagingMediator? preview = null,
            ISymbolBroker? symbols = null,
            IMyMessageBoxVM? prompts = null,
            SkyFlatSessionController? skySessions = null) {
            camera ??= Mock.Of<ICameraMediator>();
            wheel ??= Mock.Of<IFilterWheelMediator>();
            mount ??= Mock.Of<ITelescopeMediator>();
            device ??= Mock.Of<IFlatDeviceMediator>();
            preview ??= Mock.Of<IImagingMediator>();
            var status = Mock.Of<IApplicationStatusMediator>();
            var panel = new PanelFlatWorkflow(
                profiles, camera, preview, Mock.Of<IImageSaveMediator>(), Mock.Of<IImageHistoryVM>(), wheel, device, mount,
                Mock.Of<INighttimeCalculator>(), symbols ?? Mock.Of<ISymbolBroker>(), prompts ?? Mock.Of<IMyMessageBoxVM>(), status);

            return new FlatWizardVM(profiles, Mock.Of<IImagingVM>(), camera, wheel, mount, device,
                Mock.Of<IImageGeometryProvider>(), status, panel, skySessions, preview);
        }
    }
}
