using NINA.Profile;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    internal sealed record SkyFlatPrediction(double SolarAltitude, double Exposure, double Slope) {
        // The steepest log exposure change per degree of solar altitude accepted as twilight.
        private const double SteepestSlope = -5;

        public static bool IsPlausibleSlope(double slope) => double.IsFinite(slope) && slope >= SteepestSlope && slope < 0;

        public double At(double altitude) => Exposure * Math.Exp(Slope * (altitude - SolarAltitude));

        public double AltitudeAt(double exposure) => Slope < 0
            ? SolarAltitude + Math.Log(exposure / Exposure) / Slope
            : double.NaN;

        public static SkyFlatPrediction Fit(IEnumerable<SkyFlatObservation> history, Guid sessionId) {
            var points = history.Where(x => x.Mean > 0 && x.BitDepth is > 0 and <= 32 && x.Exposure > 0)
                .Select(x => (Sample: x, Fraction: x.Mean / (Math.Pow(2, x.BitDepth) - 1)))
                .Where(x => x.Fraction is >= 0.05 and <= 0.95)
                .Select(x => (x.Sample.SessionId, x.Sample.SolarAltitude, x.Sample.StartUtc,
                    LogTime: Math.Log(x.Sample.Exposure * x.Sample.Target / x.Fraction)))
                .Where(x => double.IsFinite(x.LogTime) && double.IsFinite(x.SolarAltitude))
                .OrderBy(x => x.StartUtc).TakeLast(96).ToList();

            if (points.Count == 0) {
                return null;
            }

            // Fit slopes within individual twilights so transparency changes between nights
            // cannot masquerade as a change with solar altitude.
            var slopes = new List<double>();
            foreach (var night in points.GroupBy(x => x.SessionId)) {
                var samples = night.ToArray();
                for (int i = 1; i < samples.Length; i++) {
                    for (int j = 0; j < i; j++) {
                        double delta = samples[i].SolarAltitude - samples[j].SolarAltitude;
                        if (Math.Abs(delta) >= 0.15) {
                            slopes.Add((samples[i].LogTime - samples[j].LogTime) / delta);
                        }
                    }
                }
            }

            slopes.Sort();
            double slope = slopes.Count >= 3 ? slopes[slopes.Count / 2] : 0;
            if (!IsPlausibleSlope(slope)) {
                slope = 0;
            }

            var last = points[^1];
            var recent = points.Where(x => x.SessionId == sessionId).TakeLast(3).ToArray();
            var anchors = recent.Length > 0 ? recent : points.ToArray();
            var estimates = anchors.Select(x => x.LogTime + slope * (last.SolarAltitude - x.SolarAltitude)).Order().ToArray();
            return new SkyFlatPrediction(last.SolarAltitude, Math.Exp(estimates[estimates.Length / 2]), slope);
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
