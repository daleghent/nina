using FluentAssertions;
using Moq;
using NINA.Core.Enum;
using NINA.Core.Interfaces;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Profile.Interfaces;
using NINA.Profile;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.Test.Sequencer.Editing;
using NINA.View.Equipment;
using NINA.View;
using NINA.ViewModel.FlatWizard;
using NINA.WPF.Base.Interfaces.Mediator;
using NUnit.Framework;
using System.Linq;
using System.Threading;
using System.Windows.Controls;
using System.Windows;
using System;

namespace NINA.Test.View {
    [TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
    public class SkyFlatControlsTest {
        [Test]
        public void TwilightChoiceRoundTripsAndWizardHidesPointingChoice() {
            var options = new SkyFlatSessionOptions();
            var editor = new SkyFlatOptionsView { DataContext = options, ShowPointingChoice = false };
            var choice = (ComboBox)editor.FindName("Twilight");
            var pointing = (CheckBox)editor.FindName("AutomaticPointingSwitch");
            CoreEditorTestScope.Drain();

            ((ComboBoxItem)choice.SelectedItem).Content.Should().Be(Loc.Instance["LblDusk"]);
            choice.SelectedIndex = 1;
            options.Dawn.Should().BeTrue();
            options.Dawn = false;
            choice.SelectedIndex.Should().Be(0);
            ((FrameworkElement)pointing.Parent).Visibility.Should().Be(Visibility.Collapsed);
            editor.ShowPointingChoice = true;
            ((FrameworkElement)pointing.Parent).Visibility.Should().Be(Visibility.Visible);
        }

        [Test]
        public void CancellingAnOpenShutterPromptClosesTheDialog() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();
            scope.Window.Show();
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            bool sawDialog = false;
            _ = scope.Window.Dispatcher.InvokeAsync(() => {
                sawDialog = Application.Current.Windows.OfType<NINA.Core.MyMessageBox.MyMessageBoxView>().Any(window => window.IsVisible);
                cancel.Cancel();
            }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

            Action prompt = () => NINA.Core.MyMessageBox.MyMessageBox.Show(
                Loc.Instance["LblSkyFlatConfirmOpenShutter"], Loc.Instance["LblSkyFlatSession"],
                MessageBoxButton.YesNo, MessageBoxResult.No, cancel.Token);
            prompt.Should().Throw<OperationCanceledException>();
            sawDialog.Should().BeTrue();
            Application.Current.Windows.OfType<NINA.Core.MyMessageBox.MyMessageBoxView>().Should().BeEmpty();
        }

        [Test]
        public void UnparkAndShutterControlsFollowPointingMode() {
            var options = new SkyFlatSessionOptions();
            var editor = new SkyFlatOptionsView { DataContext = options };
            var unpark = (CheckBox)editor.FindName("UnparkSwitch");
            var shutter = (CheckBox)editor.FindName("ShutterSwitch");
            CoreEditorTestScope.Drain();

            unpark.IsEnabled.Should().BeFalse();
            shutter.IsEnabled.Should().BeFalse();
            options.AutomaticPointing = true;
            unpark.IsEnabled.Should().BeTrue();
            shutter.IsEnabled.Should().BeFalse();
            unpark.IsChecked = true;
            shutter.IsEnabled.Should().BeTrue();
            shutter.IsChecked = true;
            options.UnparkBeforeSlew.Should().BeTrue();
            options.OfferToOpenShutter.Should().BeTrue();

            options.AutomaticPointing = false;
            shutter.IsEnabled.Should().BeFalse();
            editor.ShowPointingChoice = false;
            unpark.IsEnabled.Should().BeTrue();
            shutter.IsEnabled.Should().BeTrue();
        }

        [Test]
        public void WizardModeSwitchesBetweenZenithControlsAndTwilightOptions() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();
            var view = new FlatWizardView();
            scope.Host.Content = view;
            var zenith = (Border)view.FindName("ZenithControls");
            var sky = (SkyFlatOptionsView)view.FindName("SkyOptions");
            var optionsPanel = (FrameworkElement)sky.Parent;
            using var profile = new NINA.Profile.Profile();
            var profiles = Mock.Of<IProfileService>(service => service.ActiveProfile == profile);
            using var wizard = new FlatWizardVM(profiles, Mock.Of<IImagingVM>(), Mock.Of<ICameraMediator>(),
                Mock.Of<IFilterWheelMediator>(), Mock.Of<ITelescopeMediator>(), Mock.Of<IFlatDeviceMediator>(),
                Mock.Of<IImageGeometryProvider>(), Mock.Of<IApplicationStatusMediator>(), Mock.Of<IMyMessageBoxVM>(),
                null!, Mock.Of<IImageSaveMediator>(), null!, null!);
            view.DataContext = wizard;
            wizard.FlatWizardMode = FlatWizardMode.SKYFLAT;
            CoreEditorTestScope.Drain();
            zenith.Visibility.Should().Be(Visibility.Collapsed);
            optionsPanel.Visibility.Should().Be(Visibility.Visible);
            sky.ShowPointingChoice.Should().BeFalse();

            wizard.FlatWizardMode = FlatWizardMode.DYNAMICEXPOSURE;
            CoreEditorTestScope.Drain();
            zenith.Visibility.Should().Be(Visibility.Visible);
            optionsPanel.Visibility.Should().Be(Visibility.Collapsed);
        }

        [Test]
        public void EquipmentShowsHistoryForTheActiveProfileWhileDisconnected() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();

            using var first = new NINA.Profile.Profile();
            using var second = new NINA.Profile.Profile();
            var view = new FilterWheelView();
            scope.Host.Content = view;
            var table = (DataGrid)view.FindName("TrainingGrid");
            var panel = (GroupBox)view.FindName("TrainingPanel");
            var history = ((IHasSkyFlatSettings)first.FlatWizardSettings).SkyFlats;
            view.Resources["ActiveProfile"] = first;
            CoreEditorTestScope.Drain();
            panel.Visibility.Should().Be(Visibility.Collapsed);

            var probe = new SkyFlatObservation(Guid.NewGuid(), Guid.Empty, "OSC", "sim", 35, -105, 0, false,
                0, 0, 1, 1, 0, DateTime.UtcNow, -4, 75, 160, 1, 1, 10, 0.5, 50000, 16, SkyFlatOutcome.TooBright, "thin cloud");
            history.Record(probe);
            CoreEditorTestScope.Drain();
            table.Items.Count.Should().Be(1);
            panel.Visibility.Should().Be(Visibility.Visible);

            history.Record(probe with { StartUtc = probe.StartUtc.AddMinutes(1), SolarAltitude = -4.5 });
            history.Record(probe with { StartUtc = probe.StartUtc.AddMinutes(2), SolarAltitude = -5, Outcome = SkyFlatOutcome.Accepted });
            CoreEditorTestScope.Drain();
            table.Items.Count.Should().Be(1);
            var row = (SkyFlatHistoryRow)table.Items[0];
            row.Opening.Should().Be($"{-5:F1} … {-4.5:F1}");
            row.Closing.Should().Be(Loc.Instance["LblFlatDeviceUnknown"]);

            view.Resources["ActiveProfile"] = second;
            CoreEditorTestScope.Drain();
            panel.Visibility.Should().Be(Visibility.Collapsed);
            view.Resources["ActiveProfile"] = first;
            CoreEditorTestScope.Drain();
            panel.Visibility.Should().Be(Visibility.Visible);
            history.Forget(Guid.Empty);
            CoreEditorTestScope.Drain();
            panel.Visibility.Should().Be(Visibility.Collapsed);
        }

        private static void LoadControlResources() {
            foreach (string resource in new[] {
                "StaticResources/SVGDictionary", "StaticResources/Brushes", "StaticResources/Converters",
                "Styles/Path", "Styles/TextBlock", "Styles/TextBox", "Styles/Button", "Styles/ToggleButton",
                "Styles/ComboBox", "Styles/TabControl", "Styles/DataGrid"
            }) {
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary {
                    Source = new Uri($"/NINA.WPF.Base;component/Resources/{resource}.xaml", UriKind.Relative)
                });
            }
        }
    }
}
