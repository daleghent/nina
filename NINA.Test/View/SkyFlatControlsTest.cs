using FluentAssertions;
using Moq;
using NINA.Core.Enum;
using NINA.Core.Locale;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using NINA.Profile;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.Test.Sequencer.Editing;
using NINA.View.Equipment;
using NINA.View;
using NINA.Test.FlatDevice;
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
        public void ParkOptionIsIndependentOfPointingAndUnparkingInBothEditors() {
            var options = new SkyFlatSessionOptions();
            var editor = new SkyFlatOptionsView { DataContext = options };
            var park = (CheckBox)editor.FindName("ParkSwitch");
            CoreEditorTestScope.Drain();

            park.IsEnabled.Should().BeTrue();
            park.IsChecked.Should().BeFalse();
            park.IsChecked = true;
            options.ParkAfterSession.Should().BeTrue();

            editor.ShowPointingChoice = false;
            park.IsEnabled.Should().BeTrue();
            options.ParkAfterSession = false;
            park.IsChecked.Should().BeFalse();
        }

        [Test]
        public void WizardModeSwitchesEditorsAndDisplaysTheCurrentPanelMeasurements() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();
            Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary {
                Source = new Uri("/NINA;component/Resources/StaticResources/DataTemplates.xaml", UriKind.Relative)
            });
            using var profile = new NINA.Profile.Profile();
            var profiles = Mock.Of<IProfileService>(service => service.ActiveProfile == profile);
            using var wizard = FlatWizardTestFactory.Create(profiles);
            var view = new FlatWizardView { DataContext = wizard };
            scope.Host.Content = view;
            scope.Window.Show();

            var zenith = (Border)view.FindName("ZenithControls");
            var sky = (SkyFlatOptionsView)view.FindName("SkyOptions");
            var optionsPanel = (FrameworkElement)sky.Parent;
            foreach (var mode in new[] { FlatWizardMode.SKYFLAT, FlatWizardMode.DYNAMICBRIGHTNESS, FlatWizardMode.DYNAMICEXPOSURE }) {
                wizard.FlatWizardMode = mode;
                CoreEditorTestScope.Drain();
                var editor = CoreEditorTestScope.Descendants<FlatWizardFilterSettingsWrapperView>(view).Single();
                var labels = CoreEditorTestScope.Descendants<TextBlock>(editor).Select(label => label.Text).ToList();
                labels.Count(label => label == Loc.Instance["LblBinning"]).Should().Be(1);
                labels.Contains(Loc.Instance["LblFlatPanelMinBrightness"]).Should().Be(mode == FlatWizardMode.DYNAMICBRIGHTNESS);
                labels.Contains(Loc.Instance["LblFlatMinExposureTime"]).Should().Be(mode != FlatWizardMode.DYNAMICBRIGHTNESS);
                zenith.Visibility.Should().Be(mode == FlatWizardMode.SKYFLAT ? Visibility.Collapsed : Visibility.Visible);
                optionsPanel.Visibility.Should().Be(mode == FlatWizardMode.SKYFLAT ? Visibility.Visible : Visibility.Collapsed);
            }

            sky.ShowPointingChoice.Should().BeFalse();
            sky.DataContext.Should().BeSameAs(wizard.Sky.Settings);
            wizard.CalculatedExposureTime = 1.25;
            wizard.CalculatedHistogramMean = 512;
            CoreEditorTestScope.Drain();
            var text = CoreEditorTestScope.Descendants<TextBox>(view).Select(box => box.Text);
            text.Should().Contain("1.25000 s").And.Contain("512 ADU");
        }

        [Test]
        public void MultiModeStartFollowsTheCheckedFilters() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();
            using var profile = new NINA.Profile.Profile();
            var filters = profile.FilterWheelSettings.FilterWheelFilters;
            filters.Add(new FilterInfo("Red", 0, 0) { FilterType = FilterType.Broadband });
            filters.Add(new FilterInfo("Ha", 0, 1) { FilterType = FilterType.Narrowband });
            filters.Add(new FilterInfo("Dark", 0, 2) { FilterType = FilterType.Opaque });
            var profiles = Mock.Of<IProfileService>(p => p.ActiveProfile == profile);
            var camera = Mock.Of<ICameraMediator>(c => c.IsFreeToCapture(It.IsAny<ICameraConsumer>()) == true);
            using var wizard = FlatWizardTestFactory.Create(profiles, camera: camera);
            wizard.FlatWizardMode = FlatWizardMode.SKYFLAT;
            wizard.UpdateDeviceInfo(new CameraInfo { Connected = true });
            wizard.UpdateDeviceInfo(new TelescopeInfo { Connected = true });
            wizard.UpdateDeviceInfo(new FilterWheelInfo { Connected = true });

            var view = new FlatWizardView { DataContext = wizard };
            scope.Host.Content = view;
            scope.Window.Show();
            ((TabControl)view.FindName("SettingsHost")).SelectedIndex = 1;
            CoreEditorTestScope.Drain();

            var list = CoreEditorTestScope.Descendants<ListView>(view).Single();
            var switches = CoreEditorTestScope.Descendants<CheckBox>(list).ToList();
            switches.Should().HaveCount(2);
            var start = CoreEditorTestScope.Descendants<Button>(view)
                .Single(b => b.Command == wizard.StartMultiFlatSequenceCommand);
            var prompt = CoreEditorTestScope.Descendants<TextBlock>(view)
                .Single(t => t.Text == Loc.Instance["LblFlatWizardSelectFilter"]);
            prompt.Visibility.Should().Be(Visibility.Visible);
            start.IsEnabled.Should().BeFalse();
            wizard.StartFlatSequenceCommand.CanExecute(null).Should().BeTrue();

            switches[1].IsChecked = true;
            CoreEditorTestScope.Drain();
            wizard.Filters[1].IsChecked.Should().BeTrue();
            prompt.Visibility.Should().Be(Visibility.Collapsed);
            start.IsEnabled.Should().BeTrue();

            switches[1].IsChecked = false;
            CoreEditorTestScope.Drain();
            prompt.Visibility.Should().Be(Visibility.Visible);
            start.IsEnabled.Should().BeFalse();

            switches[0].IsChecked = true;
            CoreEditorTestScope.Drain();
            start.IsEnabled.Should().BeTrue();
            filters[0].FilterType = FilterType.Opaque;
            CoreEditorTestScope.Drain();
            prompt.Visibility.Should().Be(Visibility.Visible);
            start.IsEnabled.Should().BeFalse();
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
                "Styles/ComboBox", "Styles/TabControl", "Styles/DataGrid", "Styles/CheckBox", "Styles/Expander"
            }) {
                Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary {
                    Source = new Uri($"/NINA.WPF.Base;component/Resources/{resource}.xaml", UriKind.Relative)
                });
            }
        }
    }
}
