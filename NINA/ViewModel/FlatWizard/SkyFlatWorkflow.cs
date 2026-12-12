using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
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
        [NotifyPropertyChangedFor(nameof(WindowEstimate))]
        public partial IList<SkyFlatForecast> Forecast { get; private set; } = [];

        [ObservableProperty]
        public partial SkyFlatForecast SelectedForecast { get; set; }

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
            Result = await sessions.Run(SessionOptions(), rows, new SkyFlatRun(), targetName, Note,
                data => data.Target.Name = targetName, progress, token, waitWhilePaused, preview);
            if (rows.Any(row => row.Saved < row.Count)) {
                Notification.ShowWarning(Result);
            }

            RefreshForecast();
        }

        [RelayCommand]
        private void RefreshForecast() {
            if (sessions == null || Settings == null) {
                Forecast = [];
                return;
            }

            try {
                Forecast = sessions.Forecast(SessionOptions(), getForecastRows()).ToList();
            } catch (Exception ex) {
                Logger.Error(ex);
                Notification.ShowError(ex.Message);
            }
        }

        [RelayCommand]
        private void ForgetTraining() {
            if (SelectedForecast != null) {
                Settings.Forget(SelectedForecast.FilterId);
                RefreshForecast();
            }
        }
    }
}
