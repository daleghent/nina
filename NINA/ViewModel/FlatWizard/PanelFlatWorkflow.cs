using NINA.Astrometry;
using NINA.Astrometry.Interfaces;
using NINA.Core.Enum;
using NINA.Core.Interfaces;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Equipment.MyFlatDevice;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Model;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Container;
using NINA.Sequencer.Logic;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace NINA.ViewModel.FlatWizard {
    internal readonly record struct PanelFlatOptions(
        FlatWizardMode Mode, int FlatCount, int DarkFlatCount, bool PauseBetweenFilters, string TargetName, Coordinates Coordinates);

    internal sealed class PanelFlatWorkflow(
        IProfileService profileService,
        ICameraMediator cameraMediator,
        IImagingMediator preview,
        IImageSaveMediator imageSaveMediator,
        IImageHistoryVM imageHistory,
        IFilterWheelMediator filterWheelMediator,
        IFlatDeviceMediator flatDeviceMediator,
        ITelescopeMediator telescopeMediator,
        INighttimeCalculator nighttimeCalculator,
        ISymbolBroker symbolBroker,
        IMyMessageBoxVM messageBox,
        IApplicationStatusMediator applicationStatusMediator) {
        private static string Title => Loc.Instance["LblFlatWizard"];

        public async Task Run(
            IReadOnlyList<FlatWizardFilterSettingsWrapper> filters,
            Func<PanelFlatOptions> getOptions,
            Action<IPanelFlatInstruction> setActiveInstruction,
            IProgress<ApplicationStatus> progress,
            Func<CancellationToken, Task> waitWhilePaused,
            CancellationToken token) {
            var exposures = new Dictionary<FlatWizardFilterSettingsWrapper, double>();
            var instructionProgress = new Progress<ApplicationStatus>(status => applicationStatusMediator.StatusUpdate(status));
            var index = 0;

            foreach (var row in filters) {
                if (!row.IsChecked) {
                    continue;
                }

                var count = filters.Count(f => f.IsChecked);
                index++;
                if (getOptions().PauseBetweenFilters) {
                    var answer = messageBox.Show(
                        string.Format(Loc.Instance["LblPrepFlatFilterMsgBox"], row.Filter?.Name ?? string.Empty),
                        Title, MessageBoxButton.OKCancel, MessageBoxResult.OK);
                    if (answer == MessageBoxResult.Cancel) {
                        throw new OperationCanceledException();
                    }
                }

                progress.Report(new ApplicationStatus {
                    Status = $"{Loc.Instance["LblFilter"]}: {row.Filter?.Name ?? string.Empty}",
                    Progress = index,
                    MaxProgress = count,
                    ProgressType = ApplicationStatus.StatusProgressType.ValueOfMaxValue,
                    Source = Title
                });

                var options = getOptions();
                var instruction = CreateInstruction(row, options);
                setActiveInstruction(instruction);
                var settings = profileService.ActiveProfile.FlatWizardSettings;
                bool openForDarks = index == count && settings.OpenForDarkFlats && options.DarkFlatCount > 0;
                instruction.KeepPanelClosed = index < count || (!settings.OpenWhenDone && !openForDarks);

                try {
                    if (!instruction.Validate()) {
                        throw new SequenceEntityFailedValidationException(string.Join(",", instruction.Issues));
                    }

                    await instruction.Execute(instructionProgress, token);
                    exposures.Add(row, instruction.GetExposureItem().ExposureTime);
                } catch (OperationCanceledException) {
                    throw;
                } catch (Exception ex) {
                    var message = string.IsNullOrEmpty(row.Filter?.Name)
                        ? string.Format(Loc.Instance["LblFlatWizardFailed"], ex.Message)
                        : string.Format(Loc.Instance["LblFlatWizardFailedForFilter"], row.Filter.Name, ex.Message);
                    Logger.Error(message, ex);
                    Notification.ShowError(message);
                }

                await waitWhilePaused(token);
            }

            await TakeDarkFlats(exposures, getOptions, progress, waitWhilePaused, token);

            if (profileService.ActiveProfile.FlatWizardSettings.OpenWhenDone) {
                await flatDeviceMediator.OpenCover(progress, token);
            } else {
                await flatDeviceMediator.CloseCover(progress, token);
            }
        }

        private IPanelFlatInstruction CreateInstruction(FlatWizardFilterSettingsWrapper row, PanelFlatOptions options) {
            var settings = row.Settings;
            IPanelFlatInstruction instruction;
            if (options.Mode == FlatWizardMode.DYNAMICBRIGHTNESS) {
                var item = new AutoBrightnessFlat(
                    profileService, cameraMediator, preview, imageSaveMediator, imageHistory, filterWheelMediator, flatDeviceMediator) {
                    MinBrightness = settings.MinAbsoluteFlatDeviceBrightness,
                    MaxBrightness = settings.MaxAbsoluteFlatDeviceBrightness
                };
                item.GetExposureItem().ExposureTime = settings.MaxFlatExposureTime;
                instruction = item;
            } else {
                var item = new AutoExposureFlat(
                    profileService, cameraMediator, preview, imageSaveMediator, imageHistory, filterWheelMediator, flatDeviceMediator) {
                    MinExposure = settings.MinFlatExposureTime,
                    MaxExposure = settings.MaxFlatExposureTime
                };
                item.GetSetBrightnessItem().Brightness = settings.MaxAbsoluteFlatDeviceBrightness;
                instruction = item;
            }

            instruction.GetSwitchFilterItem().Filter = row.Filter;
            var exposure = instruction.GetExposureItem();
            exposure.Binning = settings.Binning;
            exposure.Gain = settings.Gain;
            exposure.Offset = settings.Offset;
            instruction.HistogramTargetPercentage = settings.HistogramMeanTarget;
            instruction.HistogramTolerancePercentage = settings.HistogramTolerance;
            instruction.GetIterations().Iterations = options.FlatCount;

            // The sequencer reads target metadata from the instruction's parent.
            var site = profileService.ActiveProfile.AstrometrySettings;
            var parent = new DeepSkyObjectContainer(
                profileService, nighttimeCalculator, null, null, null, cameraMediator, filterWheelMediator, symbolBroker) {
                Target = new InputTarget(Angle.ByDegree(site.Latitude), Angle.ByDegree(site.Longitude), site.Horizon) {
                    TargetName = options.TargetName,
                    InputCoordinates = new InputCoordinates { Coordinates = options.Coordinates }
                }
            };
            parent.Add(instruction);
            return instruction;
        }

        private async Task TakeDarkFlats(
            IReadOnlyDictionary<FlatWizardFilterSettingsWrapper, double> exposures,
            Func<PanelFlatOptions> getOptions,
            IProgress<ApplicationStatus> progress,
            Func<CancellationToken, Task> waitWhilePaused,
            CancellationToken token) {
            if (exposures.Count == 0 || getOptions().DarkFlatCount <= 0) {
                return;
            }

            progress.Report(new ApplicationStatus { Status = Loc.Instance["LblPreparingDarkFlatSequence"], Source = Title });
            var device = flatDeviceMediator.GetInfo();
            if (device?.Connected == true) {
                await flatDeviceMediator.ToggleLight(false, null, token);
                if (device.SupportsOpenClose && profileService.ActiveProfile.FlatWizardSettings.OpenForDarkFlats) {
                    await flatDeviceMediator.OpenCover(null, token);
                }
            }

            if (!profileService.ActiveProfile.FilterWheelSettings.UseOpaqueFilterForDarkAndBias &&
                messageBox.Show(Loc.Instance["LblCoverScopeMsgBox"], Loc.Instance["LblCoverScopeMsgBoxTitle"],
                    MessageBoxButton.OKCancel, MessageBoxResult.OK) != MessageBoxResult.OK) {
                return;
            }

            await using var series = OpaqueFilterSeries.Begin();
            var index = 0;
            foreach (var (row, time) in exposures) {
                progress.Report(new ApplicationStatus {
                    Status2 = $"{Loc.Instance["LblFilter"]} {row.Filter?.Name ?? string.Empty}",
                    Progress2 = ++index,
                    MaxProgress2 = exposures.Count,
                    ProgressType2 = ApplicationStatus.StatusProgressType.ValueOfMaxValue,
                    Status3 = Loc.Instance["LblExposures"],
                    Progress3 = 0,
                    MaxProgress3 = 0,
                    ProgressType3 = ApplicationStatus.StatusProgressType.ValueOfMaxValue,
                    Source = Title
                });

                var sequence = new CaptureSequence(
                    time, CaptureSequence.ImageTypes.DARK, row.Filter, row.Settings.Binning, getOptions().DarkFlatCount) {
                    Gain = row.Settings.Gain,
                    Offset = row.Settings.Offset
                };
                while (sequence.ProgressExposureCount < sequence.TotalExposureCount) {
                    progress.Report(new ApplicationStatus {
                        Status3 = Loc.Instance["LblExposures"],
                        Progress3 = sequence.ProgressExposureCount + 1,
                        MaxProgress3 = sequence.TotalExposureCount,
                        ProgressType3 = ApplicationStatus.StatusProgressType.ValueOfMaxValue,
                        Source = Title
                    });

                    var frame = await preview.CaptureImage(sequence, token, progress);
                    var data = await frame.ToImageData(progress, token);
                    data.MetaData.Target.Name = getOptions().TargetName;
                    var prepared = preview.PrepareImage(data, new PrepareImageParameters(true, false), token);
                    await imageSaveMediator.Enqueue(data, prepared, progress, token);
                    sequence.ProgressExposureCount++;

                    await waitWhilePaused(token);
                    token.ThrowIfCancellationRequested();
                }

                progress.Report(new ApplicationStatus { Status = Loc.Instance["LblSavingImage"] });
            }
        }

        public async Task<bool> SlewToZenith(AltitudeSite site, CancellationToken token) {
            var latitude = Angle.ByDegree(profileService.ActiveProfile.AstrometrySettings.Latitude);
            var longitude = Angle.ByDegree(profileService.ActiveProfile.AstrometrySettings.Longitude);
            var elevation = profileService.ActiveProfile.AstrometrySettings.Elevation;
            var azimuth = site == AltitudeSite.WEST ? Angle.ByDegree(90) : Angle.ByDegree(270);
            var target = new TopocentricCoordinates(azimuth, Angle.ByDegree(89), latitude, longitude, elevation);
            if (telescopeMediator.GetInfo().CanSlewAltAz) {
                return await telescopeMediator.SlewToTopocentricCoordinates(target, token);
            }

            if (!await telescopeMediator.SlewToCoordinatesAsync(target, token)) {
                return false;
            }

            telescopeMediator.SetTrackingEnabled(false);
            return true;
        }

        public static void AdjustBrightnessLimits(FlatWizardFilterSettings settings, FlatDeviceInfo device) {
            if (settings.MinAbsoluteFlatDeviceBrightness < device.MinBrightness) {
                settings.MinAbsoluteFlatDeviceBrightness = device.MinBrightness;
            }

            if (settings.MaxAbsoluteFlatDeviceBrightness < device.MinBrightness) {
                settings.MaxAbsoluteFlatDeviceBrightness = device.MinBrightness;
            }

            if (settings.MinAbsoluteFlatDeviceBrightness > device.MaxBrightness) {
                settings.MinAbsoluteFlatDeviceBrightness = device.MaxBrightness;
            }

            if (settings.MaxAbsoluteFlatDeviceBrightness > device.MaxBrightness) {
                settings.MaxAbsoluteFlatDeviceBrightness = device.MaxBrightness;
            }
        }
    }
}
