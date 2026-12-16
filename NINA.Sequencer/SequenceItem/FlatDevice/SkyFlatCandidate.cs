using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Profile;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    internal sealed class SkyFlatCandidate {
        // Earlier twilights used besides the current one. The sky, the optics and the setup drift over weeks,
        // and the current twilight takes over as soon as it has readings.
        public const int RecentTwilights = 5;

        private readonly double quantum;
        private readonly bool dawn;
        private readonly SkyFlatFilter progressRow;
        private readonly bool automaticPointing;
        private readonly double pointingAltitude;
        private double? nextProbe;
        private double nextProbeAltitude;
        private int adverseReadings;

        public SkyFlatCandidate(SkyFlatFilter row, FilterInfo filter, CameraInfo camera, string wheel, ObserverInfo site, SkyFlatSessionOptions options) {
            progressRow = row;
            CloudCheck = new SkyFlatCloudCheck(options.CloudThresholdPercent);
            Row = row.Copy();
            Row.Saved = row.Saved;
            Position = filter?.Position;
            Wheel = filter == null ? null : wheel;
            automaticPointing = options.AutomaticPointing;
            pointingAltitude = options.PointingAltitude;
            Filter = filter;
            dawn = options.Dawn;
            Camera = camera.DeviceId;
            Gain = row.Gain < 0 ? camera.DefaultGain : row.Gain;
            Offset = row.Offset < 0 ? camera.DefaultOffset : row.Offset;
            ReadoutMode = row.ReadoutMode < 0 ? camera.ReadoutModeForNormalImages : row.ReadoutMode;
            Site = site;
            quantum = double.IsFinite(camera.ExposureResolution) && camera.ExposureResolution > 0 ? camera.ExposureResolution : 0;
            var minimum = Math.Max(Math.Max(0.000001, row.Minimum), camera.ExposureMin);
            var maximum = camera.ExposureMax > 0 ? Math.Min(row.Maximum, camera.ExposureMax) : row.Maximum;
            Minimum = quantum > 0 ? Math.Ceiling(minimum / quantum - 1e-10) * quantum : minimum;
            Maximum = quantum > 0 ? Math.Floor(maximum / quantum + 1e-10) * quantum : maximum;
            if (!(Maximum >= Minimum && Minimum > 0)) {
                throw new SequenceEntityFailedException(Loc.Instance["Lbl_SequenceItem_FlatDevice_SkyFlat_Validation_InputRangeInvalid"]);
            }
        }

        public SkyFlatCloudCheck CloudCheck { get; }

        public SkyFlatFilter Row { get; }
        public FilterInfo Filter { get; }
        public ObserverInfo Site { get; }
        public string Camera { get; }
        public string Wheel { get; }
        public short? Position { get; }
        public short ReadoutMode { get; }
        public int Gain { get; }
        public int Offset { get; }
        public double Minimum { get; }
        public double Maximum { get; }
        public SkyFlatPrediction Prediction { get; private set; }
        public DateTime ProbeAfter { get; private set; }
        public bool Exhausted => adverseReadings >= 2;
        public bool HasMetered { get; private set; }

        /// <summary>When this session last read the filter, or null before its first reading.</summary>
        public DateTime? LastMeasuredUtc { get; private set; }

        public IEnumerable<SkyFlatObservation> Matches(IEnumerable<SkyFlatObservation> observations) {
            return observations.Where(x => x.FilterId == Row.FilterId && x.Camera == Camera && x.Dawn == dawn
                && x.Wheel == Wheel && x.AutomaticPointing == automaticPointing && (!automaticPointing || x.NominalAltitude == pointingAltitude)
                && x.Gain == Gain && x.Offset == Offset && x.ReadoutMode == ReadoutMode
                && x.BinX == Row.BinX && x.BinY == Row.BinY && x.Target == Row.Target
                && x.Latitude == Site.Latitude && x.Longitude == Site.Longitude && x.Elevation == Site.Elevation);
        }

        /// <summary>Matching readings from the current session and the most recent earlier twilights.</summary>
        public SkyFlatObservation[] History(IEnumerable<SkyFlatObservation> observations, Guid session) {
            return Recent(Matches(observations), session);
        }

        private static SkyFlatObservation[] Recent(IEnumerable<SkyFlatObservation> observations, Guid session) {
            var all = observations.ToArray();
            var kept = all.Where(x => x.SessionId != session).GroupBy(x => x.SessionId)
                .OrderByDescending(x => x.Max(y => y.StartUtc)).Take(RecentTwilights).Select(x => x.Key)
                .Append(session).ToHashSet();
            return all.Where(x => kept.Contains(x.SessionId)).ToArray();
        }

        // The pedestal belongs to the camera settings, so readings through every filter can measure it.
        private IEnumerable<SkyFlatObservation> SameCamera(IEnumerable<SkyFlatObservation> observations) {
            return observations.Where(x => x.Camera == Camera && x.Gain == Gain && x.Offset == Offset
                && x.ReadoutMode == ReadoutMode && x.BinX == Row.BinX && x.BinY == Row.BinY);
        }

        // How fast the sky changes depends on the twilight and the pointing, not on the filter, so readings through
        // every filter with the same camera settings measure it. The camera settings keep the pedestal shared.
        private IEnumerable<SkyFlatObservation> Twilight(IEnumerable<SkyFlatObservation> observations) {
            return SameCamera(observations).Where(x => x.Dawn == dawn
                && x.AutomaticPointing == automaticPointing && (!automaticPointing || x.NominalAltitude == pointingAltitude)
                && x.Latitude == Site.Latitude && x.Longitude == Site.Longitude && x.Elevation == Site.Elevation);
        }

        /// <summary>Estimated bias pedestal as a fraction of full scale. Only the signal above it scales with exposure.</summary>
        public double Pedestal { get; private set; }

        public void UpdatePrediction(SkyFlatObservation[] observations, Guid session) {
            var matches = History(observations, session);
            var twilight = Recent(Twilight(observations), session);
            var slope = SkyFlatPrediction.Fit(matches, session, 0, twilight)?.Slope ?? SkyFlatPrediction.PublishedSlope;
            Pedestal = Math.Min(SkyFlatPrediction.EstimatePedestal(SameCamera(observations), slope), Row.Target / 2);
            Prediction = SkyFlatPrediction.Fit(matches, session, Pedestal, twilight);
        }

        /// <summary>
        /// Exposure for a shutter opening at <paramref name="start"/>. The twilight changes while the shutter
        /// is open, so the measured mean follows the sky near mid-exposure (Tyson &amp; Gal 1993, AJ 105, 1206).
        /// Evaluate the estimate there, which depends on the exposure itself.
        /// </summary>
        public double Exposure(DateTime start, Func<DateTime, double> sun) {
            double exposure = Exposure(sun(start));
            for (int i = 0; i < 4; i++) {
                exposure = Exposure(sun(start.AddSeconds(exposure / 2)));
            }

            return exposure;
        }

        public double Exposure(double altitude) {
            double t = nextProbe.HasValue
                ? nextProbe.Value * ProbeTrend(altitude)
                : Prediction?.At(altitude) ?? (dawn ? Maximum : Minimum);
            if (!double.IsFinite(t)) {
                t = (Minimum + Maximum) / 2;
            }

            double bounded = Math.Clamp(t, Minimum, Maximum);
            return quantum > 0 ? Math.Clamp(Math.Round(bounded / quantum) * quantum, Minimum, Maximum) : bounded;
        }

        // A correction from a rejected reading applies to the sky at the middle of that reading. Carry it to
        // the middle of the next exposure along the fitted twilight slope so metering does not lag a changing sky.
        private double ProbeTrend(double altitude) {
            return Math.Exp(Prediction?.Change(nextProbeAltitude, altitude) ?? SkyFlatPrediction.PublishedSlope * (altitude - nextProbeAltitude));
        }

        public bool InRange(double altitude) {
            var estimate = Prediction?.At(altitude);
            return estimate >= Minimum && estimate <= Maximum;
        }

        public void CreditSavedFrame() {
            Row.Saved++;
            progressRow.Saved = Row.Saved;
        }

        public int InitialOrder => Filter?.FilterType switch {
            FilterType.Narrowband => dawn ? 2 : 0,
            FilterType.Broadband => 1,
            FilterType.Luminance => dawn ? 0 : 2,
            _ => 1
        };

        // Relative transmission from the profile's type hint. Unclassified filters are never compared.
        private int? Throughput => Filter?.FilterType switch {
            FilterType.Narrowband => 0,
            FilterType.Broadband => 1,
            FilterType.Luminance => 2,
            _ => null
        };

        /// <summary>
        /// Whether a probe of another filter at its exposure limit shows that this filter cannot reach its
        /// acceptance range now. A filter of a higher type passes more light, so it is at least as bright at
        /// the same exposure, and a filter of a lower type is at least as dim. Filters of the same type can
        /// differ in throughput and are not compared. Camera settings must match.
        /// </summary>
        public bool IsInfeasibleAfter(SkyFlatCandidate probed, SkyFlatObservation sample) {
            if (ReferenceEquals(probed, this) || Row.Saved >= Row.Count || Throughput is not int own || probed.Throughput is not int other
                || Camera != probed.Camera || Gain != probed.Gain || Offset != probed.Offset || ReadoutMode != probed.ReadoutMode
                || Row.BinX != probed.Row.BinX || Row.BinY != probed.Row.BinY) {
                return false;
            }

            if (sample.Outcome == SkyFlatOutcome.TooBright && sample.Exposure <= probed.Minimum) {
                return own > other && Minimum >= sample.Exposure
                    && Row.Target * (1 + Row.Tolerance) <= probed.Row.Target * (1 + probed.Row.Tolerance);
            }

            if (sample.Outcome == SkyFlatOutcome.TooDim && sample.Exposure >= probed.Maximum) {
                return own < other && Maximum <= sample.Exposure
                    && Row.Target * (1 - Row.Tolerance) >= probed.Row.Target * (1 - probed.Row.Tolerance);
            }

            return false;
        }

        /// <summary>Wait with the probed filter. The inference counts as metering for ordering.</summary>
        public void DeferWith(SkyFlatCandidate probed) {
            HasMetered = true;
            DeferUntil(probed.ProbeAfter);
        }

        public double Slack(double altitude, double rate, double overhead, double switchTime, TimeSpan remaining) {
            return Urgency(altitude, rate, overhead, switchTime, remaining).Slack;
        }

        /// <summary>
        /// Seconds to spare before the filter's closing edge after its remaining frames. When the edge lies beyond
        /// the window, <c>Capped</c> is true: the window end limits the filter, and the slack only measures its remaining work.
        /// </summary>
        public (double Slack, bool Capped) Urgency(double altitude, double rate, double overhead, double switchTime, TimeSpan remaining) {
            double seconds = remaining.TotalSeconds;
            bool capped = true;
            double edge = Prediction?.AltitudeAt(dawn ? Minimum : Maximum) ?? double.NaN;
            if (double.IsFinite(edge) && Math.Abs(rate) > 1e-9) {
                double toEdge = (edge - altitude) / rate;
                capped = toEdge >= seconds;
                seconds = Math.Clamp(toEdge, 0, seconds);
            }

            return (seconds - (Row.Count - Row.Saved) * (Exposure(altitude) + overhead) + switchTime, capped);
        }

        /// <summary>
        /// Seconds until a filter outside its exposure range is expected to reach it: at dawn when the estimate falls to the
        /// maximum, and at dusk when it rises to the minimum. A filter already past its range never reopens in this twilight.
        /// </summary>
        public double SecondsToOpen(double altitude, double rate) {
            double needed = Prediction?.At(altitude) ?? double.NaN;
            if (!double.IsFinite(needed) || Math.Abs(rate) <= 1e-9 || (dawn ? needed <= Maximum : needed >= Minimum)) {
                return double.PositiveInfinity;
            }

            double seconds = (Prediction.AltitudeAt(dawn ? Maximum : Minimum) - altitude) / rate;
            return double.IsFinite(seconds) ? Math.Max(0, seconds) : double.PositiveInfinity;
        }

        public void DeferUntil(DateTime time) {
            if (time > ProbeAfter) {
                ProbeAfter = time;
            }
        }

        public void Measured(SkyFlatObservation sample, DateTime now) {
            HasMetered = true;
            LastMeasuredUtc = now;
            bool bright = sample.Outcome == SkyFlatOutcome.TooBright;
            bool atLimit = bright ? sample.Exposure <= Minimum : sample.Exposure >= Maximum;
            if (sample.Outcome == SkyFlatOutcome.Accepted) {
                adverseReadings = 0;
                nextProbe = null;
                ProbeAfter = now;
                return;
            }

            var fullScale = Math.Pow(2, sample.BitDepth) - 1;
            var pedestal = Pedestal * fullScale;
            var target = Row.Target * fullScale;
            nextProbeAltitude = sample.SolarAltitude;
            // Exposure clamps only after carrying the correction to the next exposure. A dawn reading that needs
            // more than the maximum, or a dusk reading that needs less than the minimum, can be in range by then.
            nextProbe = sample.Exposure * (target - pedestal) / Math.Max(1, sample.Mean - pedestal);
            if (quantum > 0 && Exposure(sample.SolarAltitude) == sample.Exposure && !atLimit) {
                nextProbe = Math.Clamp(sample.Exposure + (bright ? -quantum : quantum), Minimum, Maximum);
            }

            adverseReadings = atLimit && bright == dawn ? adverseReadings + 1 : 0;
            ProbeAfter = atLimit ? now.AddSeconds(15) : now;
        }
    }
}
