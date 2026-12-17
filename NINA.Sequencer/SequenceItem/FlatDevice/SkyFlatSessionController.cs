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

        // Husser et al. 2022 (pyobs, section 3.3.2) start test exposures when the estimate reaches half the
        // minimum exposure at dusk. Dawn swaps the limits and comparisons, which gives twice the maximum.
        // The margin covers a twilight brighter or dimmer than the training predicts.
        private const double ProbeLead = 2;

        // A filter whose estimate stays beyond the probe lead for the whole window is read again this often,
        // so that a forecast that is wrong tonight can still correct itself.
        private static readonly TimeSpan ReprobeInterval = TimeSpan.FromMinutes(5);

        // Frames of the filter in place that another filter's urgency must exceed before switching.
        private const int SwitchHysteresisFrames = 3;

        internal TimeProvider Clock { get; init; } = TimeProvider.System;
        internal Func<DateTime, ObserverInfo, double> Altitude { get; init; } = AstroUtil.GetSunAltitude;
        internal Func<CancellationToken, bool> ConfirmOpenShutter { get; init; } = token =>
            MyMessageBox.Show(Loc.Instance["LblSkyFlatConfirmOpenShutter"], Loc.Instance["LblSkyFlatSession"],
                MessageBoxButton.YesNo, MessageBoxResult.No, token) == MessageBoxResult.Yes;

        private DateTime Now => Clock.GetUtcNow().UtcDateTime;
        internal IProfile Profile => profiles.ActiveProfile;

        internal static SkyFlatSettings Training(IProfile profile) =>
            (profile.FlatWizardSettings as IHasSkyFlatSettings)?.SkyFlats ?? throw new InvalidOperationException(Loc.Instance["LblSkyFlatProfileUnavailable"]);

        internal static ObserverInfo Site(IProfile profile) => new() {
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

            if (options.CloudThresholdPercent is not (>= 0 and <= 100)) {
                return Loc.Instance["LblSkyFlatInvalidCloudThreshold"];
            }

            if (options.DitherStrategy == SkyFlatDitherStrategy.EveryNSavedFrames && options.DitherInterval < 1) {
                return Loc.Instance["LblSkyFlatInvalidDitherInterval"];
            }

            if (options.DitherStrategy == SkyFlatDitherStrategy.Automatic
                && options.DitherBelowSunAltitude is not (>= -90 and <= 90)) {
                return Loc.Instance["LblSkyFlatInvalidDitherAltitude"];
            }

            if (!OptionsValid(options) || !Enum.IsDefined(options.DitherStrategy) || rows.Any(x => !x.IsValid)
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

            bool mayDither = SkyFlatPointing.MayDither(options);
            if (options.AutomaticPointing || mayDither || options.ParkAfterSession) {
                var mount = telescope.GetInfo();
                if (!mount.Connected) {
                    return Loc.Instance["LblTelescopeNotConnected"];
                }

                bool canUnpark = options.AutomaticPointing && options.UnparkBeforeSlew;
                if (mount.AtPark && !canUnpark && (options.AutomaticPointing || mayDither)) {
                    return Loc.Instance["LblSkyFlatMountUnavailable"];
                }

                if (mayDither && !mount.CanPulseGuide) {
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
            bool isLastAttempt = true, ISkyFlatMonitor monitor = null) {
            var requestedProfile = Profile;
            var armed = Now;
            var snapshot = options.Copy();
            var source = Loc.Instance["LblSkyFlatSession"];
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
            bool needsMount = snapshot.AutomaticPointing || SkyFlatPointing.MayDither(snapshot) || snapshot.ParkAfterSession;
            string summary = null;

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
                try {
                    string issue = Validate(snapshot, rows);
                    if (issue != null) {
                        throw new SequenceEntityFailedException(issue);
                    }

                    var strategy = snapshot.DitherStrategy switch {
                        SkyFlatDitherStrategy.EveryNSavedFrames => $"every {snapshot.DitherInterval} saved frames",
                        SkyFlatDitherStrategy.Automatic => $"automatic below {snapshot.DitherBelowSunAltitude}°",
                        _ => snapshot.DitherStrategy.ToString()
                    };

                    Logger.Info($"Sky flat session {run.Id} starting. Twilight={(snapshot.Dawn ? "Dawn" : "Dusk")}, " +
                        $"Sun altitude={snapshot.LowerSunAltitude}° to {snapshot.UpperSunAltitude}°, " +
                        $"dither={strategy}, cloud threshold={snapshot.CloudThresholdPercent}%, filters={Counts(rows)}");
                    summary = await Acquire(snapshot, rows, run, armed, targetName, note, metadata, source, progress,
                        waitWhilePaused, preview ?? imaging, pointing, monitor, active.Token);
                } finally {
                    await FinishAttempt(pointing, summary != null);
                }

                if (rows.Any(row => row.Saved < row.Count)) {
                    Logger.Warning($"Sky flat session {run.Id}: {summary}");
                } else {
                    Logger.Info($"Sky flat session {run.Id}: {summary}");
                }

                return summary;
            } catch (OperationCanceledException) when (!token.IsCancellationRequested && active.IsCancellationRequested) {
                Logger.Warning($"Sky flat session {run.Id}: {Loc.Instance["LblSkyFlatEquipmentChanged"]} {summary ?? Counts(rows)}");
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatEquipmentChanged"]);
            } catch (OperationCanceledException) {
                Logger.Info($"Sky flat session {run.Id} cancelled. {summary ?? Counts(rows)}");
                throw;
            } catch (Exception ex) {
                Logger.Error($"Sky flat session {run.Id} failed. {summary ?? Counts(rows)}", ex);
                throw;
            } finally {
                profiles.ProfileChanged -= Changed;
                profiles.LocationChanged -= Changed;
                camera.Disconnected -= CaptureDisconnected;
                wheel.Disconnected -= CaptureDisconnected;
                telescope.Disconnected -= Disconnected;
                dome.Disconnected -= Disconnected;
                safety.Disconnected -= Disconnected;
                safety.IsSafeChanged -= SafetyChanged;

                try {
                    progress?.Report(new ApplicationStatus { Source = source });
                } finally {
                    ownership.Release();
                }
            }
        }

        private async Task<string> Acquire(SkyFlatSessionOptions options, IReadOnlyList<SkyFlatFilter> rows, SkyFlatRun run, DateTime armed,
            string targetName, string note, Action<ImageMetaData> metadata, string source, IProgress<ApplicationStatus> progress,
            Func<CancellationToken, Task> waitWhilePaused, IImagingMediator preview, SkyFlatPointing pointing,
            ISkyFlatMonitor monitor, CancellationToken token) {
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
            token.ThrowIfCancellationRequested();
            if (window == null) {
                return Summary(Loc.Instance["LblSkyFlatNoWindow"], rows);
            }

            Logger.Info($"Sky flat session {run.Id} window from {window.StartUtc:O} to {window.EndUtc:O}");
            foreach (var candidate in candidates) {
                candidate.UpdatePrediction(training.Observations, run.Id);
            }

            // Use the armed occurrence and site even when the wizard starts partway through twilight.
            SkyFlatForecast Estimate(SkyFlatCandidate candidate) =>
                ForecastFor(candidate, candidate.History(training.Observations, run.Id), window, Sun, Now, options.Dawn);

            monitor?.Start(window, Sun, candidates.Select(Estimate).ToArray());

            var probeStart = candidates.Select(c => window.Crossing(
                    c.Prediction?.AltitudeAt(options.Dawn ? c.Maximum * ProbeLead : c.Minimum / ProbeLead) ?? double.NaN, Sun)
                ?? window.StartUtc).Min();
            double preparationSeconds = Math.Max(30, profile.TelescopeSettings.SettleTime);
            probeStart = probeStart.AddSeconds(-preparationSeconds);
            var first = true;
            long saved = candidates.Sum(c => (long)c.Row.Saved);
            long requested = candidates.Sum(c => (long)c.Row.Count);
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
                    break;
                }

                var earliest = first ? window.StartUtc.AddSeconds(-preparationSeconds) : window.StartUtc;
                var gates = pending.ToDictionary(c => c, c => ProbeGate(c, now, window, Sun, options.Dawn));
                var next = new[] { earliest, probeStart, gates.Values.Min() }.Max();
                if (next > now) {
                    monitor?.Select(null);
                    progress?.Report(new ApplicationStatus { Source = source, Status = Label("LblSkyFlatWaiting", next.ToLocalTime()) });
                    // Timers count whole milliseconds. A shorter wait for a forecast time between ticks would
                    // return at once and spin without the clock reaching it.
                    var wait = Math.Min(30000, (new[] { next, window.EndUtc }.Min() - now).TotalMilliseconds);
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait)), Clock, token);
                    continue;
                }

                var ready = pending.Where(c => gates[c] <= now);
                var altitude = Sun(now);
                var rate = (Sun(now.AddSeconds(30)) - altitude) / 30;
                var current = wheel.GetInfo().SelectedFilter?.Position;
                var selected = options.AutomaticOrder
                    ? Choose(ready, current, altitude, rate, overhead, switchTime, window.EndUtc - now)
                    : ready.First();
                CheckEquipment(selected, pointing, token);

                monitor?.Select(selected.Row.FilterId);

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
                    string switching = Label("LblSkyFlatSwitching", FilterName(selected.Row), Loc.Instance[basis]);
                    Logger.Info($"Sky flat session {run.Id}: {switching}");
                    progress?.Report(new ApplicationStatus { Source = source, Status = switching });
                    var changed = await wheel.ChangeFilter(selected.Filter, token, progress);
                    if (changed?.Position != selected.Filter.Position) {
                        throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatFilterUnavailable"]);
                    }

                    switchTime = (Now - now).TotalSeconds;
                }

                // A filter change or pause can cross the automatic threshold after a save.
                var prepareTime = Now;
                if (prepareTime >= window.EndUtc) {
                    break;
                }

                bool dither = run.DitherPending && SkyFlatPointing.MayDither(options)
                    && (options.DitherStrategy != SkyFlatDitherStrategy.Automatic
                        || Sun(prepareTime) < options.DitherBelowSunAltitude);
                await pointing.Prepare(options, site, prepareTime, first, dither, source, progress, token);
                first = false;
                run.DitherPending = false;

                CheckEquipment(selected, pointing, token);
                pointing.CheckEnclosure();
                if (selected.Filter != null && wheel.GetInfo().SelectedFilter?.Position != selected.Position) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatFilterUnavailable"]);
                }

                var start = Now;
                if (start < window.StartUtc) {
                    continue;
                }

                double exposure = selected.Exposure(start, Sun);
                if (exposure > (window.EndUtc - start).TotalSeconds) {
                    selected.DeferUntil(window.EndUtc);
                    continue;
                }

                void ReportProgress(double seconds) {
                    progress?.Report(new ApplicationStatus {
                        Source = source,
                        Status = Label("LblSkyFlatMetering", FilterName(selected.Row), seconds, selected.Row.Saved, selected.Row.Count),
                        Progress = selected.Row.Saved,
                        MaxProgress = selected.Row.Count,
                        ProgressType = ApplicationStatus.StatusProgressType.ValueOfMaxValue
                    });
                }

                ReportProgress(exposure);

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
                    Logger.Error($"Sky flat session {run.Id}: invalid measurement for {FilterName(selected.Row)}, " +
                        $"exposure={exposure} s, mean={frame.Mean} ADU, bit depth={bits}");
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
                    string.IsNullOrEmpty(info.Camera.ReadoutModeName) ? selected.ReadoutMode : info.Camera.ReadoutModeIndex, shutter,
                    Sun(shutter.AddSeconds(actualExposure / 2)), mount.Altitude, mount.Azimuth,
                    actualExposure, selected.Minimum, selected.Maximum, selected.Row.Target, frame.Mean, bits, outcome, note,
                    selected.Wheel, options.AutomaticPointing, options.PointingAltitude, selected.Row.Tolerance);

                var cloudChange = selected.CloudCheck.SuspectChangePercent(sample, selected.Prediction, selected.Pedestal);
                LogMeasurement(sample, selected.Row, cloudChange);

                if (cloudChange.HasValue) {
                    monitor?.Record(sample, cloudChange, null);
                    await frame.Prepared;
                    continue;
                }

                if (outcome == SkyFlatOutcome.Accepted) {
                    metadata?.Invoke(info);
                    await ((IConfirmedImageSave)saving).SaveAndWait(frame.Data, frame.Prepared, progress, token);
                    selected.CreditSavedFrame();

                    saved++;
                    run.DitherPending = saved < requested && SkyFlatPointing.MayDither(options)
                        && (options.DitherStrategy != SkyFlatDitherStrategy.EveryNSavedFrames
                            || saved % options.DitherInterval == 0);
                    ReportProgress(actualExposure);
                } else {
                    await frame.Prepared;
                }

                training.Record(sample);
                // Refresh the fit and pedestal first so the metering correction uses this reading.
                selected.UpdatePrediction(training.Observations, run.Id);
                selected.Measured(sample, Now);
                foreach (var other in candidates.Where(c => c.IsInfeasibleAfter(selected, sample))) {
                    other.DeferWith(selected);
                    Logger.Info($"Sky flat session {run.Id}: deferring {FilterName(other.Row)} until {other.ProbeAfter:O} " +
                        $"because {FilterName(selected.Row)} passes {(sample.Outcome == SkyFlatOutcome.TooBright ? "less" : "more")} light " +
                        $"and was {sample.Outcome} at its exposure limit");
                }

                monitor?.Record(sample, null, Estimate(selected));
                overhead = Math.Max(0, (Now - now).TotalSeconds - exposure);
            }

            token.ThrowIfCancellationRequested();
            string reason;
            if (candidates.All(x => x.Row.Saved >= x.Row.Count)) {
                reason = Loc.Instance["LblSkyFlatComplete"];
            } else if (candidates.All(x => x.Row.Saved >= x.Row.Count || x.Exhausted)) {
                reason = Loc.Instance["LblSkyFlatExhausted"];
            } else {
                reason = WindowEndReason(options, Sun(window.EndUtc));
            }

            return Summary(reason, candidates.Select(x => x.Row));
        }

        /// <summary>
        /// The earliest time to read a filter. A filter with an estimate is read only once the estimate comes within the
        /// probe lead of its limit, as the session start does (Husser et al. 2022, section 3.3.2). Probing it sooner spends
        /// long exposures at the limit while filters that can succeed wait, which is how 30 s narrowband probes filled
        /// the gaps between luminance probes on the Krypton dawn of 2026-12-16.
        /// </summary>
        internal static DateTime ProbeGate(SkyFlatCandidate candidate, DateTime now, TwilightFlatWindow window,
            Func<DateTime, double> sun, bool dawn) {
            var after = candidate.ProbeAfter;
            var prediction = candidate.Prediction;
            if (prediction == null) {
                return after;
            }

            double lead = dawn ? candidate.Maximum * ProbeLead : candidate.Minimum / ProbeLead;
            double needed = prediction.At(sun(now));
            bool waiting = dawn ? needed > lead : needed < lead;
            if (!double.IsFinite(needed) || !waiting) {
                return after;
            }

            var crossing = window.Crossing(prediction.AltitudeAt(lead), sun);
            if (crossing.HasValue) {
                return new[] { after, crossing.Value }.Max();
            }

            // The estimate does not reach the lead within the window.
            return candidate.LastMeasuredUtc is DateTime last ? new[] { after, last + ReprobeInterval }.Max() : after;
        }

        private sealed record Rank(SkyFlatCandidate Candidate, int Index, bool Here, bool Probe, bool InRange, double Opening,
            double Slack, bool Capped);

        /// <summary>
        /// Chooses the next filter for automatic ordering.
        /// <list type="number">
        /// <item>Filters with neither a measurement nor a history are probed first, in the order their type hints suggest.</item>
        /// <item>Filters in their exposure range come before filters outside it.</item>
        /// <item>Filters outside their range go in the order they are expected to open.</item>
        /// <item>In range, filters whose closing edge falls inside the window go first, least slack first. A filter whose edge
        /// lies beyond the window has no deadline inside it, and its slack only measures its remaining work, which would put
        /// long narrowband exposures ahead of everything else. Those filters follow the type order instead.</item>
        /// <item>The filter in place stays while another is more urgent by less than a few of its own frames, so that
        /// filters with similar slack do not alternate.</item>
        /// </list>
        /// </summary>
        internal static SkyFlatCandidate Choose(IEnumerable<SkyFlatCandidate> ready, short? current, double altitude, double rate,
            double overhead, double switchTime, TimeSpan remaining) {
            var ranked = ready.Select((c, index) => {
                bool here = c.Filter != null && c.Filter.Position == current;
                bool inRange = c.Prediction != null && c.InRange(altitude);
                var urgency = c.Urgency(altitude, rate, overhead, here ? 0 : switchTime, remaining);
                double opening = c.Prediction != null && !inRange ? c.SecondsToOpen(altitude, rate) : 0;
                return new Rank(c, index, here, c.Prediction == null && !c.HasMetered, inRange, opening, urgency.Slack, urgency.Capped);
            }).OrderBy(r => r.Probe ? 0 : 1)
                .ThenBy(r => r.Candidate.Prediction == null ? r.Candidate.InitialOrder : 0)
                .ThenBy(r => r.Candidate.Prediction != null && !r.InRange ? 1 : 0)
                .ThenBy(r => r.Opening)
                .ThenBy(r => r.InRange && r.Capped ? 1 : 0)
                .ThenBy(r => r.InRange && r.Capped ? r.Candidate.InitialOrder : 0)
                .ThenBy(r => r.InRange && !r.Capped ? r.Slack : 0)
                .ThenBy(r => r.Here ? 0 : 1)
                .ThenBy(r => r.Index)
                .ToArray();

            var best = ranked[0];
            var stay = ranked.FirstOrDefault(r => r.Here);
            if (stay == null || ReferenceEquals(stay, best) || !best.InRange || !stay.InRange || best.Capped || stay.Capped) {
                return best.Candidate;
            }

            double hysteresis = SwitchHysteresisFrames * (stay.Candidate.Exposure(altitude) + overhead) + switchTime;
            return stay.Slack - best.Slack < hysteresis ? stay.Candidate : best.Candidate;
        }

        private static void LogMeasurement(SkyFlatObservation sample, SkyFlatFilter row, double? cloudChange) {
            var target = HistogramMath.HistogramMeanAndCameraBitDepthToAdu(sample.Target, sample.BitDepth);
            var low = HistogramMath.GetLowerToleranceAduFromAdu(target, sample.Tolerance);
            var high = HistogramMath.GetUpperToleranceAduFromAdu(target, sample.Tolerance);
            string decision = sample.Outcome == SkyFlatOutcome.Accepted ? "Accepted" : $"Rejected ({sample.Outcome})";
            if (cloudChange.HasValue) {
                decision = $"Rejected (possible cloud, brightness change {cloudChange:+0.0;-0.0;0}%, rechecking)";
            }

            Logger.Info($"Sky flat session {sample.SessionId}: filter={sample.FilterName}, frame={row.Saved + 1}/{row.Count}, " +
                $"exposure={sample.Exposure:G8} s ({sample.Minimum:G8}–{sample.Maximum:G8} s), Sun altitude={sample.SolarAltitude:F3}°, " +
                $"gain={sample.Gain}, offset={sample.Offset}, binning={sample.BinX}x{sample.BinY}, readout={sample.ReadoutMode}, " +
                $"bit depth={sample.BitDepth}, mean={sample.Mean:F2} ADU, target={target:F2} ADU, " +
                $"tolerance={sample.Tolerance:P1}, range=[{low:F2}, {high:F2}] ADU, {decision}");
        }

        private static string WindowEndReason(SkyFlatSessionOptions options, double endAltitude) {
            if (options.Dawn && endAltitude >= options.UpperSunAltitude) {
                return Label("LblSkyFlatUpperLimitReached", options.UpperSunAltitude);
            }

            if (!options.Dawn && endAltitude <= options.LowerSunAltitude) {
                return Label("LblSkyFlatLowerLimitReached", options.LowerSunAltitude);
            }

            // At high latitudes the Sun can reverse direction before reaching the configured limit.
            return Loc.Instance["LblSkyFlatWindowClosed"];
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

        private static string Counts(IEnumerable<SkyFlatFilter> rows) =>
            string.Join(", ", rows.Select(x => $"{FilterName(x)} {x.Saved}/{x.Count}"));

        private static string Summary(string reason, IEnumerable<SkyFlatFilter> rows) => $"{reason} — {Counts(rows)}";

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
                var matches = candidate.History(history, Guid.Empty);
                candidate.UpdatePrediction([.. history], Guid.Empty);
                yield return ForecastFor(candidate, matches, window, Sun, now, options.Dawn);
            }
        }

        private static SkyFlatForecast ForecastFor(SkyFlatCandidate candidate, SkyFlatObservation[] matches,
            TwilightFlatWindow window, Func<DateTime, double> sun, DateTime now, bool dawn) {
            var row = candidate.Row;
            var model = candidate.Prediction;
            var limits = matches.Where(x => x.Minimum == candidate.Minimum && x.Maximum == candidate.Maximum && x.Tolerance == row.Tolerance).ToArray();

            (string Text, DateTime? Utc, double? Altitude) Edge(bool opening) {
                var bound = SkyFlatPrediction.ObservedEdge(limits, opening);
                var altitude = bound.HasValue ? (bound.Value.Low + bound.Value.High) / 2
                    : model?.AltitudeAt(opening == dawn ? candidate.Maximum : candidate.Minimum) ?? double.NaN;
                if (!double.IsFinite(altitude)) {
                    return (Loc.Instance["LblFlatDeviceUnknown"], null, null);
                }

                var time = window?.Crossing(altitude, sun);
                var band = bound.HasValue ? $"{bound.Value.Low:F1}° … {bound.Value.High:F1}°" : $"{altitude:F1}°";
                return (time.HasValue ? $"{time.Value.ToLocalTime():t} ({band})" : band, time, altitude);
            }

            var opening = Edge(true);
            var closing = Edge(false);
            DateTime at = new[] { now, window?.StartUtc ?? now, opening.Utc ?? now }.Max();
            return new SkyFlatForecast(row.FilterId, FilterName(row), opening.Text, closing.Text,
                model == null || window == null ? null : candidate.Exposure(at, sun),
                matches.Select(x => x.StartUtc.AddHours(candidate.Site.Longitude / 15 - 12).Date).Distinct().Count(),
                matches.MaxBy(x => x.StartUtc)?.Note,
                Loc.Instance[model != null ? "LblSkyFlatMeasured" : candidate.Filter?.FilterType != null ? "LblSkyFlatHistoryHint" : "LblFlatDeviceUnknown"],
                window, opening.Utc, closing.Utc) {
                OpeningAltitude = opening.Altitude,
                ClosingAltitude = closing.Altitude,
                Frames = matches.Length,
                LastObserved = matches.Length == 0 ? null : matches.Max(x => x.StartUtc).ToLocalTime()
            };
        }
    }

    public sealed record SkyFlatForecast(Guid FilterId, string Filter, string Opening, string Closing, double? Exposure, int Nights, string Note, string Basis,
        TwilightFlatWindow Window, DateTime? OpeningUtc, DateTime? ClosingUtc) {
        internal double? OpeningAltitude { get; init; }

        /// <summary>Readings used for this filter, from the current twilight and the most recent earlier ones.</summary>
        public int Frames { get; init; }

        /// <summary>Local time of the latest reading used, or null without any.</summary>
        public DateTime? LastObserved { get; init; }

        internal double? ClosingAltitude { get; init; }
    }

    internal interface ISkyFlatMonitor {
        void Start(TwilightFlatWindow window, Func<DateTime, double> sun, IReadOnlyList<SkyFlatForecast> forecasts);

        void Select(Guid? filterId);

        void Record(SkyFlatObservation sample, double? cloudChange, SkyFlatForecast forecast);
    }

    public sealed class SkyFlatRun {
        // Retain parking across live retries only. Loading saved progress must never start motion.
        internal bool ParkPending { get; set; }

        // Consume once when preparing the next frame, including after a sequencer retry.
        public bool DitherPending { get; set; }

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
