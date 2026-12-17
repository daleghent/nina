#region "copyright"

/*
    Copyright © 2016 - 2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors

    This file is part of N.I.N.A. - Nighttime Imaging 'N' Astronomy.

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NINA.Core.Enum;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Core.Utility.WindowService;
using NINA.Equipment.Equipment;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyFlatDevice;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Equipment.Model;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.ViewModel.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.ViewModel;
using Nito.AsyncEx;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Expression = NINA.Sequencer.Logic.Expression;

namespace NINA.ViewModel.FlatWizard {

    internal partial class FlatWizardVM : DockableVM, IFlatWizardVM {
        private readonly PanelFlatWorkflow panel;
        private readonly IApplicationStatusMediator applicationStatusMediator;
        private readonly IFlatDeviceMediator flatDeviceMediator;
        private readonly IImagingVM imagingVM;
        private readonly IFilterWheelMediator filterWheelMediator;
        private readonly ICameraMediator cameraMediator;
        private readonly ITelescopeMediator telescopeMediator;
        private readonly IProgress<ApplicationStatus> progress;
        private readonly PauseTokenSource pauseTokenSource = new();
        private IFilterWheelSettings watchedWheelSettings;
        private ObserveAllCollection<FilterInfo> watchedFilterList;

        public FlatWizardVM(
            IProfileService profileService,
            IImagingVM imagingVM,
            ICameraMediator cameraMediator,
            IFilterWheelMediator filterWheelMediator,
            ITelescopeMediator telescopeMediator,
            IFlatDeviceMediator flatDeviceMediator,
            IImageGeometryProvider imageGeometryProvider,
            IApplicationStatusMediator applicationStatusMediator,
            PanelFlatWorkflow panel,
            SkyFlatSessionController skyFlatSessions,
            IImagingMediator preview) : base(profileService) {
            this.panel = panel;
            Title = Loc.Instance["LblFlatWizard"];
            ImageGeometry = imageGeometryProvider.GetImageGeometry("FlatWizardSVG");

            progress = new Progress<ApplicationStatus>(p => Status = p);
            Sky = new SkyFlatWorkflow(skyFlatSessions, preview,
                () => GetSkyRows(MultiFilterTab == 0 ? [SingleFlatWizardFilterSettings] : Filters), StartConditionsChanged) {
                Cleared = ClearHistogram
            };

            FlatCount = profileService.ActiveProfile.FlatWizardSettings.FlatCount;
            DarkFlatCount = profileService.ActiveProfile.FlatWizardSettings.DarkFlatCount;
            AltitudeSite = profileService.ActiveProfile.FlatWizardSettings.AltitudeSite;
            FlatWizardMode = profileService.ActiveProfile.FlatWizardSettings.FlatWizardMode;

            Sky.SetProfile(profileService.ActiveProfile.FlatWizardSettings);
            profileService.ProfileChanged += ProfileChanged;
            UpdateSingleFlatWizardFilterSettings();
            WatchFilterWheelSettings();

            // then register consumers and get the cameraInfo so it's populated to all filters including the singleflatwizardfiltersettings
            this.cameraMediator = cameraMediator;
            this.cameraMediator.RegisterConsumer(this);
            this.filterWheelMediator = filterWheelMediator;
            this.filterWheelMediator.RegisterConsumer(this);
            this.telescopeMediator = telescopeMediator;
            this.telescopeMediator.RegisterConsumer(this);
            this.flatDeviceMediator = flatDeviceMediator;
            this.flatDeviceMediator.RegisterConsumer(this);

            this.applicationStatusMediator = applicationStatusMediator;
            this.imagingVM = imagingVM;

            TargetName = "FlatWizard";
        }

        private void ProfileChanged(object sender, EventArgs e) {
            Sky.SetProfile(profileService.ActiveProfile.FlatWizardSettings);
            RaisePropertyChanged(nameof(FlatWizardMode));
            RaisePropertyChanged(nameof(StartFlatExposureTooltip));
            RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
            UpdateSingleFlatWizardFilterSettings();
            WatchFilterWheelSettings();
        }

        private void WatchFilterWheelSettings() {
            watchedWheelSettings?.PropertyChanged -= WheelSettingsChanged;

            watchedWheelSettings = profileService.ActiveProfile.FilterWheelSettings;
            watchedWheelSettings.PropertyChanged += WheelSettingsChanged;
            WatchFilterList();
        }

        private void WheelSettingsChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(IFilterWheelSettings.FilterWheelFilters) && watchedFilterList != watchedWheelSettings.FilterWheelFilters) {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess()) {
                    dispatcher.Invoke(WatchFilterList);
                } else {
                    WatchFilterList();
                }
            }
        }

        private void WatchFilterList() {
            watchedFilterList?.CollectionChanged -= FiltersCollectionChanged;

            watchedFilterList = watchedWheelSettings.FilterWheelFilters;
            watchedFilterList.CollectionChanged += FiltersCollectionChanged;
            UpdateFilterWheelsSettings();
        }

        public void Dispose() {
            profileService.ProfileChanged -= ProfileChanged;
            Sky.SetProfile(null);
            ActiveFlatInstruction = null;
            watchedWheelSettings.PropertyChanged -= WheelSettingsChanged;
            watchedFilterList.CollectionChanged -= FiltersCollectionChanged;

            foreach (var row in Filters) {
                PropertyChangedEventManager.RemoveHandler(row, FilterSelectionChanged, nameof(row.IsChecked));
            }

            imagingVM.Dispose();
            cameraMediator.RemoveConsumer(this);
            filterWheelMediator.RemoveConsumer(this);
            telescopeMediator.RemoveConsumer(this);
            flatDeviceMediator.RemoveConsumer(this);
        }

        public AltitudeSite AltitudeSite {
            get => profileService.ActiveProfile.FlatWizardSettings.AltitudeSite;
            set {
                if (profileService.ActiveProfile.FlatWizardSettings.AltitudeSite != value) {
                    profileService.ActiveProfile.FlatWizardSettings.AltitudeSite = value;
                    RaisePropertyChanged();
                }
            }
        }

        private void UpdateSingleFlatWizardFilterSettings() {
            SingleFlatWizardFilterSettings?.Settings.PropertyChanged -= UpdateProfileValues;

            var bitDepth = GetBitDepth();

            SingleFlatWizardFilterSettings = new FlatWizardFilterSettingsWrapper(null, new FlatWizardFilterSettings {
                HistogramMeanTarget = profileService.ActiveProfile.FlatWizardSettings.HistogramMeanTarget,
                HistogramTolerance = profileService.ActiveProfile.FlatWizardSettings.HistogramTolerance,
                MaxFlatExposureTime = profileService.ActiveProfile.CameraSettings.MaxFlatExposureTime,
                MinFlatExposureTime = profileService.ActiveProfile.CameraSettings.MinFlatExposureTime
            }, bitDepth, CameraInfo, flatDeviceInfo);
            SingleFlatWizardFilterSettings.Settings.PropertyChanged += UpdateProfileValues;
        }

        private int GetBitDepth() {
            var bitDepth = CameraInfo?.BitDepth ?? (int)profileService.ActiveProfile.CameraSettings.BitDepth;

            return bitDepth;
        }

        public IImagingVM ImagingVM => imagingVM;

        private double calculatedExposureTime;

        public double CalculatedExposureTime {
            get => calculatedExposureTime;
            set {
                calculatedExposureTime = value;
                RaisePropertyChanged();
            }
        }

        private double calculatedHistogramMean;

        public double CalculatedHistogramMean {
            get => calculatedHistogramMean;
            set {
                calculatedHistogramMean = value;
                RaisePropertyChanged();
            }
        }

        private bool cameraConnected;

        public bool CameraConnected {
            get => cameraConnected;
            set {
                cameraConnected = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(StartFlatExposureTooltip));
                RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
            }
        }

        private bool MountReadyForFlats => FlatWizardMode != FlatWizardMode.SKYFLAT
            || Sky.CanStart(telescopeInfo);

        public string StartFlatExposureTooltip {
            get {
                if (!CameraConnected) return Loc.Instance["LblCameraNotConnected"];
                if (!cameraMediator.IsFreeToCapture(this)) return Loc.Instance["LblCameraBusy"];
                return Loc.Instance[MountReadyForFlats ? "LblStartSequence" : "LblSkyFlatMountRequired"];
            }
        }

        public string StartFlatExposureMultiTooltip {
            get {
                if (!CameraConnected) {
                    return Loc.Instance["LblCameraNotConnected"];
                }

                if (!cameraMediator.IsFreeToCapture(this)) {
                    return Loc.Instance["LblCameraBusy"];
                }

                if (!filterWheelInfo.Connected) {
                    return Loc.Instance["LblFilterWheelNotConnected"];
                }

                if (!HasSelectedFilters) {
                    return Loc.Instance["LblFlatWizardSelectFilter"];
                }

                return Loc.Instance[MountReadyForFlats ? "LblStartSequence" : "LblSkyFlatMountRequired"];
            }
        }

        public string SlewToZenithTooltip => !telescopeInfo.Connected ? Loc.Instance["LblTelescopeNotConnected"] : "";

        public bool SlewToZenithTooltipEnabled => !telescopeInfo.Connected;

        private string targetName;

        public string TargetName {
            get => targetName;
            set {
                targetName = value;
                RaisePropertyChanged();
            }
        }

        public ObservableCollection<FilterInfo> FilterInfos => new(Filters.Select(f => f.Filter).ToList());

        private ObservableCollection<FlatWizardFilterSettingsWrapper> filters;

        public ObservableCollection<FlatWizardFilterSettingsWrapper> Filters {
            get => filters ??= [];
            set {
                filters = value;
                RaisePropertyChanged();
            }
        }

        private int flatCount;

        public int FlatCount {
            get => flatCount;
            set {
                flatCount = value;
                if (flatCount != profileService.ActiveProfile.FlatWizardSettings.FlatCount) {
                    profileService.ActiveProfile.FlatWizardSettings.FlatCount = flatCount;
                }

                RaisePropertyChanged();
            }
        }

        private int darkFlatCount;

        public int DarkFlatCount {
            get => darkFlatCount;
            set {
                darkFlatCount = value;
                if (darkFlatCount != profileService.ActiveProfile.FlatWizardSettings.DarkFlatCount) {
                    profileService.ActiveProfile.FlatWizardSettings.DarkFlatCount = darkFlatCount;
                }
                RaisePropertyChanged();
            }
        }

        [ObservableProperty]
        public partial bool IsPaused { get; set; }

        partial void OnIsPausedChanged(bool value) {
            pauseTokenSource.IsPaused = value;
            Sky.Monitor?.ResetCadence();
        }

        private int mode;

        public int Mode {
            get => mode;
            set {
                mode = value;
                RaisePropertyChanged();
            }
        }

        public FilterInfo SelectedFilter {
            get => singleFlatWizardFilterSettings.Filter;
            set {
                singleFlatWizardFilterSettings.Filter = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(SingleFlatWizardFilterSettings));
            }
        }

        private CameraInfo cameraInfo;

        public CameraInfo CameraInfo {
            get => cameraInfo ?? DeviceInfo.CreateDefaultInstance<CameraInfo>();
            set {
                cameraInfo = value;
                RaisePropertyChanged();
            }
        }

        private FlatWizardFilterSettingsWrapper singleFlatWizardFilterSettings;

        public FlatWizardFilterSettingsWrapper SingleFlatWizardFilterSettings {
            get => singleFlatWizardFilterSettings;
            set {
                singleFlatWizardFilterSettings = value;
                value.IsChecked = true;
                RaisePropertyChanged();
            }
        }

        private ApplicationStatus status;
        private ApplicationStatus prevStatus;

        public ApplicationStatus Status {
            get => status;
            set {
                status = value;
                if (status.Source == null) {
                    status.Source = Loc.Instance["LblFlatWizardCapture"];
                } else if (status.Source == Title) {
                    if (prevStatus != null) {
                        if (string.IsNullOrWhiteSpace(status.Status) && (status.Status2 != null || status.Status3 != null)) {
                            status.Status = prevStatus.Status;
                        }

                        if (status.Status2 == null && prevStatus.Status2 != null) {
                            status.Status2 = prevStatus.Status2;
                            status.Progress2 = prevStatus.Progress2;
                            status.MaxProgress2 = prevStatus.MaxProgress2;
                            status.ProgressType2 = prevStatus.ProgressType2;
                        }
                        if (status.Status3 == null && prevStatus.Status3 != null) {
                            status.Status3 = prevStatus.Status3;
                            status.Progress3 = prevStatus.Progress3;
                            status.MaxProgress3 = prevStatus.MaxProgress3;
                            status.ProgressType3 = prevStatus.ProgressType3;
                        }
                    }
                    prevStatus = status;
                }

                RaisePropertyChanged();

                applicationStatusMediator.StatusUpdate(status);
            }
        }

        private bool pauseBetweenFilters;

        public bool PauseBetweenFilters {
            get => pauseBetweenFilters;
            set {
                pauseBetweenFilters = value;
                RaisePropertyChanged();
            }
        }

        public FlatWizardMode FlatWizardMode {
            get => profileService.ActiveProfile.FlatWizardSettings.FlatWizardMode;
            set {
                if (profileService.ActiveProfile.FlatWizardSettings.FlatWizardMode != value) {
                    profileService.ActiveProfile.FlatWizardSettings.FlatWizardMode = value;
                    RaisePropertyChanged(nameof(StartFlatExposureTooltip));
                    RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
                    RaisePropertyChanged();
                    RefreshCommands();
                }
            }
        }

        private FlatDeviceInfo flatDeviceInfo;

        public FlatDeviceInfo FlatDeviceInfo {
            get => flatDeviceInfo;
            private set {
                flatDeviceInfo = value;
                RaisePropertyChanged();
            }
        }

        private CancellationTokenSource flatSequenceCts = new();

        [RelayCommand(CanExecute = nameof(CanStartFlatSequence), FlowExceptionsToTaskScheduler = true)]
        private Task<bool> StartFlatSequence() =>
            CaptureWithCameraBlock([SingleFlatWizardFilterSettings], pauseTokenSource.Token);

        private bool CanStartFlatSequence() =>
            CameraInfo.Connected && MountReadyForFlats && cameraMediator.IsFreeToCapture(this);

        [RelayCommand(CanExecute = nameof(CanStartMultiFlatSequence), FlowExceptionsToTaskScheduler = true)]
        private Task<bool> StartMultiFlatSequence() => CaptureWithCameraBlock(Filters, pauseTokenSource.Token);

        private bool CanStartMultiFlatSequence() =>
            CameraInfo.Connected && filterWheelInfo.Connected && HasSelectedFilters
                && MountReadyForFlats && cameraMediator.IsFreeToCapture(this);

        [RelayCommand(CanExecute = nameof(CanSlewToZenith), FlowExceptionsToTaskScheduler = true)]
        private Task<bool> SlewToZenith() => panel.SlewToZenith(AltitudeSite, CancellationToken.None);

        private bool CanSlewToZenith() => telescopeInfo.Connected;

        [RelayCommand]
        private void CancelFlatExposureSequence() {
            try { flatSequenceCts?.Cancel(); } catch { }
        }

        [RelayCommand]
        private void PauseFlatExposureSequence() => IsPaused = true;

        [RelayCommand]
        private void ResumeFlatExposureSequence() => IsPaused = false;

        /// <summary>
        /// Toolkit commands do not listen to <see cref="CommandManager.RequerySuggested"/>, so every
        /// input to the start and slew predicates has to raise CanExecuteChanged explicitly.
        /// </summary>
        private void RefreshCommands() {
            var dispatcher = Application.Current?.Dispatcher;

            if (dispatcher is null || dispatcher.CheckAccess()) {
                NotifyCommands();
            } else {
                dispatcher.BeginInvoke(NotifyCommands);
            }
        }

        private void NotifyCommands() {
            StartFlatSequenceCommand.NotifyCanExecuteChanged();
            StartMultiFlatSequenceCommand.NotifyCanExecuteChanged();
            SlewToZenithCommand.NotifyCanExecuteChanged();
        }

        private async Task<bool> CaptureWithCameraBlock(IEnumerable<FlatWizardFilterSettingsWrapper> rows, PauseToken pt) {
            cameraMediator.RegisterCaptureBlock(this);
            RefreshCommands();

            try {
                return await StartFlatMagic(rows, pt);
            } finally {
                cameraMediator.ReleaseCaptureBlock(this);
                RefreshCommands();
            }
        }

        [ObservableProperty]
        public partial ISequenceItem ActiveFlatInstruction { get; set; }

        partial void OnActiveFlatInstructionChanged(ISequenceItem oldValue, ISequenceItem newValue) {
            if (oldValue is IPanelFlatInstruction previous) {
                previous.PropertyChanged -= PanelMeasurementChanged;
                previous.GetExposureItem().ExposureTimeExpression.PropertyChanged -= PanelMeasurementChanged;
            }

            if (newValue is IPanelFlatInstruction current) {
                current.PropertyChanged += PanelMeasurementChanged;
                // The generated ExposureTime setter publishes changes on its expression.
                current.GetExposureItem().ExposureTimeExpression.PropertyChanged += PanelMeasurementChanged;
                CalculatedExposureTime = current.GetExposureItem().ExposureTime;
                CalculatedHistogramMean = current.DeterminedHistogramADU;
            } else {
                CalculatedExposureTime = 0;
                CalculatedHistogramMean = 0;
            }
        }

        private void PanelMeasurementChanged(object sender, PropertyChangedEventArgs e) {
            if (sender is Expression exposure && e.PropertyName == nameof(exposure.Value)) {
                CalculatedExposureTime = exposure.Value;
            } else if (sender is IPanelFlatInstruction item && e.PropertyName == nameof(item.DeterminedHistogramADU)) {
                CalculatedHistogramMean = item.DeterminedHistogramADU;
            }
        }

        public SkyFlatWorkflow Sky { get; }

        [ObservableProperty]
        public partial int MultiFilterTab { get; set; }

        private FilterInfo CurrentWheelFilter => filterWheelInfo.Connected ? filterWheelInfo.SelectedFilter : null;

        public bool HasSelectedFilters => Filters.Any(row => row.IsChecked);

        private void FilterSelectionChanged(object sender, PropertyChangedEventArgs e) => NotifyFilterSelectionChanged();

        private void NotifyFilterSelectionChanged() {
            RaisePropertyChanged(nameof(HasSelectedFilters));
            RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
            RefreshCommands();
        }

        private List<SkyFlatFilter> GetSkyRows(IEnumerable<FlatWizardFilterSettingsWrapper> rows) =>
            SkyFlatWorkflow.CreateRows(rows.Where(row => row.IsChecked || row == SingleFlatWizardFilterSettings),
                CurrentWheelFilter, profileService.ActiveProfile.FilterWheelSettings, FlatCount);

        private PanelFlatOptions GetPanelOptions() =>
            new(FlatWizardMode, FlatCount, DarkFlatCount, PauseBetweenFilters, TargetName, telescopeInfo.Coordinates);

        /// <summary>
        /// The histogram belongs to the wizard's own imaging view model; the shared interface does not expose it.
        /// </summary>
        private void ClearHistogram() {
            if (imagingVM is NINA.ViewModel.ImagingVM { ImgStatisticsVM: { } statistics }) {
                statistics.Statistics = null;
            }
        }

        private void StartConditionsChanged() {
            RaisePropertyChanged(nameof(StartFlatExposureTooltip));
            RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
            RefreshCommands();
        }

        public async Task<bool> StartFlatMagic(IEnumerable<FlatWizardFilterSettingsWrapper> filterSettingsWrappers, PauseToken pt) {
            try {
                var wheelSettings = profileService.ActiveProfile.FilterWheelSettings;
                var eligibleFilters = filterSettingsWrappers.Where(row =>
                    !CalibrationFilter.IsOpaque(wheelSettings, row.Filter ?? CurrentWheelFilter)).ToList();

                if (eligibleFilters.Count == 0) {
                    Logger.Warning(Loc.Instance["LblNoEligibleFlatFilter"]);
                    Notification.ShowWarning(Loc.Instance["LblNoEligibleFlatFilter"]);
                    return false;
                }

                var skyRows = FlatWizardMode == FlatWizardMode.SKYFLAT ? GetSkyRows(eligibleFilters) : null;
                if (skyRows?.Count == 0) {
                    Logger.Warning(Loc.Instance["LblFlatWizardSelectFilter"]);
                    Notification.ShowWarning(Loc.Instance["LblFlatWizardSelectFilter"]);
                    return false;
                }

                if (!HasWritePermission(profileService.ActiveProfile.ImageFileSettings.FilePath)) {
                    return false;
                }

                flatSequenceCts?.Dispose();
                flatSequenceCts = new CancellationTokenSource();

                var token = flatSequenceCts.Token;
                Task WaitForResume(CancellationToken ct) => WaitWhilePaused(pt, ct);

                if (skyRows != null) {
                    ActiveFlatInstruction = null;
                    await Sky.Run(skyRows, TargetName, progress, WaitForResume, token);
                } else {
                    await panel.Run(eligibleFilters, GetPanelOptions, item => ActiveFlatInstruction = item,
                        progress, WaitForResume, token);
                }
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                Logger.Error(ex);
                Notification.ShowError(ex.Message);
                return false;
            } finally {
                IsPaused = false;
                imagingVM.DestroyImage();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                progress.Report(new ApplicationStatus());
                progress.Report(new ApplicationStatus { Source = Title });
            }

            return true;
        }

        public IWindowService WindowService { get; set; } = new WindowService();

        private void FiltersCollectionChanged(object sender, NotifyCollectionChangedEventArgs e) {
            if (!watchedFilterList.Where(f => !f.IsOpaque).SequenceEqual(Filters.Select(row => row.Filter))) {
                UpdateFilterWheelsSettings();
            }
        }

        private void UpdateFilterWheelsSettings() {
            var selectedFilter = SelectedFilter?.Position;
            var previous = Filters.ToList();
            Filters.Clear();
            foreach (var filter in profileService.ActiveProfile.FilterWheelSettings.FilterWheelFilters.Where(f => !f.IsOpaque)) {
                var row = previous.FirstOrDefault(r => r.Filter == filter && r.Settings == filter.FlatWizardFilterSettings);
                if (row == null) {
                    row = new FlatWizardFilterSettingsWrapper(filter, filter.FlatWizardFilterSettings, GetBitDepth(), CameraInfo, flatDeviceInfo);
                    PropertyChangedEventManager.AddHandler(row, FilterSelectionChanged, nameof(row.IsChecked));
                } else {
                    previous.Remove(row);
                }

                Filters.Add(row);
            }

            foreach (var removed in previous) {
                PropertyChangedEventManager.RemoveHandler(removed, FilterSelectionChanged, nameof(removed.IsChecked));
                removed.DetachSettings();
            }

            SelectedFilter = Filters.FirstOrDefault(f => f.Filter?.Position == selectedFilter)?.Filter;

            RaisePropertyChanged(nameof(Filters));
            RaisePropertyChanged(nameof(FilterInfos));
            NotifyFilterSelectionChanged();
        }

        private void UpdateProfileValues(object sender, System.ComponentModel.PropertyChangedEventArgs e) {
            if (Math.Abs(profileService.ActiveProfile.FlatWizardSettings.HistogramMeanTarget - SingleFlatWizardFilterSettings.Settings.HistogramMeanTarget) > 0.1) {
                profileService.ActiveProfile.FlatWizardSettings.HistogramMeanTarget = SingleFlatWizardFilterSettings.Settings.HistogramMeanTarget;
            }

            if (Math.Abs(profileService.ActiveProfile.FlatWizardSettings.HistogramTolerance - SingleFlatWizardFilterSettings.Settings.HistogramTolerance) > 0.1) {
                profileService.ActiveProfile.FlatWizardSettings.HistogramTolerance = SingleFlatWizardFilterSettings.Settings.HistogramTolerance;
            }

            if (Math.Abs(profileService.ActiveProfile.CameraSettings.MaxFlatExposureTime - SingleFlatWizardFilterSettings.Settings.MaxFlatExposureTime) > 0.0001) {
                profileService.ActiveProfile.CameraSettings.MaxFlatExposureTime = SingleFlatWizardFilterSettings.Settings.MaxFlatExposureTime;
            }

            if (Math.Abs(profileService.ActiveProfile.CameraSettings.MinFlatExposureTime - SingleFlatWizardFilterSettings.Settings.MinFlatExposureTime) > 0.0001) {
                profileService.ActiveProfile.CameraSettings.MinFlatExposureTime = SingleFlatWizardFilterSettings.Settings.MinFlatExposureTime;
            }
        }

        public static bool HasWritePermission(string dir) {
            if (!Directory.Exists(dir)) {
                Logger.Error(Loc.Instance["LblDirectoryNotFound"]);
                Notification.ShowError(Loc.Instance["LblDirectoryNotFound"]);
                return false;
            }

            try {
                using var fs = File.Create(Path.Combine(dir, Path.GetRandomFileName()), 1,
                    FileOptions.DeleteOnClose); return true;
            } catch (UnauthorizedAccessException ex) {
                Logger.Error(Loc.Instance["LblDirectoryNotWritable"], ex);
                Notification.ShowError(Loc.Instance["LblDirectoryNotWritable"]);
                return false;
            }
        }

        private async Task WaitWhilePaused(PauseToken pt, CancellationToken token) {
            if (!pt.IsPaused) {
                return;
            }

            IsPaused = true;
            progress.Report(new ApplicationStatus { Status = Loc.Instance["LblPaused"], Source = Title });
            await pt.WaitWhilePausedAsync(token);
            IsPaused = false;
        }

        public void UpdateDeviceInfo(CameraInfo deviceInfo) {
            var prevBitDepth = CameraInfo?.BitDepth ?? 0;
            CameraInfo = deviceInfo;
            CameraConnected = CameraInfo?.Connected ?? false;
            RefreshCommands();

            if (prevBitDepth == CameraInfo?.BitDepth) return;
            var bitDepth = GetBitDepth();
            SingleFlatWizardFilterSettings.BitDepth = bitDepth;
            SingleFlatWizardFilterSettings.CameraInfo = CameraInfo;
            foreach (var filter in Filters) {
                filter.BitDepth = bitDepth;
                filter.CameraInfo = deviceInfo;
            }
            RaisePropertyChanged(nameof(StartFlatExposureTooltip));
            RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
        }

        private FilterWheelInfo filterWheelInfo = DeviceInfo.CreateDefaultInstance<FilterWheelInfo>();

        public void UpdateDeviceInfo(FilterWheelInfo deviceInfo) {
            filterWheelInfo = deviceInfo;
            RaisePropertyChanged(nameof(StartFlatExposureTooltip));
            RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
            RefreshCommands();
        }

        private TelescopeInfo telescopeInfo = DeviceInfo.CreateDefaultInstance<TelescopeInfo>();

        public void UpdateDeviceInfo(TelescopeInfo deviceInfo) {
            telescopeInfo = deviceInfo;
            RaisePropertyChanged(nameof(StartFlatExposureTooltip));
            RaisePropertyChanged(nameof(StartFlatExposureMultiTooltip));
            RaisePropertyChanged(nameof(SlewToZenithTooltip));
            RaisePropertyChanged(nameof(SlewToZenithTooltipEnabled));
            RefreshCommands();
        }

        public void UpdateDeviceInfo(FlatDeviceInfo deviceInfo) {
            FlatDeviceInfo = deviceInfo;
            if (FlatDeviceInfo.Connected) {
                PanelFlatWorkflow.AdjustBrightnessLimits(SingleFlatWizardFilterSettings.Settings, deviceInfo);

                foreach (var setting in Filters) {
                    PanelFlatWorkflow.AdjustBrightnessLimits(setting.Settings, deviceInfo);
                }
            }
        }
    }
}