using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.MyMessageBox;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem.FlatDevice;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace NINA.ViewModel.FlatWizard {
    internal sealed partial class SkyFlatWorkflow(
        SkyFlatSessionController sessions,
        IImagingMediator preview,
        Func<IReadOnlyList<SkyFlatFilter>> getForecastRows,
        Action startConditionsChanged) : ObservableObject {
        [ObservableProperty]
        public partial SkyFlatSettings Settings { get; private set; }

        [ObservableProperty]
        public partial string Note { get; set; }

        [ObservableProperty]
        public partial string Result { get; private set; }

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ClearMonitorCommand))]
        public partial SkyFlatMonitor Monitor { get; private set; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(WindowEstimate))]
        public partial IList<SkyFlatForecast> Forecast { get; private set; } = [];

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ForgetTrainingCommand))]
        public partial SkyFlatForecast SelectedForecast { get; set; }

        /// <summary>Runs when the user clears the finished session, so the wizard can clear its own displays.</summary>
        internal Action Cleared { get; init; }

        /// <summary>Asks before training is deleted. Deleting cannot be undone.</summary>
        internal Func<string, bool> Confirm { get; init; } = question =>
            MyMessageBox.Show(question, Loc.Instance["LblSkyFlatTraining"], MessageBoxButton.YesNo, MessageBoxResult.No) == MessageBoxResult.Yes;

        public string WindowEstimate {
            get {
                if (Forecast.Count == 0) {
                    return string.Empty;
                }

                var window = Forecast[0].Window;
                if (window == null) {
                    return Loc.Instance["LblSkyFlatNoWindow"];
                }

                string opening = Forecast.All(x => x.OpeningUtc.HasValue)
                    ? Forecast.Min(x => x.OpeningUtc.Value).ToLocalTime().ToShortTimeString() : Loc.Instance["LblFlatDeviceUnknown"];
                string closing = Forecast.All(x => x.ClosingUtc.HasValue)
                    ? Forecast.Max(x => x.ClosingUtc.Value).ToLocalTime().ToShortTimeString() : Loc.Instance["LblFlatDeviceUnknown"];
                return SkyFlatSessionController.Label(
                    "LblSkyFlatOverallWindow", window.StartUtc.ToLocalTime(), window.EndUtc.ToLocalTime(), opening, closing);
            }
        }

        public void SetProfile(IFlatWizardSettings settings) {
            Monitor = null;
            Forecast = [];
            SelectedForecast = null;
            Note = null;
            Result = null;
            Settings = (settings as IHasSkyFlatSettings)?.SkyFlats;
        }

        partial void OnSettingsChanged(SkyFlatSettings oldValue, SkyFlatSettings newValue) {
            if (oldValue != null) {
                PropertyChangedEventManager.RemoveHandler(oldValue, UnparkOptionChanged, nameof(SkyFlatSettings.UnparkBeforeSlew));
            }

            if (newValue != null) {
                PropertyChangedEventManager.AddHandler(newValue, UnparkOptionChanged, nameof(SkyFlatSettings.UnparkBeforeSlew));
            }
        }

        private void UnparkOptionChanged(object sender, PropertyChangedEventArgs e) {
            startConditionsChanged();
        }

        public bool CanStart(TelescopeInfo mount) =>
            mount is { Connected: true, Slewing: false } && (!mount.AtPark || Settings?.UnparkBeforeSlew == true);

        public static List<SkyFlatFilter> CreateRows(
            IEnumerable<FlatWizardFilterSettingsWrapper> selectedRows,
            FilterInfo currentWheelFilter,
            IFilterWheelSettings wheelSettings,
            int flatCount) {
            var currentFilter = wheelSettings.FilterWheelFilters.FirstOrDefault(f => f.Position == currentWheelFilter?.Position);
            return selectedRows.Select(row => SkyFlatFilter.Create(row.Filter ?? currentFilter, row.Settings, flatCount)).ToList();
        }

        private SkyFlatSessionOptions SessionOptions() {
            var options = Settings.Copy();
            options.AutomaticPointing = true;
            return options;
        }

        public async Task Run(
            IReadOnlyList<SkyFlatFilter> rows,
            string targetName,
            IProgress<ApplicationStatus> progress,
            Func<CancellationToken, Task> waitWhilePaused,
            CancellationToken token) {
            Result = null;
            var monitor = new SkyFlatMonitor(sessions.Clock, rows);
            Monitor = monitor;
            try {
                var result = await sessions.Run(SessionOptions(), rows, new SkyFlatRun(), targetName, Note,
                    data => data.Target.Name = targetName, progress, token, waitWhilePaused, preview, monitor: monitor);
                if (Monitor != monitor) {
                    return;
                }

                Result = result;
                if (rows.Any(row => row.Saved < row.Count)) {
                    Notification.ShowWarning(result);
                }

                RefreshForecast();
            } catch (OperationCanceledException) {
                if (Monitor == monitor) {
                    Result = Loc.Instance["LblSkyFlatCancelled"];
                }

                throw;
            } catch (Exception ex) {
                if (Monitor == monitor) {
                    Result = ex.Message;
                }

                throw;
            } finally {
                monitor.Stop(Result);
                ClearMonitorCommand.NotifyCanExecuteChanged();
            }
        }

        private bool CanClearMonitor() => Monitor is { Running: false };

        [RelayCommand(CanExecute = nameof(CanClearMonitor))]
        private void ClearMonitor() {
            if (CanClearMonitor()) {
                Monitor = null;
                Result = null;
                Cleared?.Invoke();
            }
        }

        [RelayCommand]
        private void RefreshForecast() {
            if (sessions == null || Settings == null) {
                Forecast = [];
                return;
            }

            try {
                var rows = getForecastRows();
                Forecast = sessions.Forecast(SessionOptions(), rows).ToList();
                if (Monitor == null || Monitor.IsForecast) {
                    Monitor = null;
                    if (Forecast.FirstOrDefault()?.Window != null) {
                        var site = SkyFlatSessionController.Site(sessions.Profile);
                        var eligible = rows.Where(r => Forecast.Any(f => f.FilterId == r.FilterId)).ToList();
                        var monitor = new SkyFlatMonitor(sessions.Clock, eligible) { IsForecast = true };
                        monitor.Start(Forecast[0].Window, t => sessions.Altitude(t, site), Forecast.ToArray());
                        Monitor = monitor;
                    }
                }
            } catch (Exception ex) {
                Logger.Error(ex);
                Notification.ShowError(ex.Message);
            }
        }

        [RelayCommand(CanExecute = nameof(CanForgetTraining))]
        private void ForgetTraining() {
            if (SelectedForecast == null || Settings == null
                || !Confirm(SkyFlatSessionController.Label("LblSkyFlatForgetConfirm", SelectedForecast.Filter))) {
                return;
            }

            Settings.Forget(SelectedForecast.FilterId);
            RefreshForecast();
        }

        private bool CanForgetTraining() => SelectedForecast != null;

        [RelayCommand]
        private void ForgetAllTraining() {
            if (Settings == null || !Confirm(SkyFlatSessionController.Label("LblSkyFlatForgetAllConfirm", Settings.Observations.Length))) {
                return;
            }

            Settings.ForgetAll();
            RefreshForecast();
        }
    }
}
