using NINA.Astrometry;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.MyMessageBox;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Equipment.Model;
using NINA.Image.ImageAnalysis;
using NINA.Image.ImageData;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    public sealed class SkyFlatSessionController(IProfileService profiles, ICameraMediator camera, IImagingMediator imaging,
        IImageSaveMediator saving, IFilterWheelMediator wheel, ITelescopeMediator telescope, IDomeMediator dome,
        IDomeFollower follower, IGuiderMediator guider, ISafetyMonitorMediator safety) {
        private readonly SemaphoreSlim ownership = new(1, 1);

        internal TimeProvider Clock { get; init; } = TimeProvider.System;
        internal Func<DateTime, ObserverInfo, double> Altitude { get; init; } = AstroUtil.GetSunAltitude;
        internal Func<CancellationToken, bool> ConfirmOpenShutter { get; init; } = token =>
            MyMessageBox.Show(Loc.Instance["LblSkyFlatConfirmOpenShutter"], Loc.Instance["LblSkyFlatSession"],
                MessageBoxButton.YesNo, MessageBoxResult.No, token) == MessageBoxResult.Yes;

        private DateTime Now => Clock.GetUtcNow().UtcDateTime;
        internal IProfile Profile => profiles.ActiveProfile;

        internal static SkyFlatSettings Training(IProfile profile) =>
            (profile.FlatWizardSettings as IHasSkyFlatSettings)?.SkyFlats ?? throw new InvalidOperationException(Loc.Instance["LblSkyFlatProfileUnavailable"]);

        private static ObserverInfo Site(IProfile profile) => new() {
            Latitude = profile.AstrometrySettings.Latitude,
            Longitude = profile.AstrometrySettings.Longitude,
            Elevation = profile.AstrometrySettings.Elevation
        };

        internal static string Label(string key, params object[] args) => string.Format(Loc.Instance[key], args);

        internal static bool OptionsValid(SkyFlatSessionOptions options) =>
            options.LowerSunAltitude >= -90 && options.UpperSunAltitude <= 90 && options.LowerSunAltitude < options.UpperSunAltitude
            && (!options.AutomaticPointing || options.PointingAltitude is > 0 and < 90 && options.RecenterTolerance is > 0 and < 90);

        internal string Validate(SkyFlatSessionOptions options, IReadOnlyList<SkyFlatFilter> rows) {
            if (rows.Count == 0 || rows.Any(IsOpaque)) {
                return Loc.Instance["LblNoEligibleFlatFilter"];
            }

            if (!OptionsValid(options) || rows.Any(x => !x.IsValid)
                || rows.Select(x => x.FilterId).Distinct().Count() != rows.Count) {
                return Loc.Instance["LblSkyFlatInvalidSession"];
            }

            if (!camera.GetInfo().Connected) {
                return Loc.Instance["LblCameraNotConnected"];
            }

            if (rows.Any(x => x.FilterId != Guid.Empty && (!wheel.GetInfo().Connected || ResolveFilter(x) == null))
                || rows.Any(x => x.FilterId == Guid.Empty && wheel.GetInfo().Connected)) {
                return Loc.Instance["LblSkyFlatFilterUnavailable"];
            }

            if (options.AutomaticPointing || options.Dither || options.ParkAfterSession) {
                var mount = telescope.GetInfo();
                if (!mount.Connected) {
                    return Loc.Instance["LblTelescopeNotConnected"];
                }

                bool canUnpark = options.AutomaticPointing && options.UnparkBeforeSlew;
                if (mount.AtPark && !canUnpark && (options.AutomaticPointing || options.Dither)) {
                    return Loc.Instance["LblSkyFlatMountUnavailable"];
                }

                if (options.Dither && !mount.CanPulseGuide) {
                    return Loc.Instance["Lbl_SequenceItem_FlatDevice_SkyFlat_Validation_Dither_CannotPulseGuide"];
                }
            }

            return null;
        }

        internal bool IsOpaque(SkyFlatFilter row) => ResolveFilter(row)?.IsOpaque == true;

        private FilterInfo ResolveFilter(SkyFlatFilter row) =>
            Profile.FilterWheelSettings.FilterWheelFilters.FirstOrDefault(x => x.SkyFlatId == row.FilterId);

        internal async Task<string> Run(SkyFlatSessionOptions options, IReadOnlyList<SkyFlatFilter> rows, SkyFlatRun run,
            string targetName, string note, Action<ImageMetaData> metadata, IProgress<ApplicationStatus> progress,
            CancellationToken token, Func<CancellationToken, Task> waitWhilePaused = null, IImagingMediator preview = null,
            bool isLastAttempt = true) {
            var requestedProfile = Profile;
            var armed = Now;
            var snapshot = options.Copy();
            await ownership.WaitAsync(token);

            // Losing the camera or wheel ends capture but can still leave the mount available to park.
            using var motion = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var active = CancellationTokenSource.CreateLinkedTokenSource(motion.Token);

            void Changed(object sender, EventArgs e) => motion.Cancel();

            Task CaptureDisconnected(object sender, EventArgs e) {
                active.Cancel();
                return Task.CompletedTask;
            }

            Task Disconnected(object sender, EventArgs e) {
                motion.Cancel();
                return Task.CompletedTask;
            }

            void SafetyChanged(object sender, IsSafeEventArgs e) {
                if (!e.IsSafe) {
                    motion.Cancel();
                }
            }

            async Task FinishAttempt(SkyFlatPointing pointing, bool completed) {
                if (motion.IsCancellationRequested || !snapshot.ParkAfterSession || run.ProfileId != requestedProfile.Id) {
                    run.ParkPending = false;
                    return;
                }

                if (!run.ParkPending || (!completed && !isLastAttempt)) {
                    return;
                }

                run.ParkPending = false;
                try {
                    await pointing.Park(progress, motion.Token);
                } catch (Exception ex) when (!completed) {
                    // Preserve the acquisition failure for the caller's error handling.
                    Logger.Error(Loc.Instance["LblSkyFlatParkFailed"], ex);
                    Notification.ShowError(Loc.Instance["LblSkyFlatParkFailed"]);
                }
            }

            bool needsWheel = rows.Any(x => x.FilterId != Guid.Empty);
            bool needsMount = snapshot.AutomaticPointing || snapshot.Dither || snapshot.ParkAfterSession;
            try {
                profiles.ProfileChanged += Changed;
                profiles.LocationChanged += Changed;
                camera.Disconnected += CaptureDisconnected;
                if (needsWheel) {
                    wheel.Disconnected += CaptureDisconnected;
                }
                if (needsMount) {
                    telescope.Disconnected += Disconnected;
                }
                dome.Disconnected += Disconnected;
                safety.Disconnected += Disconnected;
                safety.IsSafeChanged += SafetyChanged;

                if (!ReferenceEquals(requestedProfile, Profile)) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatEquipmentChanged"]);
                }

                using var pointing = new SkyFlatPointing(profiles, telescope, dome, follower, guider, safety);
                bool completed = false;
                try {
                    string issue = Validate(snapshot, rows);
                    if (issue != null) {
                        throw new SequenceEntityFailedException(issue);
                    }

                    var summary = await Acquire(snapshot, rows, run, armed, targetName, note, metadata, progress,
                        waitWhilePaused, preview ?? imaging, pointing, active.Token);
                    completed = true;
                    return summary;
                } finally {
                    await FinishAttempt(pointing, completed);
                }
            } catch (OperationCanceledException) when (!token.IsCancellationRequested && active.IsCancellationRequested) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatEquipmentChanged"]);
            } finally {
                profiles.ProfileChanged -= Changed;
                profiles.LocationChanged -= Changed;
                camera.Disconnected -= CaptureDisconnected;
                wheel.Disconnected -= CaptureDisconnected;
                telescope.Disconnected -= Disconnected;
                dome.Disconnected -= Disconnected;
                safety.Disconnected -= Disconnected;
                safety.IsSafeChanged -= SafetyChanged;
                ownership.Release();
            }
        }

        private async Task<string> Acquire(SkyFlatSessionOptions options, IReadOnlyList<SkyFlatFilter> rows, SkyFlatRun run, DateTime armed,
            string targetName, string note, Action<ImageMetaData> metadata, IProgress<ApplicationStatus> progress,
            Func<CancellationToken, Task> waitWhilePaused, IImagingMediator preview, SkyFlatPointing pointing, CancellationToken token) {
            var profile = Profile;
            var site = Site(profile);
            var training = Training(profile);
            var device = camera.GetInfo();
            double Sun(DateTime t) => Altitude(t, site);
            if (run.ProfileId.HasValue && run.ProfileId != profile.Id) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatEquipmentChanged"]);
            }

            if (run.ArmedUtc.HasValue && (run.Latitude != site.Latitude || run.Longitude != site.Longitude || run.Elevation != site.Elevation
                || run.Camera != device.DeviceId || run.Wheel != wheel.GetInfo().DeviceId || run.Window != null && run.Window.Dawn != options.Dawn)) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatEquipmentChanged"]);
            }

            run.ProfileId = profile.Id;
            run.Camera = device.DeviceId;
            run.Wheel = wheel.GetInfo().DeviceId;
            run.Latitude = site.Latitude;
            run.Longitude = site.Longitude;
            run.Elevation = site.Elevation;
            run.ArmedUtc ??= armed;
            run.ParkPending = options.ParkAfterSession;
            var window = run.Window ??= TwilightFlatWindow.Find(run.ArmedUtc.Value, options.Dawn, options.LowerSunAltitude, options.UpperSunAltitude, Sun);
            var candidates = rows.Select(row => MakeCandidate(row, device, site, options)).ToArray();
            var reason = "LblSkyFlatWindowClosed";
            token.ThrowIfCancellationRequested();
            if (window == null) {
                return Summary("LblSkyFlatNoWindow", rows);
            }

            foreach (var candidate in candidates) {
                candidate.UpdatePrediction(training.Observations, run.Id);
            }

            var probeStart = candidates.Select(c => window.Crossing(c.Prediction?.AltitudeAt(options.Dawn ? c.Maximum : c.Minimum) ?? double.NaN, Sun)
                ?? window.StartUtc).Min();
            double preparationSeconds = Math.Max(30, profile.TelescopeSettings.SettleTime);
            probeStart = probeStart.AddSeconds(-preparationSeconds);
            var first = true;
            var dither = false;
            double overhead = 1;
            double switchTime = 0;
            while (Now < window.EndUtc) {
                token.ThrowIfCancellationRequested();
                if (waitWhilePaused != null) {
                    await waitWhilePaused(token);
                }

                var now = Now;
                if (now >= window.EndUtc) {
                    break;
                }

                var pending = candidates.Where(c => c.Row.Saved < c.Row.Count && !c.Exhausted).ToArray();
                if (pending.Length == 0) {
                    reason = "LblSkyFlatExhausted";
                    break;
                }

                var earliest = first ? window.StartUtc.AddSeconds(-preparationSeconds) : window.StartUtc;
                var next = new[] { earliest, probeStart, pending.Min(c => c.ProbeAfter) }.Max();
                if (next > now) {
                    progress?.Report(new ApplicationStatus { Source = Loc.Instance["LblSkyFlatSession"], Status = Label("LblSkyFlatWaiting", next.ToLocalTime()) });
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, (new[] { next, window.EndUtc }.Min() - now).TotalSeconds)), Clock, token);
                    continue;
                }

                var ready = pending.Where(c => c.ProbeAfter <= now);
                var altitude = Sun(now);
                var rate = (Sun(now.AddSeconds(30)) - altitude) / 30;
                var current = wheel.GetInfo().SelectedFilter?.Position;
                var selected = options.AutomaticOrder
                    ? ready.OrderBy(c => c.Prediction == null && !c.HasMetered ? 0 : 1)
                        .ThenBy(c => c.Prediction == null ? c.InitialOrder : 0)
                        .ThenBy(c => c.Prediction != null && !c.InRange(altitude) ? 1 : 0)
                        .ThenBy(c => c.Slack(altitude, rate, overhead, c.Filter?.Position == current ? 0 : switchTime, window.EndUtc - now))
                        .ThenBy(c => c.Filter?.Position == current ? 0 : 1).First()
                    : ready.First();
                CheckEquipment(selected, pointing, token);

                if (first && options.AutomaticPointing && options.UnparkBeforeSlew) {
                    using var preparation = CancellationTokenSource.CreateLinkedTokenSource(token);
                    preparation.CancelAfter(window.EndUtc - now);
                    try {
                        await pointing.PrepareInitialSlew(options, site, now, ConfirmOpenShutter, progress, preparation.Token);
                        preparation.Token.ThrowIfCancellationRequested();
                    } catch (OperationCanceledException) when (!token.IsCancellationRequested && preparation.IsCancellationRequested) {
                        break;
                    }

                    now = Now;
                    if (now >= window.EndUtc) {
                        break;
                    }
                }

                pointing.CheckEnclosure();
                if (selected.Filter != null && selected.Filter.Position != current) {
                    var basis = !options.AutomaticOrder ? "LblSkyFlatListedOrder" : selected.Prediction != null ? "LblSkyFlatUrgency"
                        : selected.Filter.FilterType.HasValue ? "LblSkyFlatHistoryHint" : "LblSkyFlatProbe";
                    progress?.Report(new ApplicationStatus {
                        Source = Loc.Instance["LblSkyFlatSession"],
                        Status = Label("LblSkyFlatSwitching", FilterName(selected.Row), Loc.Instance[basis])
                    });
                    var changed = await wheel.ChangeFilter(selected.Filter, token, progress);
                    if (changed?.Position != selected.Filter.Position) {
                        throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatFilterUnavailable"]);
                    }

                    switchTime = (Now - now).TotalSeconds;
                }

                await pointing.Prepare(options, site, Now, first, options.Dither && dither, progress, token);
                first = false;
                dither = false;
                CheckEquipment(selected, pointing, token);
                pointing.CheckEnclosure();
                if (selected.Filter != null && wheel.GetInfo().SelectedFilter?.Position != selected.Position) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatFilterUnavailable"]);
                }

                var start = Now;
                if (start < window.StartUtc) {
                    continue;
                }

                double exposure = selected.Exposure(Sun(start));
                if (exposure > (window.EndUtc - start).TotalSeconds) {
                    selected.DeferUntil(window.EndUtc);
                    continue;
                }

                progress?.Report(new ApplicationStatus {
                    Source = Loc.Instance["LblSkyFlatSession"],
                    Status = Label("LblSkyFlatMetering", FilterName(selected.Row), exposure, selected.Row.Saved, selected.Row.Count),
                    Progress = selected.Row.Saved,
                    MaxProgress = selected.Row.Count,
                    ProgressType = ApplicationStatus.StatusProgressType.ValueOfMaxValue
                });

                var sequence = new CaptureSequence(exposure, CaptureSequence.ImageTypes.FLAT, selected.Filter,
                    new BinningMode(selected.Row.BinX, selected.Row.BinY), selected.Row.Count) {
                    ProgressExposureCount = selected.Row.Saved + 1,
                    Gain = selected.Row.Gain,
                    Offset = selected.Row.Offset,
                    ReadoutMode = selected.ReadoutMode
                };

                var frame = await SkyFlatFrame.Capture(preview, sequence, progress, token, targetName);
                var bits = frame.Data.Properties.BitDepth;
                if (!double.IsFinite(frame.Mean) || bits is < 1 or > 32 || frame.Mean < 0 || frame.Mean > Math.Pow(2, bits) - 1) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatInvalidMeasurement"]);
                }

                token.ThrowIfCancellationRequested();
                var state = HistogramMath.GetExposureAduState(frame.Mean, selected.Row.Target, bits, selected.Row.Tolerance);
                var outcome = state switch {
                    HistogramMath.ExposureAduState.ExposureAboveUpperBound => SkyFlatOutcome.TooBright,
                    HistogramMath.ExposureAduState.ExposureBelowLowerBound => SkyFlatOutcome.TooDim,
                    _ => SkyFlatOutcome.Accepted
                };
                var info = frame.Data.MetaData;
                var shutter = info.Image.ExposureStart == DateTime.MinValue ? start : info.Image.ExposureStart.ToUniversalTime();
                var mount = telescope.GetInfo();
                var actualExposure = info.Image.ExposureTime is > 0 && double.IsFinite(info.Image.ExposureTime)
                    ? info.Image.ExposureTime : sequence.ExposureTime;
                var actualCamera = !string.IsNullOrEmpty(info.Camera.Id);
                var sample = new SkyFlatObservation(run.Id, selected.Row.FilterId, FilterName(selected.Row), selected.Camera,
                    site.Latitude, site.Longitude, site.Elevation, options.Dawn, info.Camera.Gain >= 0 ? info.Camera.Gain : selected.Gain,
                    info.Camera.Offset >= 0 ? info.Camera.Offset : selected.Offset,
                    actualCamera ? (short)info.Camera.BinX : selected.Row.BinX, actualCamera ? (short)info.Camera.BinY : selected.Row.BinY,
                    string.IsNullOrEmpty(info.Camera.ReadoutModeName) ? selected.ReadoutMode : info.Camera.ReadoutModeIndex, shutter, Sun(shutter), mount.Altitude, mount.Azimuth,
                    actualExposure, selected.Minimum, selected.Maximum, selected.Row.Target, frame.Mean, bits, outcome, note,
                    selected.Wheel, options.AutomaticPointing, options.PointingAltitude, selected.Row.Tolerance);

                if (outcome == SkyFlatOutcome.Accepted) {
                    metadata?.Invoke(info);
                    await ((IConfirmedImageSave)saving).SaveAndWait(frame.Data, frame.Prepared, progress, token);
                    selected.CreditSavedFrame();
                    dither = true;
                } else {
                    await frame.Prepared;
                }

                training.Record(sample);
                selected.Measured(sample, Now);
                selected.UpdatePrediction(training.Observations, run.Id);
                overhead = Math.Max(0, (Now - now).TotalSeconds - exposure);
            }

            if (candidates.All(x => x.Row.Saved >= x.Row.Count)) {
                reason = "LblSkyFlatComplete";
            }

            token.ThrowIfCancellationRequested();
            return Summary(reason, candidates.Select(x => x.Row));
        }

        private SkyFlatCandidate MakeCandidate(SkyFlatFilter row, CameraInfo device, ObserverInfo site, SkyFlatSessionOptions options) {
            if (row.Gain >= 0 && (!device.CanSetGain || (device.Gains?.Count > 0
                    ? !device.Gains.Contains(row.Gain) : row.Gain < device.GainMin || row.Gain > device.GainMax))
                || row.Offset >= 0 && (!device.CanSetOffset || row.Offset < device.OffsetMin || row.Offset > device.OffsetMax)
                || row.ReadoutMode >= 0 && row.ReadoutMode >= (device.ReadoutModes?.Count() ?? 0)
                || device.BinningModes?.Count > 0 && !device.BinningModes.Any(b => b.X == row.BinX && b.Y == row.BinY)) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatInvalidSession"]);
            }

            return new SkyFlatCandidate(row, ResolveFilter(row), device, wheel.GetInfo().DeviceId, site, options);
        }

        private void CheckEquipment(SkyFlatCandidate candidate, SkyFlatPointing pointing, CancellationToken token) {
            pointing.CheckSafety(token);
            if (!camera.GetInfo().Connected || camera.GetInfo().DeviceId != candidate.Camera) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatEquipmentChanged"]);
            }

            if (candidate.Filter == null && wheel.GetInfo().Connected || candidate.Filter != null && (!wheel.GetInfo().Connected || wheel.GetInfo().DeviceId != candidate.Wheel
                || IsOpaque(candidate.Row) || ResolveFilter(candidate.Row)?.Position != candidate.Position)) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatFilterUnavailable"]);
            }
        }

        internal static string FilterName(SkyFlatFilter row) => string.IsNullOrEmpty(row.Name) ? Loc.Instance["LblNoFilter"] : row.Name;

        private static string Summary(string reason, IEnumerable<SkyFlatFilter> rows) =>
            Loc.Instance[reason] + " — " + string.Join(", ", rows.Select(x => $"{FilterName(x)} {x.Saved}/{x.Count}"));

        internal IEnumerable<SkyFlatForecast> Forecast(SkyFlatSessionOptions options, IEnumerable<SkyFlatFilter> rows) {
            var site = Site(Profile);
            var history = Training(Profile).Observations;
            var device = camera.GetInfo();
            if (!device.Connected || !OptionsValid(options)) {
                yield break;
            }

            double Sun(DateTime t) => Altitude(t, site);
            var now = Now;
            TwilightFlatWindow WindowAt(DateTime t) => TwilightFlatWindow.Find(t, options.Dawn, options.LowerSunAltitude, options.UpperSunAltitude, Sun);
            var window = WindowAt(now.AddHours(-18));
            if (window == null || window.EndUtc < now) {
                window = WindowAt(now);
            }

            foreach (var row in rows.Where(x => x.IsValid && !IsOpaque(x))) {
                var candidate = MakeCandidate(row, device, site, options);
                var matches = candidate.Matches(history).ToArray();
                candidate.UpdatePrediction(matches, Guid.Empty);
                var model = candidate.Prediction;
                var limits = matches.Where(x => x.Minimum == candidate.Minimum && x.Maximum == candidate.Maximum && x.Tolerance == row.Tolerance).ToArray();
                (string Text, DateTime? Utc) Edge(bool opening) {
                    var bound = SkyFlatPrediction.ObservedEdge(limits, opening);
                    var altitude = bound.HasValue ? (bound.Value.Low + bound.Value.High) / 2
                        : model?.AltitudeAt(opening == options.Dawn ? candidate.Maximum : candidate.Minimum) ?? double.NaN;
                    var time = window?.Crossing(altitude, Sun);
                    if (!double.IsFinite(altitude)) {
                        return (Loc.Instance["LblFlatDeviceUnknown"], null);
                    }

                    var band = bound.HasValue ? $"{bound.Value.Low:F1}° … {bound.Value.High:F1}°" : $"{altitude:F1}°";
                    return (time.HasValue ? $"{time.Value.ToLocalTime():t} ({band})" : band, time);
                }

                var opening = Edge(true);
                var closing = Edge(false);
                DateTime at = new[] { now, window?.StartUtc ?? now, opening.Utc ?? now }.Max();
                yield return new SkyFlatForecast(row.FilterId, FilterName(row), opening.Text, closing.Text,
                    model == null || window == null ? null : candidate.Exposure(Sun(at)),
                    matches.Select(x => x.StartUtc.AddHours(site.Longitude / 15 - 12).Date).Distinct().Count(),
                    matches.OrderByDescending(x => x.StartUtc).FirstOrDefault()?.Note,
                    Loc.Instance[model != null ? "LblSkyFlatMeasured" : candidate.Filter?.FilterType != null ? "LblSkyFlatHistoryHint" : "LblFlatDeviceUnknown"],
                    window, opening.Utc, closing.Utc);
            }
        }
    }

    public sealed record SkyFlatForecast(Guid FilterId, string Filter, string Opening, string Closing, double? Exposure, int Nights, string Note, string Basis,
        TwilightFlatWindow Window, DateTime? OpeningUtc, DateTime? ClosingUtc);

    public sealed class SkyFlatRun {
        // Retain parking across live retries only. Loading saved progress must never start motion.
        internal bool ParkPending { get; set; }

        public Guid Id { get; set; } = Guid.NewGuid();
        public Guid? ProfileId { get; set; }
        public string Camera { get; set; }
        public string Wheel { get; set; }
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public double Elevation { get; set; }
        public DateTime? ArmedUtc { get; set; }
        public TwilightFlatWindow Window { get; set; }
    }
}
