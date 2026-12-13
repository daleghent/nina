using NINA.Profile;
using System;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    // One check per filter and acquisition attempt. Suspect readings never enter the exposure fit.
    internal sealed class SkyFlatCloudCheck(double thresholdPercent) {
        private SkyFlatObservation reference;
        private SkyFlatObservation pending;

        public double? SuspectChangePercent(SkyFlatObservation sample, SkyFlatPrediction prediction) {
            if (thresholdPercent == 0) {
                return null;
            }

            // A return to the old rate or a second consistent reading at the new rate
            // allows normal metering to resume, even if the first reference has aged out.
            var retryChange = ChangeFrom(pending, sample, prediction);
            var change = ChangeFrom(reference, sample, prediction) ?? retryChange;
            if (change.HasValue && Math.Abs(change.Value) > thresholdPercent
                && (!retryChange.HasValue || Math.Abs(retryChange.Value) > thresholdPercent)) {
                pending = sample;
                return change;
            }

            pending = null;
            // Use the same linear range as SkyFlatPrediction.Fit for a new reference.
            var fraction = sample.Mean / (Math.Pow(2, sample.BitDepth) - 1);
            reference = fraction is >= 0.05 and <= 0.95 ? sample : null;
            return null;
        }

        private static double? ChangeFrom(SkyFlatObservation previous, SkyFlatObservation sample, SkyFlatPrediction prediction) {
            if (previous == null || sample.StartUtc <= previous.StartUtc
                || sample.StartUtc - previous.StartUtc > TimeSpan.FromMinutes(1)
                || sample.BitDepth != previous.BitDepth || sample.Gain != previous.Gain || sample.Offset != previous.Offset
                || sample.BinX != previous.BinX || sample.BinY != previous.BinY || sample.ReadoutMode != previous.ReadoutMode) {
                return null;
            }

            // The fitted exposure for a fixed target varies inversely with sky brightness.
            // Compare ADU per second at the same Sun altitude, using the fit before this frame.
            double slope = prediction?.Slope ?? 0;
            double trend = Math.Exp(-slope * (sample.SolarAltitude - previous.SolarAltitude));
            double expected = previous.Mean * (sample.Exposure / previous.Exposure) * trend;
            return 100 * (sample.Mean - expected) / Math.Max(1, expected);
        }
    }
}
