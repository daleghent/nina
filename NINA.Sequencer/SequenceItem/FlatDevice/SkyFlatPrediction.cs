using NINA.Profile;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    internal sealed record SkyFlatPrediction(double SolarAltitude, double Exposure, double Slope) {
        // The steepest log exposure change per degree of solar altitude accepted as twilight.
        private const double SteepestSlope = -5;

        /// <summary>
        /// Log exposure change per degree of solar altitude used until a setup's own twilights give a slope.
        /// The mean of published fits: Wei et al. 2014 (arXiv:1407.8283) eq. 1, 0.415 dex per degree in i',
        /// and Husser et al. 2022 (pyobs, Front. Astron. Space Sci. 9:891486) section 3.3.2, Clear at 1x1, 2x2 and 3x3.
        /// </summary>
        public static readonly double PublishedSlope = -(0.415 * Math.Log(10) + 1.22421 + 0.99118 + 1.14748) / 4;

        // Readings at least this far apart in solar altitude give a slope. Closer pairs mostly measure noise.
        private const double ShortestBaseline = 0.15;

        // A local slope uses readings at most this far apart, centred within the half width of the altitude.
        private const double LongestLocalBaseline = 2;
        private const double LocalHalfWidth = 1;
        private const double ProfileStep = 0.25;

        // Readings of the current filter within this solar altitude of the latest one anchor the estimate.
        private const double AnchorReach = 1;

        // At most this many readings of every filter feed the twilight profile.
        private const int TwilightReadings = 400;

        public static bool IsPlausibleSlope(double slope) => double.IsFinite(slope) && slope >= SteepestSlope && slope < 0;

        /// <summary>
        /// Log exposure change per degree as a function of solar altitude. Without it the prediction follows
        /// <see cref="Slope"/> at every altitude.
        /// </summary>
        internal TwilightProfile Profile { get; init; }

        public double SlopeAt(double altitude) => Profile?.SlopeAt(altitude) ?? Slope;

        /// <summary>Change of log exposure for a fixed signal between two solar altitudes.</summary>
        public double Change(double from, double to) => Profile?.Change(from, to) ?? Slope * (to - from);

        public double At(double altitude) => Exposure * Math.Exp(Change(SolarAltitude, altitude));

        public double AltitudeAt(double exposure) {
            if (Profile != null) {
                return Profile.AltitudeAfter(SolarAltitude, Math.Log(exposure / Exposure));
            }

            return Slope < 0 ? SolarAltitude + Math.Log(exposure / Exposure) / Slope : double.NaN;
        }

        /// <param name="pedestal">Bias pedestal as a fraction of full scale. Only the signal above it scales with exposure.</param>
        /// <param name="twilight">
        /// Readings that measure how fast the sky changes, by default <paramref name="history"/>. The rate is a property of
        /// the twilight rather than of the filter, so readings of every filter through the same camera settings can supply it.
        /// </param>
        public static SkyFlatPrediction Fit(IEnumerable<SkyFlatObservation> history, Guid sessionId, double pedestal = 0,
            IEnumerable<SkyFlatObservation> twilight = null) {
            var points = Linear(history, pedestal).TakeLast(96).ToList();
            if (points.Count == 0) {
                return null;
            }

            var profile = TwilightProfile.Fit(twilight == null ? points : Linear(twilight, pedestal).TakeLast(TwilightReadings).ToList(), sessionId);
            double Change(double from, double to) => profile?.Change(from, to) ?? PublishedSlope * (to - from);

            // Anchor on the latest readings of this session near the current altitude. An older reading far
            // along the twilight depends on the slope between them, which is the least certain part of the fit.
            var last = points[^1];
            var recent = points.Where(x => x.SessionId == sessionId && Math.Abs(x.SolarAltitude - last.SolarAltitude) <= AnchorReach)
                .TakeLast(3).ToArray();
            var anchors = recent.Length > 0 ? recent : points.ToArray();
            var estimates = anchors.Select(x => x.LogTime + Change(x.SolarAltitude, last.SolarAltitude)).Order().ToArray();
            int middle = estimates.Length / 2;
            double estimate = estimates.Length % 2 == 1 ? estimates[middle] : (estimates[middle - 1] + estimates[middle]) / 2;
            return new SkyFlatPrediction(last.SolarAltitude, Math.Exp(estimate), profile?.SlopeAt(last.SolarAltitude) ?? PublishedSlope) {
                Profile = profile
            };
        }

        private static IEnumerable<LinearReading> Linear(IEnumerable<SkyFlatObservation> history, double pedestal) {
            return history.Where(x => x.Mean > 0 && x.BitDepth is > 0 and <= 32 && x.Exposure > 0)
                .Select(x => (Sample: x, Fraction: x.Mean / (Math.Pow(2, x.BitDepth) - 1)))
                .Where(x => x.Fraction is >= 0.05 and <= 0.95 && x.Fraction - pedestal >= 0.02 && x.Sample.Target > pedestal)
                .Select(x => new LinearReading(x.Sample.SessionId, x.Sample.FilterId, x.Sample.SolarAltitude, x.Sample.StartUtc,
                    Math.Log(x.Sample.Exposure * (x.Sample.Target - pedestal) / (x.Fraction - pedestal))))
                .Where(x => double.IsFinite(x.LogTime) && double.IsFinite(x.SolarAltitude))
                .OrderBy(x => x.StartUtc);
        }

        internal readonly record struct LinearReading(Guid SessionId, Guid FilterId, double SolarAltitude, DateTime StartUtc, double LogTime);

        /// <summary>
        /// Twilight slope that varies with solar altitude. The sky brightens fastest well below the horizon and more slowly
        /// once the Sun is up, so one slope from readings at one altitude misjudges exposures several degrees away.
        /// The slope at each altitude is the median of pair slopes centred near it, preferring the current twilight.
        /// </summary>
        internal sealed class TwilightProfile {
            private readonly double[] altitudes;
            private readonly double[] slopes;
            private readonly double[] integrals;

            private TwilightProfile(double[] altitudes, double[] slopes) {
                this.altitudes = altitudes;
                this.slopes = slopes;
                integrals = new double[altitudes.Length];
                for (int i = 1; i < altitudes.Length; i++) {
                    integrals[i] = integrals[i - 1] + (slopes[i - 1] + slopes[i]) / 2 * (altitudes[i] - altitudes[i - 1]);
                }
            }

            /// <summary>Returns null until three readings pairs give a slope, so the caller follows the published rate.</summary>
            public static TwilightProfile Fit(IReadOnlyList<LinearReading> readings, Guid sessionId) {
                // Fit slopes within one filter and one twilight so throughput and transparency
                // differences cannot masquerade as a change with solar altitude.
                var pairs = new List<(double Middle, double Slope, double Baseline, bool Current)>();
                foreach (var run in readings.GroupBy(x => (x.SessionId, x.FilterId))) {
                    var samples = run.ToArray();
                    for (int i = 1; i < samples.Length; i++) {
                        for (int j = 0; j < i; j++) {
                            double delta = samples[i].SolarAltitude - samples[j].SolarAltitude;
                            if (Math.Abs(delta) >= ShortestBaseline) {
                                pairs.Add(((samples[i].SolarAltitude + samples[j].SolarAltitude) / 2,
                                    (samples[i].LogTime - samples[j].LogTime) / delta, Math.Abs(delta), run.Key.SessionId == sessionId));
                            }
                        }
                    }
                }

                if (pairs.Count < 3) {
                    return null;
                }

                // The twilight never holds still, so an implausible median falls back to the published rate.
                double overall = Median(pairs.Select(x => x.Slope));
                if (!IsPlausibleSlope(overall)) {
                    overall = PublishedSlope;
                }

                var local = pairs.Where(x => x.Baseline <= LongestLocalBaseline).ToArray();
                double low = local.Length > 0 ? local.Min(x => x.Middle) : pairs.Min(x => x.Middle);
                double high = local.Length > 0 ? local.Max(x => x.Middle) : pairs.Max(x => x.Middle);
                var altitudes = new List<double>();
                var slopes = new List<double>();
                for (double altitude = low; altitude <= high + 1e-9; altitude += ProfileStep) {
                    var near = local.Where(x => Math.Abs(x.Middle - altitude) <= LocalHalfWidth).ToArray();
                    var tonight = near.Where(x => x.Current).ToArray();
                    double slope = tonight.Length >= 3 ? Median(tonight.Select(x => x.Slope))
                        : near.Length >= 3 ? Median(near.Select(x => x.Slope))
                        : overall;
                    altitudes.Add(altitude);
                    slopes.Add(IsPlausibleSlope(slope) ? slope : Math.Clamp(slope, SteepestSlope, overall));
                }

                // Twilight below the horizon brightens at least as fast as the published fits, which were measured there.
                // Readings taken after sunrise must not carry their flatter slope into darker twilight than they saw.
                if (slopes[0] > PublishedSlope) {
                    altitudes.Insert(0, low - LocalHalfWidth);
                    slopes.Insert(0, PublishedSlope);
                }

                return new TwilightProfile([.. altitudes], [.. slopes]);
            }

            private static double Median(IEnumerable<double> values) {
                var sorted = values.Order().ToArray();
                int middle = sorted.Length / 2;
                return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
            }

            /// <summary>Beyond the measured altitudes the slope holds its value at the nearest end.</summary>
            public double SlopeAt(double altitude) {
                if (altitude <= altitudes[0]) {
                    return slopes[0];
                }

                int last = altitudes.Length - 1;
                if (altitude >= altitudes[last]) {
                    return slopes[last];
                }

                int i = Segment(altitude);
                double fraction = (altitude - altitudes[i]) / (altitudes[i + 1] - altitudes[i]);
                return slopes[i] + (slopes[i + 1] - slopes[i]) * fraction;
            }

            public double Change(double from, double to) => Integral(to) - Integral(from);

            /// <summary>The altitude where the log exposure has changed by <paramref name="change"/> from <paramref name="from"/>.</summary>
            public double AltitudeAfter(double from, double change) {
                if (!double.IsFinite(from) || !double.IsFinite(change)) {
                    return double.NaN;
                }

                // Every slope is negative, so the integral falls strictly with altitude.
                double target = Integral(from) + change;
                int last = altitudes.Length - 1;
                if (target >= integrals[0]) {
                    return altitudes[0] + (target - integrals[0]) / slopes[0];
                }

                if (target <= integrals[last]) {
                    return altitudes[last] + (target - integrals[last]) / slopes[last];
                }

                int i = 0;
                while (integrals[i + 1] > target) {
                    i++;
                }

                double lower = altitudes[i];
                double upper = altitudes[i + 1];
                for (int step = 0; step < 60; step++) {
                    double middle = (lower + upper) / 2;
                    if (Integral(middle) > target) {
                        lower = middle;
                    } else {
                        upper = middle;
                    }
                }

                return (lower + upper) / 2;
            }

            private double Integral(double altitude) {
                int last = altitudes.Length - 1;
                if (altitude <= altitudes[0]) {
                    return integrals[0] + slopes[0] * (altitude - altitudes[0]);
                }

                if (altitude >= altitudes[last]) {
                    return integrals[last] + slopes[last] * (altitude - altitudes[last]);
                }

                int i = Segment(altitude);
                double width = altitude - altitudes[i];
                return integrals[i] + (slopes[i] + SlopeAt(altitude)) / 2 * width;
            }

            private int Segment(double altitude) {
                int index = Array.BinarySearch(altitudes, altitude);
                return Math.Min(index >= 0 ? index : ~index - 1, altitudes.Length - 2);
            }
        }

        /// <summary>
        /// Estimates the bias pedestal as a fraction of full scale. A raw mean is the pedestal plus a sky rate
        /// times the exposure, so consecutive readings of one filter with very different exposures separate
        /// the two terms. Readings at most a minute apart keep the twilight correction between them small.
        /// Returns 0 until such a pair exists.
        /// </summary>
        public static double EstimatePedestal(IEnumerable<SkyFlatObservation> observations, double slope) {
            if (!IsPlausibleSlope(slope)) {
                slope = 0;
            }

            var estimates = new List<double>();
            var usable = observations.Where(x => x.Mean > 0 && x.Exposure > 0 && x.BitDepth is > 0 and <= 32
                && double.IsFinite(x.SolarAltitude));
            foreach (var run in usable.GroupBy(x => (x.SessionId, x.FilterId))) {
                var sorted = run.OrderBy(x => x.StartUtc).ToArray();
                for (int i = 1; i < sorted.Length; i++) {
                    var (first, second) = (sorted[i - 1], sorted[i]);
                    double fullScale = Math.Pow(2, first.BitDepth) - 1;
                    if (second.BitDepth != first.BitDepth || second.StartUtc - first.StartUtc > TimeSpan.FromMinutes(1)
                        || first.Mean > 0.95 * fullScale || second.Mean > 0.95 * fullScale) {
                        continue;
                    }

                    // Expected signal ratio from the exposures and the twilight trend between the readings.
                    double ratio = second.Exposure / first.Exposure * Math.Exp(-slope * (second.SolarAltitude - first.SolarAltitude));
                    if (Math.Abs(Math.Log(ratio)) < Math.Log(4)) {
                        continue;
                    }

                    double pedestal = (ratio * first.Mean - second.Mean) / (ratio - 1) / fullScale;
                    if (double.IsFinite(pedestal)) {
                        estimates.Add(pedestal);
                    }
                }
            }

            if (estimates.Count == 0) {
                return 0;
            }

            estimates.Sort();
            return Math.Clamp(estimates[estimates.Count / 2], 0, 0.25);
        }

        public static (double Low, double High)? ObservedEdge(IEnumerable<SkyFlatObservation> observations, bool opening) {
            static bool AtLimit(SkyFlatObservation observation, bool bright) => bright
                ? observation.Outcome == SkyFlatOutcome.TooBright && observation.Exposure <= observation.Minimum
                : observation.Outcome == SkyFlatOutcome.TooDim && observation.Exposure >= observation.Maximum;

            var edges = new List<(double Low, double High)>();
            foreach (var session in observations.GroupBy(x => x.SessionId)) {
                var sorted = session.OrderBy(x => x.StartUtc).ToArray();
                int acceptedIndex = opening
                    ? Array.FindIndex(sorted, x => x.Outcome == SkyFlatOutcome.Accepted)
                    : Array.FindLastIndex(sorted, x => x.Outcome == SkyFlatOutcome.Accepted);
                if (acceptedIndex < 0) {
                    continue;
                }

                // Search outwards from the first or last saved flat. Intermediate probe adjustments
                // can fall outside tolerance before metering reaches the camera's exposure limit.
                int step = opening ? -1 : 1;
                bool brightLimit = opening != sorted[acceptedIndex].Dawn;
                for (int i = acceptedIndex + step; i >= 0 && i < sorted.Length; i += step) {
                    int confirmation = i + step;
                    if (confirmation >= 0 && confirmation < sorted.Length
                        && AtLimit(sorted[i], brightLimit) && AtLimit(sorted[confirmation], brightLimit)) {
                        var limit = sorted[i].SolarAltitude;
                        var accepted = sorted[acceptedIndex].SolarAltitude;
                        edges.Add((Math.Min(limit, accepted), Math.Max(limit, accepted)));
                        break;
                    }
                }
            }

            return edges.Count == 0 ? null : edges.OrderBy(x => x.Low + x.High).ElementAt(edges.Count / 2);
        }
    }
}
