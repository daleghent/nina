using NINA.Profile;
using System;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    // One check per filter and acquisition attempt. Suspect readings never enter the exposure fit.
    internal sealed class SkyFlatCloudCheck(double thresholdPercent) {
        // The same linear range as SkyFlatPrediction.Fit.
        private const double LinearLow = 0.05;
        private const double LinearHigh = 0.95;

        private SkyFlatObservation reference;
        private SkyFlatObservation pending;
        private double? confirmedSlope;
        private double pedestal;

        /// <param name="pedestal">Bias pedestal as a fraction of full scale. Only the signal above it follows the sky.</param>
        public double? SuspectChangePercent(SkyFlatObservation sample, SkyFlatPrediction prediction, double pedestal = 0) {
            if (thresholdPercent == 0) {
                return null;
            }

            // A saturated or nearly empty frame does not measure the sky, so it can neither suggest cloud nor become a reference.
            var fraction = sample.Mean / (Math.Pow(2, sample.BitDepth) - 1);
            if (fraction is not (>= LinearLow and <= LinearHigh)) {
                return null;
            }

            this.pedestal = pedestal;
            double slope = TrendSlope(prediction, sample.SolarAltitude);

            // A return to the old rate or a second consistent reading at the new rate
            // allows normal metering to resume, even if the first reference has aged out.
            var retryChange = ChangeFrom(pending, sample, slope);

            // Before the exposure fit has a slope, the clear-sky change between widely spaced frames
            // can exceed the threshold. A recheck that continues the trend from the reference to the
            // suspect reading confirms twilight rather than cloud. A sudden step implies an implausible slope.
            var trend = ImpliedSlope(reference, pending);
            var trendChange = trend.HasValue ? ChangeFrom(pending, sample, trend.Value) : null;

            var change = ChangeFrom(reference, sample, slope) ?? retryChange;
            if (Exceeds(change) && !Confirms(retryChange) && !Confirms(trendChange)) {
                pending = sample;
                return change;
            }

            if (Exceeds(change) && !Confirms(retryChange)) {
                // Keep the confirmed trend for later comparisons until the fit has its own slope.
                confirmedSlope = trend;
            }

            pending = null;
            reference = sample;
            return null;
        }

        private bool Exceeds(double? change) => change.HasValue && Math.Abs(change.Value) > thresholdPercent;

        private bool Confirms(double? change) => change.HasValue && Math.Abs(change.Value) <= thresholdPercent;

        // A trend confirmed tonight replaces a missing fit slope or one from other twilights that failed to explain it.
        private double TrendSlope(SkyFlatPrediction prediction, double altitude) {
            if (confirmedSlope.HasValue) {
                return confirmedSlope.Value;
            }

            double slope = prediction?.SlopeAt(altitude) ?? double.NaN;
            return SkyFlatPrediction.IsPlausibleSlope(slope) ? slope : SkyFlatPrediction.PublishedSlope;
        }

        private static bool Comparable(SkyFlatObservation previous, SkyFlatObservation sample) {
            return previous != null && sample != null && sample.StartUtc > previous.StartUtc
                && sample.StartUtc - previous.StartUtc <= TimeSpan.FromMinutes(1)
                && sample.BitDepth == previous.BitDepth && sample.Gain == previous.Gain && sample.Offset == previous.Offset
                && sample.BinX == previous.BinX && sample.BinY == previous.BinY && sample.ReadoutMode == previous.ReadoutMode;
        }

        private double Bias(SkyFlatObservation sample) => pedestal * (Math.Pow(2, sample.BitDepth) - 1);

        private double? ImpliedSlope(SkyFlatObservation previous, SkyFlatObservation sample) {
            if (!Comparable(previous, sample) || previous.Mean <= Bias(previous) || sample.Mean <= Bias(sample)
                || sample.SolarAltitude == previous.SolarAltitude) {
                return null;
            }

            // Log exposure for a fixed signal changes inversely with the measured rate.
            double slope = (Math.Log(sample.Exposure / (sample.Mean - Bias(sample)))
                - Math.Log(previous.Exposure / (previous.Mean - Bias(previous))))
                / (sample.SolarAltitude - previous.SolarAltitude);
            return SkyFlatPrediction.IsPlausibleSlope(slope) ? slope : null;
        }

        private double? ChangeFrom(SkyFlatObservation previous, SkyFlatObservation sample, double slope) {
            if (!Comparable(previous, sample)) {
                return null;
            }

            // The fitted exposure for a fixed target varies inversely with sky brightness.
            // Compare sky signal per second at the same Sun altitude, using the fit before this frame.
            double bias = Bias(sample);
            double trend = Math.Exp(-slope * (sample.SolarAltitude - previous.SolarAltitude));
            double expected = (previous.Mean - bias) * (sample.Exposure / previous.Exposure) * trend;
            return 100 * (sample.Mean - bias - expected) / Math.Max(1, expected);
        }
    }
}
