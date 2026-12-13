using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Linq;
using System.Runtime.Serialization;

namespace NINA.Profile {
    public interface IHasSkyFlatSettings {
        SkyFlatSettings SkyFlats { get; }
    }

    [DataContract, ObservableObject]
    public partial class SkyFlatSessionOptions {
        private const double DefaultUpperSunAltitude = 15;
        private const double DefaultCloudThresholdPercent = 15;

        [OnDeserializing]
        private void InitializeOptions(StreamingContext context) {
            UpperSunAltitude = DefaultUpperSunAltitude;
            CloudThresholdPercent = DefaultCloudThresholdPercent;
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

        [DataMember, ObservableProperty]
        public partial bool AutomaticOrder { get; set; }

        [DataMember, ObservableProperty]
        public partial bool Dither { get; set; }

        [DataMember, ObservableProperty]
        public partial double CloudThresholdPercent { get; set; } = DefaultCloudThresholdPercent;

        [DataMember, ObservableProperty]
        public partial double UpperSunAltitude { get; set; } = DefaultUpperSunAltitude;

        [DataMember, ObservableProperty]
        public partial double LowerSunAltitude { get; set; }

        [DataMember, ObservableProperty]
        public partial double PointingAltitude { get; set; } = 75;

        [DataMember, ObservableProperty]
        public partial double RecenterTolerance { get; set; } = 1;

        public SkyFlatSessionOptions Copy() {
            return new SkyFlatSessionOptions {
                Dawn = Dawn,
                Dither = Dither,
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
