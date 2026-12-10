using CommunityToolkit.Mvvm.ComponentModel;
using Newtonsoft.Json;
using NINA.Core.Model.Equipment;
using System;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    [JsonObject(MemberSerialization.OptIn)]
    public partial class SkyFlatFilter : ObservableObject {
        [JsonProperty, ObservableProperty]
        public partial Guid FilterId { get; set; }

        [JsonProperty, ObservableProperty]
        public partial string Name { get; set; }

        [JsonProperty, ObservableProperty]
        public partial bool Enabled { get; set; } = true;

        [JsonProperty, ObservableProperty]
        public partial int Count { get; set; } = 10;

        [JsonProperty, ObservableProperty]
        public partial int Saved { get; set; }

        [JsonProperty, ObservableProperty]
        public partial double Minimum { get; set; } = 0.01;

        [JsonProperty, ObservableProperty]
        public partial double Maximum { get; set; } = 30;

        [JsonProperty, ObservableProperty]
        public partial double Target { get; set; } = 0.5;

        [JsonProperty, ObservableProperty]
        public partial double Tolerance { get; set; } = 0.1;

        [JsonProperty, ObservableProperty]
        public partial short BinX { get; set; } = 1;

        [JsonProperty, ObservableProperty]
        public partial short BinY { get; set; } = 1;

        [JsonProperty, ObservableProperty]
        public partial int Gain { get; set; } = -1;

        [JsonProperty, ObservableProperty]
        public partial int Offset { get; set; } = -1;

        [JsonProperty, ObservableProperty]
        public partial short ReadoutMode { get; set; } = -1;

        public static SkyFlatFilter Create(FilterInfo filter, FlatWizardFilterSettings settings, int count) {
            settings ??= new FlatWizardFilterSettings();
            return new SkyFlatFilter {
                FilterId = filter?.SkyFlatId ?? Guid.Empty,
                Name = filter?.Name ?? string.Empty,
                Count = count,
                Minimum = settings.MinFlatExposureTime,
                Maximum = settings.MaxFlatExposureTime,
                Target = settings.HistogramMeanTarget,
                Tolerance = settings.HistogramTolerance,
                Gain = settings.Gain,
                Offset = settings.Offset,
                BinX = settings.Binning?.X ?? 1,
                BinY = settings.Binning?.Y ?? 1
            };
        }

        public SkyFlatFilter Copy() {
            return new SkyFlatFilter {
                FilterId = FilterId,
                Name = Name,
                Enabled = Enabled,
                Count = Count,
                Minimum = Minimum,
                Maximum = Maximum,
                Target = Target,
                Tolerance = Tolerance,
                BinX = BinX,
                BinY = BinY,
                Gain = Gain,
                Offset = Offset,
                ReadoutMode = ReadoutMode
            };
        }

        public bool IsValid => Count > 0 && Saved >= 0 && Saved <= Count
            && double.IsFinite(Minimum) && double.IsFinite(Maximum) && Minimum >= 0 && Maximum > 0 && Maximum >= Minimum
            && Target is > 0 and < 1 && Tolerance is >= 0 and < 1 && BinX > 0 && BinY > 0
            && Gain >= -1 && Offset >= -1 && ReadoutMode >= -1;
    }
}
