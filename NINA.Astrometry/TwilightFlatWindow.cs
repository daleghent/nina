using System;

namespace NINA.Astrometry {
    /// <summary>One rising or falling passage of the geometric solar center through an altitude band.</summary>
    public sealed record TwilightFlatWindow(DateTime StartUtc, DateTime EndUtc, bool Dawn) {
        public static TwilightFlatWindow Find(DateTime nowUtc, bool dawn, double lower, double upper, Func<DateTime, double> altitude) {
            if (!double.IsFinite(lower) || !double.IsFinite(upper) || lower >= upper || lower < -90 || upper > 90) {
                throw new ArgumentOutOfRangeException(nameof(lower));
            }

            bool Rising(DateTime time) => altitude(time.AddSeconds(30)) > altitude(time.AddSeconds(-30));

            DateTime NextTurn(DateTime start, bool rising) {
                var left = start;
                for (int step = 1; step <= 50; step++) {
                    var right = start.AddMinutes(30 * step);
                    if (Rising(right) != rising) {
                        return Bisect(left, right, time => Rising(time) != rising);
                    }

                    left = right;
                }

                return DateTime.MaxValue;
            }

            var start = nowUtc;
            if (Rising(start) != dawn) {
                start = NextTurn(start, !dawn);
                if (start == DateTime.MaxValue) {
                    return null;
                }
            }

            var end = NextTurn(start.AddSeconds(2), dawn);
            if (end == DateTime.MaxValue) {
                return null;
            }

            var entry = dawn ? lower : -upper;
            var exit = dawn ? upper : -lower;
            double DirectedAltitude(DateTime time) => dawn ? altitude(time) : -altitude(time);
            var first = DirectedAltitude(start);
            var last = DirectedAltitude(end);
            if (!double.IsFinite(first) || !double.IsFinite(last) || last < entry || first >= exit) {
                return null;
            }

            if (first < entry) {
                start = Bisect(start, end, time => DirectedAltitude(time) >= entry);
            }

            if (last > exit) {
                end = Bisect(start, end, time => DirectedAltitude(time) >= exit);
            }

            return new TwilightFlatWindow(start, end, dawn);
        }

        public DateTime? Crossing(double degrees, Func<DateTime, double> altitude) {
            var start = altitude(StartUtc);
            var end = altitude(EndUtc);
            if (!double.IsFinite(degrees) || degrees < Math.Min(start, end) || degrees > Math.Max(start, end)) {
                return null;
            }

            return Bisect(StartUtc, EndUtc, time => Dawn ? altitude(time) >= degrees : altitude(time) <= degrees);
        }

        private static DateTime Bisect(DateTime left, DateTime right, Func<DateTime, bool> reached) {
            while (right - left > TimeSpan.FromSeconds(1)) {
                var middle = left + (right - left) / 2;
                if (reached(middle)) {
                    right = middle;
                } else {
                    left = middle;
                }
            }

            return right;
        }

        public static TopocentricCoordinates Pointing(DateTime utc, ObserverInfo site, double altitude) {
            var sun = AstroUtil.GetSunPosition(utc, site);
            var coordinates = new Coordinates(Angle.ByHours(sun.RA), Angle.ByDegree(sun.Dec), Epoch.JNOW, utc);
            var latitude = Angle.ByDegree(site.Latitude);
            var longitude = Angle.ByDegree(site.Longitude);
            var horizontal = coordinates.Transform(latitude, longitude, site.Elevation, utc);
            return new TopocentricCoordinates(
                Angle.ByDegree(AstroUtil.EuclidianModulus(horizontal.Azimuth.Degree + 180, 360)),
                Angle.ByDegree(altitude), latitude, longitude, site.Elevation);
        }

        public static double Separation(double az1, double alt1, double az2, double alt2) {
            const double radians = Math.PI / 180;
            double a = Math.Pow(Math.Sin((alt2 - alt1) * radians / 2), 2)
                + Math.Cos(alt1 * radians) * Math.Cos(alt2 * radians) * Math.Pow(Math.Sin((az2 - az1) * radians / 2), 2);
            return 2 * Math.Asin(Math.Sqrt(Math.Clamp(a, 0, 1))) / radians;
        }
    }
}
