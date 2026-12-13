using NINA.Core.Locale;
using NINA.ViewModel.FlatWizard;
using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace NINA.View {
    // All rows share the same horizontal transform, including at high DPI and while resizing.
    public sealed class SkyFlatTimeline : FrameworkElement {
        private const double Header = 52;
        private const double MinimumRowHeight = 23;
        private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
        private (DateTime Utc, double Altitude)[] ticks = [];

        private SkyFlatMonitor Monitor => DataContext as SkyFlatMonitor;

        private double RowHeight =>
            Math.Clamp((ActualHeight - Header) / Math.Max(1, Monitor?.Tracks.Count ?? 0), MinimumRowHeight, 34);

        public SkyFlatTimeline() {
            ClipToBounds = true;
            timer.Tick += (_, _) => Monitor?.Tick();
            IsVisibleChanged += (_, _) => UpdateTimer();
            DataContextChanged += (_, e) => {
                if (e.OldValue is SkyFlatMonitor old) {
                    PropertyChangedEventManager.RemoveHandler(old, Changed, string.Empty);
                }

                if (Monitor != null) {
                    PropertyChangedEventManager.AddHandler(Monitor, Changed, string.Empty);
                }

                ticks = [];
                InvalidateMeasure();
                InvalidateVisual();
                UpdateTimer();
            };
        }

        private void Changed(object sender, PropertyChangedEventArgs e) {
            if (e.PropertyName == nameof(SkyFlatMonitor.Running)) {
                UpdateTimer();
            }

            if (e.PropertyName is nameof(SkyFlatMonitor.CurrentUtc) or nameof(SkyFlatMonitor.Selected)) {
                InvalidateVisual();
            }
        }

        private void UpdateTimer() {
            timer.IsEnabled = IsVisible && (Monitor is { Running: true } or { IsForecast: true });
            if (timer.IsEnabled) {
                Monitor.Tick();
            }
        }

        protected override Size MeasureOverride(Size availableSize) =>
            new(0, Header + (Monitor?.Tracks.Count ?? 0) * MinimumRowHeight);

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) {
            base.OnMouseLeftButtonDown(e);
            int index = (int)Math.Floor((e.GetPosition(this).Y - Header) / RowHeight);
            if (Monitor != null && index >= 0 && index < Monitor.Tracks.Count) {
                Monitor.Selected = Monitor.Tracks[index];
                e.Handled = true;
            }
        }

        protected override void OnRender(DrawingContext dc) {
            base.OnRender(dc);
            var model = Monitor;
            if (model?.Window == null || ActualWidth < 160) {
                return;
            }

            var text = (Brush)FindResource("PrimaryBrush");
            var accent = (Brush)FindResource("ButtonBackgroundSelectedBrush");
            var grid = new Pen((Brush)FindResource("BorderBrush"), 1);
            var cursor = new Pen(accent, 1.5);
            var cross = new Pen(text, 2);
            var saved = new Pen(accent, 2);
            var face = new Typeface(SystemFonts.MessageFontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            double left = Math.Clamp(ActualWidth * 0.15, 52, 120);
            double right = ActualWidth - Math.Clamp(ActualWidth * 0.14, 65, 105);
            double width = right - left;
            double rowHeight = RowHeight;
            double bottom = Header + rowHeight * model.Tracks.Count;
            double X(DateTime time) => left + width * model.Fraction(time);

            void Write(string value, double x, double y, double available, Brush brush, TextAlignment alignment = TextAlignment.Left) {
                var label = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 12, brush, dpi) {
                    MaxTextWidth = available,
                    MaxLineCount = 1,
                    Trimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = alignment
                };
                dc.DrawText(label, new Point(x, y));
            }

            void Tick(DateTime utc, double altitude, bool current) {
                var x = X(utc);
                var brush = current ? accent : text;
                dc.DrawLine(current ? cursor : grid, new Point(x, Header - 6), new Point(x, bottom));
                Write(utc.ToLocalTime().ToString("HH:mm:ss"), x - 31, 5, 62, brush, TextAlignment.Center);
                Write($"{altitude:+0.0;-0.0;0}°", x - 28, 24, 56, brush, TextAlignment.Center);
            }

            dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            for (int i = 0; i < model.Tracks.Count; i++) {
                var track = model.Tracks[i];
                double y = Header + i * rowHeight;
                double mid = y + rowHeight / 2;
                if (track == model.Selected) {
                    dc.PushOpacity(0.1);
                    dc.DrawRectangle(accent, null, new Rect(0, y, ActualWidth, rowHeight));
                    dc.Pop();
                }

                dc.DrawLine(grid, new Point(0, y), new Point(ActualWidth, y));
                Write(track.Name, 4, mid - 8, left - 8, track == model.Active ? accent : text);
                Write($"{track.Saved} / {track.Count}", right + 4, mid - 8, ActualWidth - right - 8, text, TextAlignment.Right);

                if (track.Opening is DateTime open && track.Closing is DateTime close && close > open) {
                    dc.PushOpacity(0.22);
                    dc.DrawRectangle(accent, null, new Rect(X(open), mid - 9, X(close) - X(open), 18));
                    dc.Pop();
                } else if (track.Attempts.Count == 0) {
                    Write(Loc.Instance["LblFlatDeviceUnknown"], left + 2, mid - 8, width - 4, text, TextAlignment.Center);
                }

                if (track == model.Active && model.FinishUtc is DateTime finish) {
                    double end = X(finish);
                    for (double x = X(model.CurrentUtc); x + 5 < end; x += 5) {
                        dc.DrawLine(cursor, new Point(x, mid + 7), new Point(x + 5, mid - 7));
                    }
                }

                foreach (var attempt in track.Attempts) {
                    var x = X(attempt.Sample.StartUtc);
                    if (attempt.Saved) {
                        dc.DrawLine(saved, new Point(x, mid - 6), new Point(x, mid + 6));
                    } else {
                        dc.DrawLine(cross, new Point(x - 3, mid - 4), new Point(x + 3, mid + 4));
                        dc.DrawLine(cross, new Point(x - 3, mid + 4), new Point(x + 3, mid - 4));
                    }
                }
            }

            Write(Loc.Instance["LblTime"], 0, 5, left - 28, text);
            Write(Loc.Instance["LblSkyFlatSun"], 0, 24, left - 28, text);
            Write(Loc.Instance["LblSkyFlatSaved"], right + 28, 15, ActualWidth - right - 28, text, TextAlignment.Right);

            int divisions = Math.Max(1, (int)(width / 85));
            if (ticks.Length != divisions + 1) {
                ticks = model.Ticks(divisions).ToArray();
            }

            bool inside = model.CurrentUtc >= model.Window.StartUtc && model.CurrentUtc <= model.Window.EndUtc;
            foreach (var tick in ticks) {
                if (!inside || Math.Abs(X(tick.Utc) - X(model.CurrentUtc)) > 62) {
                    Tick(tick.Utc, tick.Altitude, false);
                }
            }

            if (inside) {
                Tick(model.CurrentUtc, model.CurrentAltitude, true);
            }
        }
    }
}