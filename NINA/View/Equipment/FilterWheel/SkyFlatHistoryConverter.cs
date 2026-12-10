using NINA.Core.Locale;
using NINA.Profile;
using NINA.Sequencer.SequenceItem.FlatDevice;
using System;
using System.Globalization;
using System.Linq;
using System.Windows.Data;

namespace NINA.View.Equipment {
    public sealed class SkyFlatHistoryConverter : IValueConverter {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) {
            if (value is not SkyFlatObservation[] history) {
                return Array.Empty<SkyFlatHistoryRow>();
            }

            return history.GroupBy(x => (x.SessionId, x.FilterId)).Select(run => {
                var sample = run.MinBy(x => x.StartUtc);
                var saved = run.Where(x => x.Outcome == SkyFlatOutcome.Accepted).Select(x => x.Exposure).ToArray();
                return new SkyFlatHistoryRow(sample,
                    saved.Length == 0 ? Loc.Instance["LblFlatDeviceUnknown"] : Range(saved.Min(), saved.Max(), "G4"),
                    Edge(SkyFlatPrediction.ObservedEdge(run, true)),
                    Edge(SkyFlatPrediction.ObservedEdge(run, false)));
            }).OrderByDescending(x => x.Sample.StartUtc).ToArray();
        }

        private static string Edge((double Low, double High)? edge) =>
            edge.HasValue ? Range(edge.Value.Low, edge.Value.High, "F1") : Loc.Instance["LblFlatDeviceUnknown"];

        private static string Range(double low, double high, string format) =>
            low == high ? low.ToString(format) : $"{low.ToString(format)} … {high.ToString(format)}";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    internal sealed record SkyFlatHistoryRow(SkyFlatObservation Sample, string Exposures, string Opening, string Closing) {
        public DateTime LocalStart => Sample.StartUtc.ToLocalTime();

        public string Twilight => Loc.Instance[Sample.Dawn ? "LblDawn" : "LblDusk"];

        public string Binning => $"{Sample.BinX} × {Sample.BinY}";
    }
}
