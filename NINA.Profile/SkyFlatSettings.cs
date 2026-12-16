using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Linq;
using System.Runtime.Serialization;

namespace NINA.Profile {
    public interface IHasSkyFlatSettings {
        SkyFlatSettings SkyFlats { get; }
    }

    public enum SkyFlatDitherStrategy {
        Never = 0,
        EverySavedFrame = 1,
        EveryNSavedFrames = 2,
        Automatic = 3
    }

    [DataContract, ObservableObject]
    public partial class SkyFlatSessionOptions {
        // Narrowband filters can need the bright sky near or above the horizon on fast optics, while
        // broadband and luminance windows typically fall in civil and nautical twilight.
        private const double DefaultUpperSunAltitude = 15;
        private const double DefaultLowerSunAltitude = -12;
        private const double DefaultCloudThresholdPercent = 15;
        private const int DefaultDitherInterval = 3;
        private const double DefaultDitherBelowSunAltitude = 3;

        [OnDeserializing]
        private void InitializeOptions(StreamingContext context) {
            UpperSunAltitude = DefaultUpperSunAltitude;
            LowerSunAltitude = DefaultLowerSunAltitude;
            AutomaticOrder = true;
            CloudThresholdPercent = DefaultCloudThresholdPercent;
            DitherInterval = DefaultDitherInterval;
            DitherBelowSunAltitude = DefaultDitherBelowSunAltitude;
            PointingAltitude = 75;
            RecenterTolerance = 1;
        }

        [DataMember, ObservableProperty]
        public partial bool Dawn { get; set; }

        [DataMember, ObservableProperty]
        public partial bool AutomaticPointing { get; set; }

        [DataMember, ObservableProperty]
        public partial bool UnparkBeforeSlew { get; set; }

        [DataMember, ObservableProperty]
        public partial bool OfferToOpenShutter { get; set; }

        [DataMember, ObservableProperty]
        public partial bool ParkAfterSession { get; set; }

        // Filter type hints only take effect with automatic ordering.
        [DataMember, ObservableProperty]
        public partial bool AutomaticOrder { get; set; } = true;

        // Older profiles, sequences and plugins use the switch. Reading it after the
        // strategy during deserialization must preserve an already selected cadence.
        [DataMember]
        public bool Dither {
            get => DitherStrategy != SkyFlatDitherStrategy.Never;
            set {
                if (value != Dither) {
                    DitherStrategy = value ? SkyFlatDitherStrategy.EverySavedFrame : SkyFlatDitherStrategy.Never;
                }
            }
        }

        [DataMember, ObservableProperty, NotifyPropertyChangedFor(nameof(Dither))]
        public partial SkyFlatDitherStrategy DitherStrategy { get; set; }

        [DataMember, ObservableProperty]
        public partial int DitherInterval { get; set; } = DefaultDitherInterval;

        [DataMember, ObservableProperty]
        public partial double DitherBelowSunAltitude { get; set; } = DefaultDitherBelowSunAltitude;

        [DataMember, ObservableProperty]
        public partial double CloudThresholdPercent { get; set; } = DefaultCloudThresholdPercent;

        [DataMember, ObservableProperty]
        public partial double UpperSunAltitude { get; set; } = DefaultUpperSunAltitude;

        [DataMember, ObservableProperty]
        public partial double LowerSunAltitude { get; set; } = DefaultLowerSunAltitude;

        [DataMember, ObservableProperty]
        public partial double PointingAltitude { get; set; } = 75;

        [DataMember, ObservableProperty]
        public partial double RecenterTolerance { get; set; } = 1;

        public SkyFlatSessionOptions Copy() {
            return new SkyFlatSessionOptions {
                Dawn = Dawn,
                DitherStrategy = DitherStrategy,
                DitherInterval = DitherInterval,
                DitherBelowSunAltitude = DitherBelowSunAltitude,
                CloudThresholdPercent = CloudThresholdPercent,
                AutomaticPointing = AutomaticPointing,
                UnparkBeforeSlew = UnparkBeforeSlew,
                OfferToOpenShutter = OfferToOpenShutter,
                ParkAfterSession = ParkAfterSession,
                AutomaticOrder = AutomaticOrder,
                UpperSunAltitude = UpperSunAltitude,
                LowerSunAltitude = LowerSunAltitude,
                PointingAltitude = PointingAltitude,
                RecenterTolerance = RecenterTolerance
            };
        }
    }

    [DataContract]
    public partial class SkyFlatSettings : SkyFlatSessionOptions {
        private object historyLock = new();

        // Retained for older profiles and plugin binaries. Sky Flats mode always uses a session.
        [DataMember, ObservableProperty]
        public partial bool UseSession { get; set; }

        [DataMember, ObservableProperty]
        public partial SkyFlatObservation[] Observations { get; private set; } = [];

        [OnDeserializing]
        private void Initialize(StreamingContext context) {
            historyLock = new object();
            Observations = [];
        }

        public void Record(SkyFlatObservation observation) {
            // A snapshot lets the profile writer finish serializing the previous observations.
            lock (historyLock) {
                if (Observations.Any(x => x.SessionId == observation.SessionId && x.FilterId == observation.FilterId && x.StartUtc == observation.StartUtc)) {
                    return;
                }

                var history = Observations;
                if (history.Length >= 4096) {
                    // Thin dense runs across their full altitude span. Preserve the samples
                    // surrounding transitions used to bracket each filter's twilight edges.
                    history = history.GroupBy(x => (x.SessionId, x.FilterId)).SelectMany(run => {
                        var samples = run.OrderBy(x => x.StartUtc).ToArray();
                        return samples.Where((sample, i) => i < 2 || i >= samples.Length - 2 || i % 2 == 0
                            || samples[i - 1].Outcome != sample.Outcome || samples[i + 1].Outcome != sample.Outcome
                            || samples[i - 2].Outcome != sample.Outcome || samples[i + 2].Outcome != sample.Outcome);
                    }).OrderBy(x => x.StartUtc).TakeLast(4095).ToArray();
                }

                Observations = [.. history, observation];
            }
        }

        public void Forget(Guid filterId) {
            lock (historyLock) {
                Observations = Observations.Where(x => x.FilterId != filterId).ToArray();
            }
        }

        public void ForgetAll() {
            lock (historyLock) {
                Observations = [];
            }
        }
    }

    [DataContract]
    public sealed record SkyFlatObservation(
        [property: DataMember] Guid SessionId,
        [property: DataMember] Guid FilterId,
        [property: DataMember] string FilterName,
        [property: DataMember] string Camera,
        [property: DataMember] double Latitude,
        [property: DataMember] double Longitude,
        [property: DataMember] double Elevation,
        [property: DataMember] bool Dawn,
        [property: DataMember] int Gain,
        [property: DataMember] int Offset,
        [property: DataMember] short BinX,
        [property: DataMember] short BinY,
        [property: DataMember] short ReadoutMode,
        [property: DataMember] DateTime StartUtc,
        [property: DataMember] double SolarAltitude,
        [property: DataMember] double PointingAltitude,
        [property: DataMember] double PointingAzimuth,
        [property: DataMember] double Exposure,
        [property: DataMember] double Minimum,
        [property: DataMember] double Maximum,
        [property: DataMember] double Target,
        [property: DataMember] double Mean,
        [property: DataMember] int BitDepth,
        [property: DataMember] SkyFlatOutcome Outcome,
        [property: DataMember] string Note,
        [property: DataMember] string Wheel = null,
        [property: DataMember] bool AutomaticPointing = false,
        [property: DataMember] double NominalAltitude = 75,
        [property: DataMember] double Tolerance = 0.1);

    public enum SkyFlatOutcome {
        Accepted,
        TooBright,
        TooDim
    }
}
