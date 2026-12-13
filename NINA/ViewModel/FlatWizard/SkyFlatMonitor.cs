using CommunityToolkit.Mvvm.ComponentModel;
using NINA.Astrometry;
using NINA.Core.Locale;
using NINA.Image.ImageAnalysis;
using NINA.Profile;
using NINA.Sequencer.SequenceItem.FlatDevice;
using System;
using System.Collections.Generic;
using System.Linq;
using static NINA.Sequencer.SequenceItem.FlatDevice.SkyFlatSessionController;

namespace NINA.ViewModel.FlatWizard {
    internal sealed record SkyFlatAttempt(SkyFlatObservation Sample, double? CloudChange) {
        public bool Saved => CloudChange == null && Sample.Outcome == SkyFlatOutcome.Accepted;

        public string Decision => CloudChange is double change
            ? Label("LblSkyFlatRecheck", change)
            : Loc.Instance[Sample.Outcome switch {
                SkyFlatOutcome.TooBright => "LblSkyFlatTooBright",
                SkyFlatOutcome.TooDim => "LblSkyFlatTooDim",
                _ => "LblSkyFlatSaved"
            }];

        public string Description => Label("LblSkyFlatAttemptDetail", Sample.StartUtc.ToLocalTime(),
            Sample.SolarAltitude, Sample.Mean, Sample.Exposure, Sample.Mean / Sample.Exposure, Decision);
    }

    internal sealed partial class SkyFlatTrack(SkyFlatFilter row) : ObservableObject {
        public Guid Id { get; } = row.FilterId;

        public string Name { get; } = FilterName(row);

        public int Count { get; } = row.Count;

        public int Saved { get; private set; }

        public List<SkyFlatAttempt> Attempts { get; } = [];

        public DateTime? Opening { get; private set; }

        public DateTime? Closing { get; private set; }

        [ObservableProperty]
        public partial string Range { get; private set; }

        public void SetForecast(SkyFlatForecast forecast, double startAltitude, double endAltitude) {
            var window = forecast.Window;
            bool Earlier(double? a, double? b) => window.Dawn ? a <= b : a >= b;

            // A learned edge can lie outside this occurrence, especially when starting late.
            Opening = forecast.OpeningUtc ?? (Earlier(forecast.OpeningAltitude, startAltitude) ? window.StartUtc : null);
            Closing = forecast.ClosingUtc ?? (Earlier(endAltitude, forecast.ClosingAltitude) ? window.EndUtc : null);

            string Edge(DateTime? time, double? altitude, string fallback) =>
                time.HasValue && altitude.HasValue ? $"{time.Value.ToLocalTime():HH:mm:ss} ({altitude:+0.0;-0.0;0}°)" : fallback;

            Range = Label("LblSkyFlatTrackWindow", Name,
                Edge(Opening, Opening == window.StartUtc ? startAltitude : forecast.OpeningAltitude, forecast.Opening),
                Edge(Closing, Closing == window.EndUtc ? endAltitude : forecast.ClosingAltitude, forecast.Closing));
        }

        public void Add(SkyFlatAttempt attempt) {
            Attempts.Add(attempt);
            if (attempt.Saved) {
                Saved++;
            }
        }
    }

    // One instance per wizard run. The display keeps scalar measurements only, never camera buffers.
    internal sealed partial class SkyFlatMonitor(TimeProvider clock, IReadOnlyList<SkyFlatFilter> filters)
        : ObservableObject, ISkyFlatMonitor {
        private Func<DateTime, double> sun;
        private double startAltitude;
        private double endAltitude;
        private SkyFlatTrack active;
        private DateTime? lastSaved;
        private readonly Queue<double> intervals = new();

        public IReadOnlyList<SkyFlatTrack> Tracks { get; } = filters.Select(row => new SkyFlatTrack(row)).ToArray();

        public TwilightFlatWindow Window { get; private set; }

        public DateTime CurrentUtc { get; private set; }

        public double CurrentAltitude { get; private set; }

        public DateTime? FinishUtc { get; private set; }

        public SkyFlatTrack Active => active;

        public bool IsForecast { get; init; }

        [ObservableProperty]
        public partial bool Running { get; private set; } = true;

        [ObservableProperty]
        public partial SkyFlatTrack Selected { get; set; }

        [ObservableProperty]
        public partial int Metric { get; set; }

        [ObservableProperty]
        public partial SkyFlatPlot Plot { get; private set; } = SkyFlatPlot.Empty;

        [ObservableProperty]
        public partial string Status { get; private set; }

        [ObservableProperty]
        public partial string Timing { get; private set; }

        [ObservableProperty]
        public partial string Projection { get; private set; }

        [ObservableProperty]
        public partial string Latest { get; private set; }

        [ObservableProperty]
        public partial string Totals { get; private set; }

        public void Start(TwilightFlatWindow window, Func<DateTime, double> altitude, IReadOnlyList<SkyFlatForecast> forecasts) {
            Window = window;
            sun = altitude;
            startAltitude = sun(window.StartUtc);
            endAltitude = sun(window.EndUtc);

            foreach (var track in Tracks) {
                track.SetForecast(forecasts.First(x => x.FilterId == track.Id), startAltitude, endAltitude);
            }

            Running = !IsForecast;
            Selected = Tracks.FirstOrDefault();
            UpdateTotals();
            Tick();
        }

        public void Select(Guid? filterId) {
            if (active?.Id == filterId) {
                return;
            }

            bool follow = active == null || Selected == active;
            active = Tracks.FirstOrDefault(track => track.Id == filterId);
            ResetCadence();
            if (follow && active != null) {
                Selected = active;
            }

            Tick();
        }

        public void ResetCadence() {
            intervals.Clear();
            lastSaved = null;
            Projection = null;
            FinishUtc = null;
        }

        public void Record(SkyFlatObservation sample, double? cloudChange, SkyFlatForecast forecast) {
            var track = Tracks.First(t => t.Id == sample.FilterId);
            if (forecast != null) {
                track.SetForecast(forecast, startAltitude, endAltitude);
            }

            var attempt = new SkyFlatAttempt(sample, cloudChange);
            track.Add(attempt);
            Latest = Label("LblSkyFlatLatest", track.Name, sample.Mean, sample.Exposure, attempt.Decision);

            if (attempt.Saved) {
                // Consecutive confirmed saves include dithering, readout, retries and writing.
                var now = clock.GetUtcNow().UtcDateTime;
                if (lastSaved.HasValue && (now - lastSaved.Value).TotalSeconds >= sample.Exposure) {
                    intervals.Enqueue((now - lastSaved.Value).TotalSeconds);
                    if (intervals.Count > 5) {
                        intervals.Dequeue();
                    }
                }

                lastSaved = now;
                UpdateTotals();
            }

            if (Selected == track) {
                RefreshPlot();
            }

            Tick();
        }

        public void Stop(string result) {
            Running = false;
            active = null;
            Status = result;
            Tick();
        }

        private void UpdateTotals() {
            Totals = Label("LblSkyFlatTotals", Tracks.Sum(t => (long)t.Saved), Tracks.Sum(t => (long)t.Count));
        }

        public void Tick() {
            if (Window == null) {
                return;
            }

            CurrentUtc = clock.GetUtcNow().UtcDateTime;
            CurrentAltitude = sun(CurrentUtc);
            var phase = Loc.Instance[Window.Dawn ? "LblDawn" : "LblDusk"];
            Timing = Label("LblSkyFlatTimeAndSun", phase, CurrentUtc.ToLocalTime(), CurrentAltitude,
                Window.EndUtc.ToLocalTime(), endAltitude);
            if (Running) {
                if (CurrentUtc >= Window.StartUtc && CurrentUtc < Window.EndUtc) {
                    Timing += "   " + Label("LblSkyFlatRemaining", Math.Ceiling((Window.EndUtc - CurrentUtc).TotalMinutes));
                }

                Status = active == null ? Loc.Instance["LblSkyFlatAwaitingFrame"] : Label("LblSkyFlatAcquiring", active.Name);
            }

            UpdateProjection();
            OnPropertyChanged(nameof(CurrentUtc));
        }

        private void UpdateProjection() {
            FinishUtc = null;
            if (active == null || active.Saved >= active.Count || intervals.Count == 0) {
                Projection = null;
                return;
            }

            // A clock tick between two saves must not move the predicted finish by a full frame.
            double cadence = intervals.Average();
            double next = Math.Max(0, cadence - (CurrentUtc - lastSaved.Value).TotalSeconds);
            double seconds = (active.Count - active.Saved - 1) * cadence + next;
            if (seconds >= (DateTime.MaxValue - CurrentUtc).TotalSeconds) {
                Projection = null;
                return;
            }

            FinishUtc = CurrentUtc.AddSeconds(seconds);
            var margin = (active.Closing ?? Window.EndUtc) - FinishUtc.Value;
            Projection = Label(margin.TotalSeconds >= 0 ? "LblSkyFlatSpare" : "LblSkyFlatShort",
                active.Name, cadence, FinishUtc.Value.ToLocalTime(), Math.Abs(margin.TotalSeconds));
        }

        public double Fraction(DateTime utc) => Window.EndUtc <= Window.StartUtc
            ? 0
            : Math.Clamp((utc - Window.StartUtc).TotalSeconds / (Window.EndUtc - Window.StartUtc).TotalSeconds, 0, 1);

        public IEnumerable<(DateTime Utc, double Altitude)> Ticks(int divisions) {
            for (int i = 0; i <= divisions; i++) {
                var time = Window.StartUtc + (Window.EndUtc - Window.StartUtc) * ((double)i / divisions);
                yield return (time, sun(time));
            }
        }

        partial void OnSelectedChanged(SkyFlatTrack value) => RefreshPlot();

        partial void OnMetricChanged(int value) => RefreshPlot();

        private void RefreshPlot() {
            Plot = SkyFlatPlot.Create(Selected, Metric);
        }
    }

    internal sealed record SkyFlatPoint(int Index, double Value, SkyFlatAttempt Attempt) {
        public string Detail => Attempt.Description;
    }

    internal sealed record SkyFlatPlot(SkyFlatPoint[] Points, SkyFlatPoint[] Skipped, double Low, double High,
        double Minimum, double Maximum, string Summary) {
        public static SkyFlatPlot Empty => new([], [], 0, 0, 0, 1, Loc.Instance["LblSkyFlatNoAttempts"]);

        public static SkyFlatPlot Create(SkyFlatTrack track, int metric) {
            if (track == null || track.Attempts.Count == 0) {
                return Empty;
            }

            var latest = track.Attempts[^1].Sample;
            var low = HistogramMath.GetLowerToleranceBoundInAdu(latest.Target, latest.BitDepth, latest.Tolerance);
            var high = HistogramMath.GetUpperToleranceBoundInAdu(latest.Target, latest.BitDepth, latest.Tolerance);
            var points = track.Attempts.Select((attempt, index) => {
                var sample = attempt.Sample;
                double value = metric switch {
                    1 => sample.Exposure,
                    2 => sample.Mean / sample.Exposure,
                    _ => sample.Mean
                };
                return new SkyFlatPoint(index + 1, value, attempt);
            }).ToArray();
            var skipped = points.Where(p => !p.Attempt.Saved).ToArray();
            var min = points.Min(p => p.Value);
            var max = points.Max(p => p.Value);
            if (metric == 0) {
                min = Math.Min(low, min);
                max = Math.Max(high, max);
            }

            double pad = max > min ? (max - min) * 0.12 : Math.Max(0.000001, max * 0.1);
            var summary = Label("LblSkyFlatHistoryCounts", points.Length, skipped.Length);
            if (metric == 0) {
                summary += "   " + Label("LblSkyFlatHistoryBand", low, high);
            }

            return new SkyFlatPlot(points, skipped, metric == 0 ? low : 0, metric == 0 ? high : 0,
                Math.Max(0, min - pad), max + pad, summary);
        }
    }
}