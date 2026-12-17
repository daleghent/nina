using NINA.Astrometry;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyGuider;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile;
using NINA.Profile.Interfaces;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    internal sealed class SkyFlatPointing(IProfileService profiles, ITelescopeMediator telescope, IDomeMediator dome,
        IDomeFollower follower, IGuiderMediator guider, ISafetyMonitorMediator safety) : IDisposable {
        private DirectGuider direct;

        internal static bool MayDither(SkyFlatSessionOptions options) =>
            options.Dither && (options.DitherStrategy != SkyFlatDitherStrategy.Automatic
                || options.DitherBelowSunAltitude > options.LowerSunAltitude);

        public void Dispose() {
            direct?.Disconnect();
            direct?.Dispose();
        }

        public void CheckSafety(CancellationToken token) {
            token.ThrowIfCancellationRequested();

            if (safety.GetInfo() is { Connected: true, IsSafe: false }) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatUnsafe"]);
            }
        }

        private TelescopeInfo RequireStationaryMount(bool allowParked = false) {
            var mount = telescope.GetInfo();
            if (!mount.Connected || mount.Slewing || (mount.AtPark && !allowParked)) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatMountUnavailable"]);
            }

            return mount;
        }

        public async Task Park(IProgress<ApplicationStatus> progress, CancellationToken token) {
            bool NeedsPark() {
                if (RequireStationaryMount(allowParked: true).AtPark) {
                    return false;
                }

                CheckSafety(token);
                CheckEnclosure();
                return true;
            }

            if (!NeedsPark()) {
                return;
            }

            if (guider.GetInfo().Connected) {
                await guider.StopGuiding(token);
                if (!NeedsPark()) {
                    return;
                }
            }

            bool parked = await telescope.ParkTelescope(progress, token);
            token.ThrowIfCancellationRequested();

            if (!parked) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatParkFailed"]);
            }
        }

        private TopocentricCoordinates GetTargetAboveHorizon(ObserverInfo site, DateTime utc, double altitude) {
            var target = TwilightFlatWindow.Pointing(utc, site, altitude);
            var horizon = profiles.ActiveProfile.AstrometrySettings.Horizon;
            if (horizon != null && target.Altitude.Degree <= horizon.GetAltitude(target.Azimuth.Degree)) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatBelowHorizon"]);
            }

            return target;
        }

        public async Task PrepareInitialSlew(SkyFlatSessionOptions options, ObserverInfo site, DateTime utc,
            Func<CancellationToken, bool> confirmOpenShutter, IProgress<ApplicationStatus> progress, CancellationToken token) {
            RequireStationaryMount(allowParked: true);
            GetTargetAboveHorizon(site, utc, options.PointingAltitude);

            if (options.OfferToOpenShutter && dome.GetInfo() is { Connected: true, CanSetShutter: true, ShutterStatus: ShutterState.ShutterClosed }) {
                CheckShutterSafety(token);
                if (!confirmOpenShutter(token)) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
                }

                CheckShutterSafety(token);
                var enclosure = dome.GetInfo();
                if (enclosure is { Connected: true, CanSetShutter: true, ShutterStatus: ShutterState.ShutterClosed }) {
                    bool opened = await dome.OpenShutter(token);
                    token.ThrowIfCancellationRequested();

                    if (!opened) {
                        throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
                    }
                }

                if (dome.GetInfo() is not { Connected: true, ShutterStatus: ShutterState.ShutterOpen }) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
                }
            }

            CheckSafety(token);
            CheckEnclosure();
            if (RequireStationaryMount(allowParked: true).AtPark) {
                bool unparked = await telescope.UnparkTelescope(progress, token);
                token.ThrowIfCancellationRequested();

                if (!unparked) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatMountUnavailable"]);
                }

                RequireStationaryMount();
            }
        }

        private void CheckShutterSafety(CancellationToken token) {
            CheckSafety(token);
            if (dome.GetInfo().Slewing) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
            }

            var settings = profiles.ActiveProfile.DomeSettings;
            if (settings.RefuseUnsafeShutterOpenSansSafetyDevice && !safety.GetInfo().Connected) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSafetyDeviceDisconnectedOnShutterMoveError"]);
            }

            var mount = RequireStationaryMount(allowParked: true);
            if (settings.RefuseUnsafeShutterMove && !mount.AtPark) {
                throw new SequenceEntityFailedException(Loc.Instance["LblMountUnparkedOnShutterMoveError"]);
            }
        }

        private async Task TryStopGuidingBeforeSlew(CancellationToken token) {
            if (!guider.GetInfo().Connected) {
                return;
            }

            try {
                // A guider can return false when guiding is already stopped.
                await guider.StopGuiding(token);
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                Logger.Warning($"Could not stop guiding before the sky flat slew. {ex.Message}");
            }
        }

        public async Task Prepare(SkyFlatSessionOptions options, ObserverInfo site, DateTime utc, bool first, bool dither,
            string source, IProgress<ApplicationStatus> progress, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            CheckEnclosure();
            if (!options.AutomaticPointing && !dither) {
                await WaitForAlignment(options, token);
                return;
            }

            var mount = RequireStationaryMount();
            if (options.AutomaticPointing) {
                var target = GetTargetAboveHorizon(site, utc, options.PointingAltitude);
                var distance = TwilightFlatWindow.Separation(mount.Azimuth, mount.Altitude, target.Azimuth.Degree, target.Altitude.Degree);
                if (first || !double.IsFinite(distance) || distance > options.RecenterTolerance) {
                    Logger.Info(first
                        ? $"Sky flat: slewing to the null-gradient field at Alt {target.Altitude.Degree:0.00}° Az {target.Azimuth.Degree:0.00}°"
                        : $"Sky flat: following the null gradient, repositioning to Alt {target.Altitude.Degree:0.00}° Az {target.Azimuth.Degree:0.00}° "
                            + $"({distance:0.00}° from the field, tolerance {options.RecenterTolerance:0.00}°)");
                    progress?.Report(new ApplicationStatus {
                        Source = source,
                        Status = SkyFlatSessionController.Label("LblSkyFlatRepositioning", target.Altitude.Degree, target.Azimuth.Degree)
                    });
                    await TryStopGuidingBeforeSlew(token);
                    CheckSafety(token);
                    CheckEnclosure();
                    mount = RequireStationaryMount();
                    bool tracking = mount.TrackingEnabled;
                    bool moved = mount.CanSlewAltAz
                        ? await telescope.SlewToTopocentricCoordinates(target, token)
                        : await telescope.SlewToCoordinatesAsync(target.Transform(utc, mount.EquatorialSystem, 0, 0, 0, 0), token);
                    if (!moved) {
                        throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatMountUnavailable"]);
                    }

                    token.ThrowIfCancellationRequested();
                    mount = telescope.GetInfo();
                    if (mount.TrackingEnabled != tracking && telescope.SetTrackingEnabled(tracking) != tracking) {
                        throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatMountUnavailable"]);
                    }

                    Logger.Info($"Sky flat: mount at Alt {mount.Altitude:0.00}° Az {mount.Azimuth:0.00}°");
                    if (dither) {
                        Logger.Info("Sky flat: skipping the scheduled dither because the repositioning slew moved the field");
                    }

                    dither = false;
                }
            }

            if (dither) {
                if (!mount.CanPulseGuide) {
                    throw new SequenceEntityFailedException(Loc.Instance["Lbl_SequenceItem_FlatDevice_SkyFlat_Validation_Dither_CannotPulseGuide"]);
                }

                var guiding = profiles.ActiveProfile.GuiderSettings;
                Logger.Info($"Sky flat: dithering the mount by {guiding.DitherPixels} px, settle {guiding.SettleTime} s");
                progress?.Report(new ApplicationStatus { Source = source, Status = Loc.Instance["LblSkyFlatDithering"] });
                direct ??= new DirectGuider(profiles, telescope);
                if (!await direct.Connect(token) || !await direct.StartGuiding(false, progress, token)
                    || !await direct.Dither(progress, token)) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatMountUnavailable"]);
                }

                await direct.StopGuiding(token);
            }

            await WaitForAlignment(options, token);
        }

        private async Task WaitForAlignment(SkyFlatSessionOptions options, CancellationToken token) {
            var enclosure = dome.GetInfo();
            if (enclosure.Connected && enclosure.CanSetAzimuth && (dome.IsFollowingScope || profiles.ActiveProfile.DomeSettings.SyncSlewDomeWhenMountSlews)) {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                try {
                    await dome.WaitForDomeSynchronization(timeout.Token).WaitAsync(timeout.Token);
                } catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
                }

                var expected = follower.GetSynchronizedDomeCoordinates(telescope.GetInfo());
                enclosure = dome.GetInfo();
                if (expected == null || !enclosure.Connected || enclosure.Slewing
                    || !follower.IsDomeWithinTolerance(Angle.ByDegree(enclosure.Azimuth), expected)) {
                    throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
                }
            }

            var mount = telescope.GetInfo();
            if (mount.Slewing || (options.AutomaticPointing || MayDither(options)) && (!mount.Connected || mount.AtPark)) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatMountUnavailable"]);
            }

            if (dome.GetInfo().Slewing) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
            }

            CheckEnclosure();
        }

        public void CheckEnclosure() {
            var info = dome.GetInfo();
            if (info.Connected && (info.CanSetShutter || info.ShutterStatus != ShutterState.ShutterNone)
                && info.ShutterStatus != ShutterState.ShutterOpen) {
                throw new SequenceEntityFailedException(Loc.Instance["LblSkyFlatDomeUnavailable"]);
            }
        }
    }
}
