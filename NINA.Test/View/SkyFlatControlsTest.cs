using FluentAssertions;
using Moq;
using NINA.Astrometry;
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
using NINA.ViewModel.FlatWizard;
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

        [TestCase(false)]
        [TestCase(true)]
        public void DitherAndCloudControlsUpdateTheSharedOptions(bool showPointingChoice) {
            var options = new SkyFlatSessionOptions();
            var editor = new SkyFlatOptionsView { DataContext = options, ShowPointingChoice = showPointingChoice };
            var dither = (ComboBox)editor.FindName("DitherStrategy");
            var interval = (TextBox)editor.FindName("DitherInterval");
            var altitude = (TextBox)editor.FindName("DitherBelowSunAltitude");
            var threshold = (TextBox)editor.FindName("CloudThreshold");
            CoreEditorTestScope.Drain();

            dither.Items.Cast<ComboBoxItem>().Select(item => item.Tag).Should().Equal(
                SkyFlatDitherStrategy.Never, SkyFlatDitherStrategy.EverySavedFrame,
                SkyFlatDitherStrategy.EveryNSavedFrames, SkyFlatDitherStrategy.Automatic);
            dither.SelectedValue.Should().Be(SkyFlatDitherStrategy.Never);
            ((FrameworkElement)interval.Parent).Visibility.Should().Be(Visibility.Collapsed);
            ((FrameworkElement)altitude.Parent).Visibility.Should().Be(Visibility.Collapsed);

            dither.SelectedIndex = 1;
            options.DitherStrategy.Should().Be(SkyFlatDitherStrategy.EverySavedFrame);
            options.Dither.Should().BeTrue();
            dither.SelectedIndex = 2;
            ((FrameworkElement)interval.Parent).Visibility.Should().Be(Visibility.Visible);
            ((FrameworkElement)altitude.Parent).Visibility.Should().Be(Visibility.Collapsed);
            interval.Text = "4";
            options.DitherInterval.Should().Be(4);

            dither.SelectedIndex = 3;
            options.DitherStrategy.Should().Be(SkyFlatDitherStrategy.Automatic);
            ((FrameworkElement)interval.Parent).Visibility.Should().Be(Visibility.Collapsed);
            ((FrameworkElement)altitude.Parent).Visibility.Should().Be(Visibility.Visible);
            altitude.Text = "-2";
            options.DitherBelowSunAltitude.Should().Be(-2);

            options.Dither = false;
            dither.SelectedIndex.Should().Be(0);
            ((FrameworkElement)altitude.Parent).Visibility.Should().Be(Visibility.Collapsed);
            options.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            interval.Text.Should().Be("4");
            threshold.Text.Should().Be("15");
            threshold.Text = "0";
            options.CloudThresholdPercent.Should().Be(0);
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
            var monitor = (SkyFlatMonitorView)view.FindName("SkyMonitor");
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
                monitor.IsVisible.Should().Be(mode == FlatWizardMode.SKYFLAT);
                if (mode == FlatWizardMode.SKYFLAT) {
                    var strategy = (ComboBox)sky.FindName("DitherStrategy");
                    strategy.IsVisible.Should().BeTrue();
                    strategy.SelectedIndex = 3;
                    wizard.Sky.Settings.DitherStrategy.Should().Be(SkyFlatDitherStrategy.Automatic);
                }
            }

            sky.ShowPointingChoice.Should().BeFalse();
            sky.DataContext.Should().BeSameAs(wizard.Sky.Settings);
            wizard.CalculatedExposureTime = 1.25;
            wizard.CalculatedHistogramMean = 512;
            CoreEditorTestScope.Drain();
            var text = CoreEditorTestScope.Descendants<TextBox>(view).Select(box => box.Text);
            text.Should().Contain("1.25000 s").And.Contain("512 ADU");
        }

        private sealed class MonitorClock : TimeProvider {
            public DateTimeOffset Now { get; set; }

            public override DateTimeOffset GetUtcNow() => Now;
        }

        [Test]
        public void SkyMonitorShowsMeasuredFramesAndSupportsSelectionAndPreviewExpansion() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();
            var now = new DateTime(2026, 3, 6, 14, 36, 0, DateTimeKind.Utc);
            var clock = new MonitorClock { Now = now };
            var window = new TwilightFlatWindow(now.AddMinutes(-26), now.AddMinutes(44), true);
            var rows = new[] { "B", "G", "R", "SI", "O III", "Hα", "S II" }
                .Select(name => new SkyFlatFilter { FilterId = Guid.NewGuid(), Name = name, Count = 20 }).ToArray();
            var monitor = new SkyFlatMonitor(clock, rows);
            var view = new SkyFlatMonitorView {
                Width = 820,
                Height = 600,
                DataContext = new {
                    Sky = new { Monitor = monitor, ClearMonitorCommand = (object?)null, RefreshForecastCommand = (object?)null },
                    IsPaused = false,
                    ImagingVM = (object?)null
                }
            };
            scope.Host.Content = view;
            scope.Window.Show();
            CoreEditorTestScope.Drain();

            double Sun(DateTime t) => (t - window.StartUtc).TotalMinutes / 7;
            var estimates = rows.Select((row, i) => new SkyFlatForecast(row.FilterId, row.Name, "", "", null, 0, "", "",
                window, window.StartUtc.AddMinutes(i * 6), window.StartUtc.AddMinutes(12 + i * 8)) {
                OpeningAltitude = i * 6 / 7.0,
                ClosingAltitude = (12 + i * 8) / 7.0
            }).ToArray();
            monitor.Start(window, Sun, estimates);
            var row = rows[3];
            monitor.Select(row.FilterId);
            var sample = new SkyFlatObservation(Guid.NewGuid(), row.FilterId, row.Name, "camera", 35, -105, 0, true,
                0, 0, 1, 1, 0, now.AddMinutes(-4), 3.2, 75, 160, 0.2, 0.1, 10, 0.5, 32768, 16, SkyFlatOutcome.Accepted, "");
            for (int i = 0; i < 12; i++) {
                var exposure = sample with {
                    StartUtc = sample.StartUtc.AddSeconds(20 * i),
                    Mean = i == 6 ? 24000 : sample.Mean + 500 * Math.Cos(i)
                };
                clock.Now = exposure.StartUtc.AddSeconds(20);
                monitor.Record(exposure, i == 6 ? -25 : null, estimates[3]);
            }

            CoreEditorTestScope.Drain();
            var chart = (OxyPlot.Wpf.Plot)view.FindName("HistoryPlot");
            var filter = (ComboBox)view.FindName("HistoryFilter");
            var metric = (ComboBox)view.FindName("HistoryMetric");
            filter.SelectedIndex.Should().Be(3);
            metric.SelectedIndex.Should().Be(0);
            chart.ActualModel.GetLastPlotException().Should().BeNull();
            chart.ActualModel.Series.OfType<OxyPlot.Series.LineSeries>().Last().ItemsSource.Cast<SkyFlatPoint>().Should().ContainSingle();
            chart.ActualModel.Annotations.OfType<OxyPlot.Annotations.RectangleAnnotation>().Single().MinimumY.Should().BeApproximately(29491.2, 0.001);

            view.Width = 525;
            view.Height = 460;
            CoreEditorTestScope.Drain();
            chart.ActualModel.GetLastPlotException().Should().BeNull();

            metric.SelectedIndex = 1;
            CoreEditorTestScope.Drain();
            monitor.Plot.Points.Should().OnlyContain(p => p.Value == 0.2);
            metric.SelectedIndex = 2;
            CoreEditorTestScope.Drain();
            monitor.Plot.Skipped.Single().Value.Should().Be(120000);
            filter.SelectedIndex = 0;
            CoreEditorTestScope.Drain();
            monitor.Selected.Name.Should().Be("B");
            monitor.Plot.Points.Should().BeEmpty();
            chart.IsVisible.Should().BeFalse();
            filter.SelectedIndex = 3;
            CoreEditorTestScope.Drain();
            chart.IsVisible.Should().BeTrue();

            var expand = (System.Windows.Controls.Primitives.ToggleButton)view.FindName("ExpandPreview");
            var thumbnail = (System.Windows.Controls.Primitives.ToggleButton)view.FindName("Thumbnail");
            thumbnail.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
            CoreEditorTestScope.Drain();
            expand.IsChecked.Should().BeTrue();
            chart.IsVisible.Should().BeFalse();
            expand.IsChecked = false;
            CoreEditorTestScope.Drain();
            chart.IsVisible.Should().BeTrue();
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

        [Test]
        public void EquipmentFilterTypeChoicesReachTheProfileAndSurviveReloadingTheView() {
            using var scope = new CoreEditorTestScope(initializeEditor: false);
            LoadControlResources();

            using var profile = new NINA.Profile.Profile();
            var filters = profile.FilterWheelSettings.FilterWheelFilters;
            filters.Add(new FilterInfo("L", 0, 0) { FilterType = FilterType.Luminance });
            filters.Add(new FilterInfo("Ha", 0, 1) { FilterType = FilterType.Narrowband });
            filters.Add(new FilterInfo("Unclassified", 0, 2));
            var view = new NINA.View.Options.EquipmentView { DataContext = new { ActiveProfile = profile } };
            scope.Host.Content = view;
            scope.Window.Show();
            CoreEditorTestScope.Drain();

            ComboBox[] TypeChoices() => Descendants<ComboBox>(view)
                .Where(x => x.DataContext is FilterInfo && x.ToolTip?.ToString() == Loc.Instance["LblFilterTypeTip"]).ToArray();

            var choices = TypeChoices();
            choices.Should().HaveCount(3);
            choices.Select(x => x.SelectedItem).Should().Equal(FilterType.Luminance, FilterType.Narrowband, null);
            filters.Select(x => x.FilterType).Should().Equal(FilterType.Luminance, FilterType.Narrowband, null);

            choices[2].SelectedItem = FilterType.Broadband;
            CoreEditorTestScope.Drain();
            filters[2].FilterType.Should().Be(FilterType.Broadband);

            scope.Host.Content = null;
            CoreEditorTestScope.Drain();
            scope.Host.Content = view;
            CoreEditorTestScope.Drain();
            filters.Select(x => x.FilterType).Should().Equal(FilterType.Luminance, FilterType.Narrowband, FilterType.Broadband);
            TypeChoices().Select(x => x.SelectedItem).Should().Equal(FilterType.Luminance, FilterType.Narrowband, FilterType.Broadband);
        }

        private static System.Collections.Generic.IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++) {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
                if (child is T match) {
                    yield return match;
                }

                foreach (var descendant in Descendants<T>(child)) {
                    yield return descendant;
                }
            }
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
