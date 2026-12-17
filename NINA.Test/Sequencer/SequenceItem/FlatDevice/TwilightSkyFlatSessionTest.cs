using FluentAssertions;
using Moq;
using Newtonsoft.Json;
using System.Xml.Linq;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Interfaces;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Equipment.MyDome;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Equipment.MyGuider;
using NINA.Equipment.Equipment.MySafetyMonitor;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Test.FlatDevice;
using NINA.Equipment.Model;
using NINA.Image.Interfaces;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem.FlatDevice;
using NINA.ViewModel.FlatWizard;
using NINA.WPF.Base.Interfaces.Mediator;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Test.Sequencer.SequenceItem.FlatDevice {
    [TestFixture]
    public class TwilightSkyFlatSessionTest {
        private static readonly DateTime Anchor = new(2026, 9, 20, 20, 0, 0, DateTimeKind.Utc);
        private NINA.Profile.Profile profile;
        private Mock<IProfileService> profiles;
        private Mock<IImagingMediator> imaging;
        private Mock<IConfirmedImageSave> saves;
        private Mock<ITelescopeMediator> telescope;
        private Mock<IGuiderMediator> guider;
        private Mock<IDomeMediator> dome;
        private Mock<IDomeFollower> follower;
        private Mock<IFilterWheelMediator> wheel;
        private FilterWheelInfo wheelInfo;
        private TelescopeInfo mount;
        private DomeInfo enclosure;
        private SafetyMonitorInfo monitor;
        private Mock<Func<CancellationToken, bool>> confirmOpenShutter;
        private Clock clock;
        private SkyFlatSessionOptions options;
        private SkyFlatSessionController controller;
        private readonly List<CaptureSequence> captured = [];
        private Func<CaptureSequence, double> mean;
        private double sunAmplitude = 30;

        private sealed class Clock : TimeProvider {
            public DateTime Utc = Anchor;

            public override DateTimeOffset GetUtcNow() => new(Utc);

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
                Utc += dueTime;
                return base.CreateTimer(callback, state, TimeSpan.Zero, period);
            }
        }

        [SetUp]
        public void SetUp() {
            captured.Clear();
            clock = new Clock();
            options = new() { AutomaticOrder = true };
            profile = new NINA.Profile.Profile();
            profile.AstrometrySettings.Latitude = 35;
            profile.AstrometrySettings.Longitude = -105;
            profiles = new Mock<IProfileService>();
            profiles.SetupGet(p => p.ActiveProfile).Returns(profile);
            wheelInfo = new FilterWheelInfo { DeviceId = "wheel" };
            wheel = new Mock<IFilterWheelMediator>();
            wheel.Setup(w => w.GetInfo()).Returns(wheelInfo);
            wheel.Setup(w => w.ChangeFilter(It.IsAny<FilterInfo>(), It.IsAny<CancellationToken>(), It.IsAny<IProgress<ApplicationStatus>>()))
                .ReturnsAsync((FilterInfo filter, CancellationToken token, IProgress<ApplicationStatus> _) => wheelInfo.SelectedFilter = filter);
            var camera = Mock.Of<ICameraMediator>(c => c.GetInfo() == new CameraInfo {
                Connected = true, DeviceId = "camera", DefaultGain = -1, DefaultOffset = -1, ExposureResolution = 0.1
            });
            mount = new TelescopeInfo();
            telescope = new Mock<ITelescopeMediator>();
            telescope.Setup(t => t.GetInfo()).Returns(mount);
            enclosure = new DomeInfo();
            dome = new Mock<IDomeMediator>();
            dome.Setup(d => d.GetInfo()).Returns(enclosure);
            follower = new Mock<IDomeFollower>();
            guider = new Mock<IGuiderMediator>();
            guider.Setup(g => g.GetInfo()).Returns(new GuiderInfo());
            monitor = new SafetyMonitorInfo();
            var safety = Mock.Of<ISafetyMonitorMediator>(s => s.GetInfo() == monitor);
            confirmOpenShutter = new Mock<Func<CancellationToken, bool>>(MockBehavior.Strict);

            mean = _ => 32768;
            imaging = CreateImagingMediator();

            var saving = new Mock<IImageSaveMediator>();
            saves = saving.As<IConfirmedImageSave>();
            controller = new SkyFlatSessionController(profiles.Object, camera, imaging.Object, saving.Object, wheel.Object,
                telescope.Object, dome.Object, follower.Object, guider.Object, safety) {
                ConfirmOpenShutter = confirmOpenShutter.Object,
                Clock = clock,
                Altitude = (time, _) => 5 + (options.Dawn ? sunAmplitude : -sunAmplitude) * Math.Sin((time - Anchor).TotalHours * Math.PI / 12)
            };
        }

        [TearDown]
        public void TearDown() => profile.Dispose();

        private Mock<IImagingMediator> CreateImagingMediator() {
            var mediator = new Mock<IImagingMediator>();
            mediator.Setup(i => i.CaptureImage(It.IsAny<CaptureSequence>(), It.IsAny<CancellationToken>(),
                It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<string>()))
                .ReturnsAsync((CaptureSequence sequence, CancellationToken token, IProgress<ApplicationStatus> _, string target) => {
                    captured.Add(sequence);
                    clock.Utc = clock.Utc.AddSeconds(sequence.ExposureTime + 1);
                    return SkyFlatTest.CreateExposureData(mean(sequence));
                });

            return mediator;
        }

        private SkyFlatSettings History => ((IHasSkyFlatSettings)profile.FlatWizardSettings).SkyFlats;

        private SkyFlatFilter AddFilter(string name, FilterType? hint) {
            wheelInfo.Connected = true;
            var filters = profile.FilterWheelSettings.FilterWheelFilters;
            var filter = new FilterInfo { Name = name, Position = (short)filters.Count, FilterType = hint };
            filters.Add(filter);
            return new SkyFlatFilter { Name = name, FilterId = filter.SkyFlatId, Minimum = 1, Maximum = 10, Count = 1 };
        }

        private Task<string> Run(SkyFlatFilter[] rows, SkyFlatRun? progress = null, CancellationToken token = default) =>
            controller.Run(options, rows, progress ?? new(), "twilight", "clear", null, null, token);

        private void VerifyPark(Times times) {
            telescope.Verify(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), times);
        }

        [TestCase("complete")]
        [TestCase("cancel")]
        [TestCase("error")]
        public async Task SessionClearsItsOwnProgressOnEveryExit(string exit) {
            using var cancel = new CancellationTokenSource();
            var messages = new List<ApplicationStatus>();
            var progress = new Mock<IProgress<ApplicationStatus>>();
            progress.Setup(p => p.Report(It.IsAny<ApplicationStatus>())).Callback<ApplicationStatus>(messages.Add);
            var item = new TwilightSkyFlatSession(controller);
            item.Filters.Add(new SkyFlatFilter { Count = 1 });
            mean = _ => {
                if (exit == "cancel") {
                    cancel.Cancel();
                }

                return exit == "error" ? double.NaN : 32768;
            };

            Func<Task> execute = () => item.Execute(progress.Object, cancel.Token);
            if (exit == "cancel") {
                await execute.Should().ThrowAsync<OperationCanceledException>();
            } else if (exit == "error") {
                await execute.Should().ThrowAsync<SequenceEntityFailedException>();
            } else {
                await execute();
                item.Result.Should().Contain("1/1");
            }

            var session = messages.Where(m => m.Source == Loc.Instance["LblSkyFlatSession"]).ToArray();
            session.First().Status.Should().NotBeNullOrEmpty();
            if (exit == "complete") {
                session[^2].Progress.Should().Be(1);
            }

            session.Last().Status.Should().BeNullOrEmpty();
            session.Last().Progress.Should().Be(-1);
        }

        private List<int> TrackDithers() {
            var pulses = new List<int>();
            mount.Connected = true;
            mount.CanPulseGuide = true;
            telescope.Setup(t => t.RegisterConsumer(It.IsAny<ITelescopeConsumer>()))
                .Callback<ITelescopeConsumer>(consumer => consumer.UpdateDeviceInfo(mount));
            telescope.Setup(t => t.PulseGuide(It.IsAny<GuideDirections>(), It.IsAny<int>()))
                .Callback(() => pulses.Add(captured.Count));
            profile.GuiderSettings.DitherRAOnly = true;
            profile.GuiderSettings.SettleTime = 0;
            profile.CameraSettings.PixelSize = 3.76;
            profile.TelescopeSettings.FocalLength = 2000;
            return pulses;
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task DitherIsOptionalAndOnlyFollowsSavedFrames(bool enabled) {
            var pulses = TrackDithers();
            options.Dither = enabled;
            mean = _ => captured.Count == 1 ? 16384 : 32768;

            await Run([new SkyFlatFilter { Minimum = 1, Count = 2 }]);

            captured.Should().HaveCount(3);
            pulses.Should().Equal(enabled ? new[] { 2 } : Array.Empty<int>());
        }

        [Test]
        public async Task DitherIntervalCountsConfirmedSavesAcrossFiltersAndIgnoresCloudRechecks() {
            var pulses = TrackDithers();
            options.AutomaticOrder = false;
            options.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            options.DitherInterval = 2;
            var first = AddFilter("First", null);
            var second = AddFilter("Second", null);
            first.Maximum = second.Maximum = 1;
            second.Count = 4;
            mean = _ => captured.Count == 3 ? 35500 : 30000;

            await Run([first, second]);

            first.Saved.Should().Be(1);
            second.Saved.Should().Be(4);
            captured.Should().HaveCount(6);
            pulses.Should().Equal(2, 5);
        }

        [TestCase(true, 1)]
        [TestCase(false, 3)]
        public async Task AutomaticDitherUsesSunAltitudeAtPreparationAndExcludesEquality(bool dawn, int afterCapture) {
            var pulses = TrackDithers();
            options.DitherStrategy = SkyFlatDitherStrategy.Automatic;
            options.DitherBelowSunAltitude = 5;
            options.Dawn = dawn;
            // The simulated Sun crosses 5° exactly when the second frame finishes.
            clock.Utc = Anchor.AddSeconds(-4);

            await Run([new SkyFlatFilter { Minimum = 1, Maximum = 1, Count = 4 }]);

            pulses.Should().Equal(afterCapture);
        }

        [Test]
        public async Task DitherIntervalSurvivesFailedWriteAndRetryWithoutDoubleCounting() {
            var pulses = TrackDithers();
            options.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            options.DitherInterval = 2;
            var row = new SkyFlatFilter { Count = 4 };
            var run = new SkyFlatRun();
            saves.SetupSequence(s => s.SaveAndWait(It.IsAny<IImageData>(), It.IsAny<Task<IRenderedImage>>(),
                It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask).ThrowsAsync(new IOException("write failed"))
                .Returns(Task.CompletedTask).Returns(Task.CompletedTask).Returns(Task.CompletedTask);

            Func<Task> attempt = () => Run([row], run);
            await attempt.Should().ThrowAsync<IOException>();
            row.Saved.Should().Be(1);
            pulses.Should().BeEmpty();
            await attempt();

            pulses.Should().Equal(3);
            row.Saved.Should().Be(4);
            run.DitherPending.Should().BeFalse();
        }

        [Test]
        public async Task InterruptedPreparationKeepsTheScheduledDitherUntilTheNextAttempt() {
            var pulses = TrackDithers();
            options.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            options.DitherInterval = 2;
            var row = new SkyFlatFilter { Count = 4 };
            var run = new SkyFlatRun();

            Task BeforeFrame(CancellationToken token) {
                if (row.Saved == 2) {
                    throw new IOException("interrupted before mount preparation");
                }

                return Task.CompletedTask;
            }

            Func<Task> attempt = () => controller.Run(options, [row], run, "test", null, null, null,
                CancellationToken.None, waitWhilePaused: BeforeFrame);
            await attempt.Should().ThrowAsync<IOException>();
            run.DitherPending.Should().BeTrue();
            pulses.Should().BeEmpty();

            await Run([row], run);

            pulses.Should().Equal(2);
            row.Saved.Should().Be(4);
            run.DitherPending.Should().BeFalse();
        }

        [Test]
        public void ValidateOnlyTheSelectedStrategyAndRequirePulseGuidingWhenNeeded() {
            var row = new SkyFlatFilter();
            options.DitherInterval = 0;
            options.DitherBelowSunAltitude = double.NaN;
            controller.Validate(options, [row]).Should().BeNull();
            options.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            controller.Validate(options, [row]).Should().Be(Loc.Instance["LblSkyFlatInvalidDitherInterval"]);
            options.DitherStrategy = SkyFlatDitherStrategy.Automatic;
            controller.Validate(options, [row]).Should().Be(Loc.Instance["LblSkyFlatInvalidDitherAltitude"]);
            options.DitherBelowSunAltitude = 91;
            controller.Validate(options, [row]).Should().Be(Loc.Instance["LblSkyFlatInvalidDitherAltitude"]);

            options.DitherBelowSunAltitude = options.LowerSunAltitude;
            controller.Validate(options, [row]).Should().BeNull();
            options.DitherBelowSunAltitude = 2;
            mount.Connected = true;
            controller.Validate(options, [row]).Should().Be(Loc.Instance["Lbl_SequenceItem_FlatDevice_SkyFlat_Validation_Dither_CannotPulseGuide"]);
            mount.CanPulseGuide = true;
            controller.Validate(options, [row]).Should().BeNull();
            options.DitherStrategy = (SkyFlatDitherStrategy)99;
            controller.Validate(options, [row]).Should().Be(Loc.Instance["LblSkyFlatInvalidSession"]);
        }

        // Both readings lie within the ADU tolerance, and the change exceeds the threshold after the twilight trend.
        [TestCase(30000, 35500)]
        [TestCase(35900, 30000)]
        public async Task SuspectInBandFrameIsRecheckedWithoutSavingOrTraining(double baseline, double cloud) {
            var row = new SkyFlatFilter { Minimum = 1, Maximum = 1, Count = 2 };
            mean = _ => captured.Count == 2 ? cloud : baseline;

            var display = new SkyFlatMonitor(clock, [row]);
            await controller.Run(options, [row], new(), "test", null, null, null, CancellationToken.None, monitor: display);

            captured.Should().HaveCount(3);
            row.Saved.Should().Be(2);
            display.Selected.Saved.Should().Be(2);
            display.Selected.Attempts.Select(x => x.Saved).Should().Equal(true, false, true);
            display.Selected.Attempts[1].CloudChange.Should().NotBeNull();
            display.Plot.Points.Select(x => x.Value).Should().Equal(baseline, cloud, baseline);
            display.Plot.Skipped.Single().Index.Should().Be(2);
            History.Observations.Select(x => x.Mean).Should().Equal(baseline, baseline);
            saves.Verify(s => s.SaveAndWait(It.IsAny<IImageData>(), It.IsAny<Task<IRenderedImage>>(),
                It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [TestCase(15, 3)]
        [TestCase(0, 2)]
        public async Task StableChangeNeedsOnlyOneConfirmationUnlessDetectionIsDisabled(int threshold, int exposures) {
            options.CloudThresholdPercent = threshold;
            mean = _ => captured.Count == 1 ? 30000 : 35500;

            await Run([new SkyFlatFilter { Minimum = 1, Maximum = 1, Count = 2 }]);

            captured.Should().HaveCount(exposures);
            History.Observations.Select(x => x.Mean).Should().Equal(30000, 35500);
        }

        [Test]
        public async Task CloudThresholdIsStrictAndUnstableReadingsStillNeedConfirmation() {
            await Run([new SkyFlatFilter { Minimum = 1, Count = 1 }]);
            var first = History.Observations.Single() with { Mean = 30000 };
            var check = new SkyFlatCloudCheck(15);
            check.SuspectChangePercent(first, null).Should().BeNull();

            var edge = first with { StartUtc = first.StartUtc.AddSeconds(1), Mean = 34500 };
            check.SuspectChangePercent(edge, null).Should().BeNull();
            var dip = edge with { StartUtc = edge.StartUtc.AddSeconds(45), Mean = 20000 };
            check.SuspectChangePercent(dip, null).Should().BeLessThan(-15);
            var jump = dip with { StartUtc = dip.StartUtc.AddSeconds(25), Mean = 28000 };
            check.SuspectChangePercent(jump, null).Should().BeGreaterThan(15);
            var stable = jump with { StartUtc = jump.StartUtc.AddSeconds(5) };
            check.SuspectChangePercent(stable, null).Should().BeNull();
        }

        [Test]
        public async Task CloudCheckAccountsForExposureAndSolarTrendAndForgetsStaleReadings() {
            await Run([new SkyFlatFilter { Minimum = 1, Count = 1 }]);
            var first = History.Observations.Single();
            var check = new SkyFlatCloudCheck(15);
            // pyobs §3.3.2, clear filter, 1x1. The fitted log exposure slope is -1.22421 per degree.
            var fit = new SkyFlatPrediction(first.SolarAltitude, first.Exposure, -1.22421);
            check.SuspectChangePercent(first, fit).Should().BeNull();
            var next = first with {
                StartUtc = first.StartUtc.AddSeconds(30),
                SolarAltitude = first.SolarAltitude - 0.15,
                Exposure = 1.5,
                Mean = first.Mean * 1.5 * Math.Exp(-1.22421 * 0.15)
            };
            check.SuspectChangePercent(next, fit).Should().BeNull();

            var later = next with { StartUtc = next.StartUtc.AddMinutes(2), Mean = 12000 };
            check.SuspectChangePercent(later, fit).Should().BeNull();
            var changedGain = later with { StartUtc = later.StartUtc.AddSeconds(1), Gain = 100, Mean = 32000 };
            check.SuspectChangePercent(changedGain, fit).Should().BeNull();
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SteadyTwilightIsNeitherMistakenForCloudNorOutrunByMetering(bool dawn) {
            // A first session with no history. Frames are far enough apart that the clear-sky change
            // between them exceeds both the cloud threshold and the ADU tolerance, so the cloud check
            // must confirm the trend and metering must carry corrections to the next shutter opening.
            options.Dawn = dawn;
            sunAmplitude = 60;
            const double slope = -1.22421; // pyobs §3.3.2, clear filter, 1x1, log exposure per degree.
            var site = SkyFlatSessionController.Site(profile);
            var row = new SkyFlatFilter { Minimum = 0.1, Maximum = 120, Count = 2 };
            mean = sequence => {
                var start = clock.Utc.AddSeconds(-(sequence.ExposureTime + 1));
                double required = 20 * Math.Exp(slope * (controller.Altitude(start, site) - 5));
                return Math.Min(65535, 32768 * sequence.ExposureTime / required);
            };

            // Download, settling and dithering add time between frames.
            Task Overhead(CancellationToken token) {
                clock.Utc = clock.Utc.AddSeconds(20);
                return Task.CompletedTask;
            }

            var display = new SkyFlatMonitor(clock, [row]);
            await controller.Run(options, [row], new(), "test", null, null, null, CancellationToken.None, Overhead, monitor: display);

            row.Saved.Should().Be(2);
            var attempts = display.Selected.Attempts;
            attempts.Count(x => x.CloudChange != null).Should().BeLessThanOrEqualTo(1);
            attempts.SkipWhile(x => x.Sample.Outcome != SkyFlatOutcome.Accepted)
                .Should().OnlyContain(x => x.Sample.Outcome == SkyFlatOutcome.Accepted);
        }

        [Test]
        public async Task RejectedReadingCorrectionFollowsTheFittedTwilightSlope() {
            const double slope = -1.22421;
            var row = new SkyFlatFilter { Minimum = 1, Maximum = 100, Count = 1 };
            await Run([row]);
            var sample = History.Observations.Single() with { Outcome = SkyFlatOutcome.TooDim, Exposure = 10, Mean = 65535 / 4.0, BitDepth = 16 };
            var camera = new CameraInfo { DeviceId = "camera", DefaultGain = -1, DefaultOffset = -1 };
            var candidate = new SkyFlatCandidate(row, null, camera, null,
                SkyFlatSessionController.Site(profile), options);

            // Before any fit, the correction follows the published twilight rate.
            candidate.Measured(sample, Anchor);
            candidate.Exposure(sample.SolarAltitude - 0.5).Should().BeApproximately(20 * Math.Exp(-0.5 * SkyFlatPrediction.PublishedSlope), 1e-9);

            candidate.UpdatePrediction([
                sample with { SolarAltitude = sample.SolarAltitude + 1, Exposure = 10 * Math.Exp(slope), StartUtc = sample.StartUtc.AddMinutes(-4) },
                sample with { SolarAltitude = sample.SolarAltitude + 0.5, Exposure = 10 * Math.Exp(slope / 2), StartUtc = sample.StartUtc.AddMinutes(-2) },
                sample
            ], sample.SessionId);
            candidate.Prediction.Slope.Should().BeApproximately(slope, 1e-9);
            candidate.Exposure(sample.SolarAltitude - 0.5).Should().BeApproximately(20 * Math.Exp(-0.5 * slope), 1e-9);
        }

        // Integrates the changing twilight while the shutter is open, as in Tyson & Gal (1993, AJ 105, 1206).
        private double IntegratedMean(CaptureSequence sequence, Func<double, double> required, double pedestal = 0) {
            var site = SkyFlatSessionController.Site(profile);
            var start = clock.Utc.AddSeconds(-(sequence.ExposureTime + 1));
            const int steps = 400;
            double step = sequence.ExposureTime / steps;
            double signal = 0;
            for (int i = 0; i < steps; i++) {
                var time = start.AddSeconds((i + 0.5) * step);
                signal += step / required(controller.Altitude(time, site));
            }

            return Math.Min(65535, pedestal + 32767.5 * signal);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MeteringCorrectionUsesTheSkyAveragedWhileTheShutterIsOpen(bool dawn) {
            // The sky changes by about 8% during a 30 s exposure. A correction from one long reading
            // to the next must compare the sky at the middle of each exposure, not at shutter opening.
            options.Dawn = dawn;
            options.CloudThresholdPercent = 0;
            sunAmplitude = 60;
            const double slope = -1.22421; // pyobs §3.3.2, clear filter, 1x1, log exposure per degree.
            // Dawn starts at the maximum exposure, so keep it short enough to read without saturating.
            double maximum = dawn ? 45 : 600;
            double transparency = 1;
            mean = sequence => IntegratedMean(sequence, altitude => 30 * Math.Exp(slope * (altitude - 5)) / transparency);
            await Run([new SkyFlatFilter { Minimum = 0.1, Maximum = maximum, Count = 4, Tolerance = 0.04 }]);

            // Haze on the next night halves the sky brightness, so the trained estimate needs one correction.
            transparency = 0.5;
            clock.Utc = Anchor.AddDays(1);
            var row = new SkyFlatFilter { Minimum = 0.1, Maximum = maximum, Count = 2, Tolerance = 0.04 };
            await Run([row]);

            row.Saved.Should().Be(2);
            var site = SkyFlatSessionController.Site(profile);
            var tonight = History.Observations.Where(x => x.StartUtc >= Anchor.AddDays(1)).OrderBy(x => x.StartUtc).ToArray();
            tonight.Select(x => x.Outcome).Should().Equal(SkyFlatOutcome.TooDim, SkyFlatOutcome.Accepted, SkyFlatOutcome.Accepted);
            History.Observations.Should().OnlyContain(x =>
                Math.Abs(x.SolarAltitude - controller.Altitude(x.StartUtc.AddSeconds(x.Exposure / 2), site)) < 1e-9);
        }

        [Test]
        public async Task MeteringScalesOnlyTheSkySignalAboveTheBiasPedestal() {
            // A 3000 ADU pedestal is 9% of the target. Scaling the raw mean of a short probe
            // as if it were all sky signal takes several extra probes to reach the target.
            options.CloudThresholdPercent = 0;
            const double slope = -1.22421;
            mean = sequence => IntegratedMean(sequence, altitude => 20 * Math.Exp(slope * (altitude - 5)), 3000);
            var row = new SkyFlatFilter { Minimum = 0.1, Maximum = 120, Count = 3 };

            await Run([row]);

            // The probe and the first correction differ tenfold in exposure, which measures the pedestal.
            row.Saved.Should().Be(3);
            var samples = History.Observations.OrderBy(x => x.StartUtc).ToArray();
            samples.Select(x => x.Outcome).Take(3).Should().Equal(SkyFlatOutcome.TooDim, SkyFlatOutcome.TooDim, SkyFlatOutcome.Accepted);
        }

        [Test]
        public void PedestalComesFromConsecutiveReadingsWithVeryDifferentExposures() {
            const double slope = -1.22421;
            var probe = new SkyFlatObservation(Guid.NewGuid(), Guid.Empty, "L", "camera", 35, -105, 0, false, 0, 0, 1, 1, 0,
                Anchor, 3, 75, 90, 0.5, 0.1, 120, 0.5, 2000 + 1000, 16, SkyFlatOutcome.TooDim, null);

            // Ten times the exposure 20 s later at dusk, after the sky has dimmed along the fitted slope.
            double signal = 1000 * 10 * Math.Exp(slope * 0.05);
            var next = probe with { StartUtc = Anchor.AddSeconds(20), SolarAltitude = 2.95, Exposure = 5, Mean = 2000 + signal };

            (SkyFlatPrediction.EstimatePedestal([probe, next], slope) * 65535).Should().BeApproximately(2000, 1e-6);
            var fit = SkyFlatPrediction.Fit([probe, next], probe.SessionId, 2000 / 65535.0);
            fit.At(2.95).Should().BeApproximately(5 * (32767.5 - 2000) / signal, 1e-9);

            SkyFlatPrediction.EstimatePedestal([probe, next with { Exposure = 1.5, Mean = 2000 + 3000 }], slope).Should().Be(0);
            SkyFlatPrediction.EstimatePedestal([probe, next with { StartUtc = Anchor.AddSeconds(61) }], slope).Should().Be(0);
            SkyFlatPrediction.EstimatePedestal([probe, next with { FilterId = Guid.NewGuid() }], slope).Should().Be(0);
            SkyFlatPrediction.EstimatePedestal([probe, next with { Mean = 65000 }], slope).Should().Be(0);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task FirstTwilightFollowsThePublishedSlopeUntilItsOwnFitHasOne(bool dawn) {
            // No training. Frames about 20 s apart change the sky by 5% each, and the fit needs readings
            // 0.15° apart before it has a slope. Treating the sky as static meanwhile lets frames drift out of tolerance.
            options.Dawn = dawn;
            options.CloudThresholdPercent = 0;
            const double slope = -1.22421; // pyobs §3.3.2, clear filter, 1x1, log exposure per degree.
            mean = sequence => IntegratedMean(sequence, altitude => 20 * Math.Exp(slope * (altitude - 5)));
            var row = new SkyFlatFilter { Minimum = 0.1, Maximum = 30, Count = 6 };

            await Run([row]);

            row.Saved.Should().Be(6);
            History.Observations.OrderBy(x => x.StartUtc).SkipWhile(x => x.Outcome != SkyFlatOutcome.Accepted)
                .Should().OnlyContain(x => x.Outcome == SkyFlatOutcome.Accepted);
        }

        [Test]
        public async Task SessionReachesAForecastStartBetweenClockTicks() {
            // A trained forecast puts the first probe at a solar-altitude crossing found to sub-millisecond
            // precision. Waiting for it must still advance the clock, which counts whole milliseconds.
            options.CloudThresholdPercent = 0;
            const double slope = -1.22421; // pyobs §3.3.2, clear filter, 1x1, log exposure per degree.
            mean = sequence => IntegratedMean(sequence, altitude => 0.25 * Math.Exp(slope * (altitude - 5)));
            await Run([new SkyFlatFilter { Minimum = 1, Maximum = 30, Count = 3 }]);

            clock.Utc = Anchor.AddDays(1);
            var row = new SkyFlatFilter { Minimum = 1, Maximum = 30, Count = 1 };
            using var hang = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Run([row], token: hang.Token);

            row.Saved.Should().Be(1);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ProbingStartsEarlyEnoughForATwilightThatOpensBeforeTheForecast(bool dawn) {
            // Tonight's window opens before the trained forecast: haze at dusk lets the minimum exposure reach
            // the target sooner, and a clearer dawn lets the maximum exposure do so. Probing must begin ahead of
            // the forecast opening, as pyobs does (Husser et al. 2022, section 3.3.2).
            options.Dawn = dawn;
            options.CloudThresholdPercent = 0;
            const double slope = -1.22421; // pyobs §3.3.2, clear filter, 1x1, log exposure per degree.
            double limit = dawn ? 30 : 1;
            double clear = dawn ? 120 : 0.25;
            double transparency = 1;
            mean = sequence => IntegratedMean(sequence, altitude => clear * Math.Exp(slope * (altitude - 5)) / transparency);
            await Run([new SkyFlatFilter { Minimum = 1, Maximum = 30, Count = 3 }]);

            transparency = dawn ? 1.5 : 0.6;
            clock.Utc = Anchor.AddDays(1);
            var row = new SkyFlatFilter { Minimum = 1, Maximum = 30, Count = 1 };
            await Run([row]);

            // The Sun altitude where the limiting exposure first reaches the target tonight.
            double opening = 5 + Math.Log(limit * transparency / clear) / slope;
            row.Saved.Should().Be(1);
            var accepted = History.Observations.Single(x => x.StartUtc >= Anchor.AddDays(1) && x.Outcome == SkyFlatOutcome.Accepted);
            Math.Abs(accepted.SolarAltitude - opening).Should().BeLessThan(0.15);
        }

        [Test]
        public async Task CorrectionBeyondTheExposureLimitIsClampedOnlyAfterFollowingTheTwilight() {
            // At dawn a reading too dim for the maximum can be in range by the next exposure.
            const double slope = -1.22421;
            options.Dawn = true;
            var row = new SkyFlatFilter { Minimum = 1, Maximum = 15, Count = 1 };
            await Run([row]);
            var sample = History.Observations.Single() with { Outcome = SkyFlatOutcome.TooDim, Exposure = 10, Mean = 65535 / 8.0, BitDepth = 16 };
            var camera = new CameraInfo { DeviceId = "camera", DefaultGain = -1, DefaultOffset = -1 };
            var candidate = new SkyFlatCandidate(row, null, camera, null, SkyFlatSessionController.Site(profile), options);
            candidate.UpdatePrediction([
                sample with { SolarAltitude = sample.SolarAltitude - 1, Exposure = 10 * Math.Exp(-slope), StartUtc = sample.StartUtc.AddMinutes(-4) },
                sample with { SolarAltitude = sample.SolarAltitude - 0.5, Exposure = 10 * Math.Exp(-slope / 2), StartUtc = sample.StartUtc.AddMinutes(-2) },
                sample
            ], sample.SessionId);

            candidate.Measured(sample, Anchor);

            candidate.Exposure(sample.SolarAltitude + 1).Should().BeApproximately(40 * Math.Exp(slope), 1e-9);
            candidate.Exposure(sample.SolarAltitude).Should().Be(15);
        }

        [Test]
        public void ContinuedTwilightTrendConfirmsASuspectReadingWithoutAFittedSlope() {
            var check = new SkyFlatCloudCheck(15);
            var reference = new SkyFlatObservation(Guid.NewGuid(), Guid.Empty, "L", "camera", 35, -105, 0, false, 0, 0, 1, 1, 0,
                Anchor, 3, 75, 90, 20, 0.1, 120, 0.5, 30000, 16, SkyFlatOutcome.Accepted, null);

            // A twilight much steeper than the published rate, so the published slope cannot explain it.
            const double slope = -2.5;
            SkyFlatObservation Next(SkyFlatObservation previous) => previous with {
                StartUtc = previous.StartUtc.AddSeconds(45),
                SolarAltitude = previous.SolarAltitude - 0.2,
                Mean = previous.Mean * Math.Exp(slope * 0.2)
            };

            check.SuspectChangePercent(reference, null).Should().BeNull();
            var suspect = Next(reference);
            check.SuspectChangePercent(suspect, null).Should().BeLessThan(-15);
            var confirmation = Next(suspect);
            check.SuspectChangePercent(confirmation, null).Should().BeNull();
            check.SuspectChangePercent(Next(confirmation), null).Should().BeNull();

            // A sudden step implies an implausible twilight slope and still needs a stable confirmation.
            var cloud = Next(confirmation) with { SolarAltitude = confirmation.SolarAltitude - 0.005, Mean = confirmation.Mean * 0.7 };
            var fresh = new SkyFlatCloudCheck(15);
            fresh.SuspectChangePercent(confirmation, null).Should().BeNull();
            fresh.SuspectChangePercent(cloud, null).Should().BeLessThan(-15);
            fresh.SuspectChangePercent(cloud with { StartUtc = cloud.StartUtc.AddSeconds(2), SolarAltitude = cloud.SolarAltitude - 0.005, Mean = cloud.Mean * 0.7 }, null)
                .Should().BeLessThan(-15);
        }

        [TestCase(-1)]
        [TestCase(101)]
        [TestCase(double.NaN)]
        public void InvalidCloudThresholdFailsPreflight(double threshold) {
            options.CloudThresholdPercent = threshold;
            controller.Validate(options, [new SkyFlatFilter()]).Should().Be(Loc.Instance["LblSkyFlatInvalidCloudThreshold"]);
        }

        [Test, NonParallelizable, SetCulture("en-US")]
        public async Task LogIncludesFrameDecisionsAndTheReturnedSummaryEvenAtTheDawnLimit() {
            // Initialize NINA's static logger before temporarily routing Serilog to memory.
            _ = Logger.IsEnabled(LogLevelEnum.INFO);
            var original = Serilog.Log.Logger;
            var sink = new Mock<Serilog.Core.ILogEventSink>();
            var messages = new List<string>();
            sink.Setup(s => s.Emit(It.IsAny<Serilog.Events.LogEvent>()))
                .Callback<Serilog.Events.LogEvent>(e => messages.Add(e.RenderMessage()));
            using var log = new Serilog.LoggerConfiguration().WriteTo.Sink(sink.Object).CreateLogger();
            Serilog.Log.Logger = log;
            try {
                var row = AddFilter("Blue", FilterType.Broadband);
                row.Minimum = row.Maximum = 1;
                row.Count = 2;
                mean = _ => captured.Count switch {
                    1 => 28000,
                    2 => 30000,
                    3 => 35500,
                    _ => 31000
                };

                var complete = await Run([row]);
                messages.Should().ContainSingle(m => m.Contains(complete));
                messages.Should().Contain(m => m.Contains("mean=28000.00 ADU") && m.Contains("TooDim"));
                messages.Should().Contain(m => m.Contains("mean=35500.00 ADU") && m.Contains("possible cloud"));
                messages.Should().Contain(m => m.Contains("filter=Blue") && m.Contains("mean=31000.00 ADU")
                    && m.Contains("target=32768.00 ADU") && m.Contains("[29491.20, 36044.80] ADU") && m.Contains("Accepted"));

                options.Dawn = true;
                row.Saved = 0;
                var partial = await controller.Run(options, [row], new(), "test", null, null, null, CancellationToken.None, _ => {
                    clock.Utc = Anchor.AddHours(2);
                    return Task.CompletedTask;
                });

                partial.Should().Contain("15°").And.Contain("Blue 0/2");
                messages.Should().ContainSingle(m => m.Contains(partial));
            } finally {
                Serilog.Log.Logger = original;
            }
        }

        [Test]
        public async Task ParkWaitsForAllFiltersAndHoldsSessionUntilTheMountFinishes() {
            mount.Connected = true;
            options.ParkAfterSession = true;
            var first = AddFilter("first", null);
            var second = AddFilter("second", null);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var parking = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Callback(() => started.SetResult())
                .Returns(parking.Task);

            var session = Run([first, second]);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.Saved.Should().Be(1);
            second.Saved.Should().Be(1);
            VerifyPark(Times.Once());
            session.IsCompleted.Should().BeFalse();

            options.ParkAfterSession = false;
            var next = Run([AddFilter("next", null)]);
            captured.Should().HaveCount(2);
            parking.SetResult(true);
            await session;
            await next;
            captured.Should().HaveCount(3);
            VerifyPark(Times.Once());
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task SequencerParksOnceAfterSuccessOrExhaustingRetries(bool recovers) {
            mount.Connected = true;
            History.ParkAfterSession = true;
            var item = new TwilightSkyFlatSession(controller) { Attempts = 3 };
            item.Filters.Add(new SkyFlatFilter { Count = 1 });
            var events = new List<string>();
            mean = _ => {
                events.Add("capture");
                return recovers && captured.Count == 2 ? 32768 : double.NaN;
            };
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => {
                    events.Add("park");
                    return true;
                });

            await item.Run(null, CancellationToken.None);

            if (recovers) {
                events.Should().Equal("capture", "capture", "park");
                item.Status.Should().Be(SequenceEntityStatus.FINISHED);
            } else {
                events.Should().Equal("capture", "capture", "capture", "park");
                item.Status.Should().Be(SequenceEntityStatus.FAILED);
            }
        }

        [Test]
        public async Task FailedParkFailsAnOtherwiseSuccessfulSessionWithoutLosingSavedFrames() {
            mount.Connected = true;
            options.ParkAfterSession = true;
            var row = new SkyFlatFilter { Count = 1 };
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            Func<Task> run = () => Run([row]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>().WithMessage(NINA.Core.Locale.Loc.Instance["LblSkyFlatParkFailed"]);
            row.Saved.Should().Be(1);
            VerifyPark(Times.Once());
        }

        [Test]
        public async Task ParkFailureDoesNotReplaceTheOriginalSaveError() {
            mount.Connected = true;
            options.ParkAfterSession = true;
            saves.Setup(s => s.SaveAndWait(It.IsAny<IImageData>(), It.IsAny<Task<IRenderedImage>>(),
                It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("disk unavailable"));
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("park failed"));

            Func<Task> run = () => Run([new SkyFlatFilter { Count = 1 }]);
            await run.Should().ThrowAsync<IOException>().WithMessage("disk unavailable");
            VerifyPark(Times.Once());
        }

        [TestCase(1)]
        [TestCase(2)]
        public async Task WheelDisconnectStillParksWhenTheLastAttemptCannotCapture(int attempts) {
            mount.Connected = true;
            options.ParkAfterSession = true;
            var item = new TwilightSkyFlatSession(controller) { Attempts = attempts, Options = options };
            item.Filters.Add(AddFilter("filter", null));
            mean = _ => {
                wheelInfo.Connected = false;
                wheel.Raise(w => w.Disconnected += null, wheel.Object, EventArgs.Empty);
                return 32768;
            };
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            await item.Run(null, CancellationToken.None);
            item.Status.Should().Be(SequenceEntityStatus.FAILED);
            captured.Should().ContainSingle();
            telescope.Verify(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(),
                It.Is<CancellationToken>(ct => !ct.IsCancellationRequested)), Times.Once);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task CancellationOrProfileChangeDoesNotStartAPark(bool userCancelled) {
            using var cancel = new CancellationTokenSource();
            mount.Connected = true;
            options.ParkAfterSession = true;
            mean = _ => {
                if (userCancelled) {
                    cancel.Cancel();
                } else {
                    profiles.Raise(p => p.ProfileChanged += null, EventArgs.Empty);
                }

                return 32768;
            };

            Func<Task> run = () => Run([new SkyFlatFilter()], token: cancel.Token);
            if (userCancelled) {
                await run.Should().ThrowAsync<OperationCanceledException>();
            } else {
                await run.Should().ThrowAsync<SequenceEntityFailedException>();
            }

            VerifyPark(Times.Never());
        }

        [Test]
        public async Task SavedProgressDoesNotAuthorizeParkingWhenResumeFailsPreflight() {
            mount.Connected = true;
            options.ParkAfterSession = true;
            var row = new SkyFlatFilter { Count = 1 };
            var progress = new SkyFlatRun { ArmedUtc = Anchor, ProfileId = profile.Id, Camera = "another camera" };

            Func<Task> resume = () => Run([row], progress);
            await resume.Should().ThrowAsync<SequenceEntityFailedException>();
            VerifyNoMotion();
        }

        [Test]
        public async Task ParkingRequiresAConnectedMountAndSkipsAnAlreadyParkedMount() {
            options.ParkAfterSession = true;
            var row = new SkyFlatFilter { Count = 1 };
            controller.Validate(options, [row]).Should().Be(NINA.Core.Locale.Loc.Instance["LblTelescopeNotConnected"]);

            mount.Connected = true;
            mount.AtPark = true;
            await Run([row]);
            row.Saved.Should().Be(1);
            VerifyPark(Times.Never());
        }

        [TestCase(false, "third", "unclassified", "first")]
        [TestCase(true, "first", "unclassified", "third")]
        public async Task TypeHintsChooseFirstProbesInBothDirections(bool dawn, string first, string second, string third) {
            options.Dawn = dawn;
            var clear = AddFilter("first", FilterType.Luminance);
            var narrow = AddFilter("third", FilterType.Narrowband);
            var unknown = AddFilter("unclassified", null);
            await Run([clear, narrow, unknown]);
            captured.Select(x => x.FilterType.Name).Should().Equal(first, second, third);
            History.Observations.Select(x => x.Note).Should().OnlyContain(x => x == "clear");
            History.Observations.Should().HaveCount(3);
            controller.Forecast(options, [clear]).Single().Nights.Should().Be(1);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ProbeAtTheExposureLimitDefersFiltersOfTypesThatCannotYetSucceed(bool dawn) {
            options.Dawn = dawn;
            var clear = AddFilter("L", FilterType.Luminance);
            var broad = AddFilter("B", FilterType.Broadband);
            var narrow = AddFilter("Ha", FilterType.Narrowband);
            var unknown = AddFilter("U", null);
            var opens = Anchor.AddMinutes(1);
            // Too bright at dusk and too dim at dawn for every filter until the window opens.
            mean = _ => clock.Utc < opens ? (dawn ? 0 : 65535) : 32768;

            await Run([clear, broad, narrow, unknown]);

            // Only the filter passing the least light at dusk, or the most at dawn, and the unclassified
            // filter are probed before the sky becomes usable.
            var probes = History.Observations.OrderBy(x => x.StartUtc).ToList();
            var opening = probes.FindIndex(x => x.Outcome == SkyFlatOutcome.Accepted);
            opening.Should().BeGreaterThan(2);
            probes.Take(opening).Select(x => x.FilterName).Distinct().Should().BeEquivalentTo(dawn ? "L" : "Ha", "U");
            new[] { clear, broad, narrow, unknown }.Should().OnlyContain(x => x.Saved == 1);
        }

        [Test]
        public async Task SameTypeOrShorterMinimumExposureDoesNotDeferOtherFilters() {
            var first = AddFilter("Ha", FilterType.Narrowband);
            var sameType = AddFilter("SII", FilterType.Narrowband);
            var shorter = AddFilter("L", FilterType.Luminance);
            shorter.Minimum = 0.5;
            var opens = Anchor.AddMinutes(1);
            mean = _ => clock.Utc < opens ? 65535 : 32768;

            await Run([first, sameType, shorter]);

            captured.Take(3).Select(x => x.FilterType.Name).Should().Equal("Ha", "SII", "L");
        }

        [Test]
        public async Task MonitorIncludesOutOfToleranceProbesAndFreezesAtCancellation() {
            var row = new SkyFlatFilter { Minimum = 1, Maximum = 10, Count = 4 };
            var display = new SkyFlatMonitor(clock, [row]);
            using var cancel = new CancellationTokenSource();
            options.CloudThresholdPercent = 0;
            mean = _ => captured.Count == 1 ? 16384 : 32768;
            Task BeforeNextFrame(CancellationToken token) {
                if (row.Saved == 2) {
                    cancel.Cancel();
                    token.ThrowIfCancellationRequested();
                }

                return Task.CompletedTask;
            }

            Func<Task> run = () => controller.Run(options, [row], new(), "test", null, null, null,
                cancel.Token, BeforeNextFrame, monitor: display);
            await run.Should().ThrowAsync<OperationCanceledException>();
            display.Selected.Saved.Should().Be(2);
            display.Selected.Attempts.Should().HaveCount(3);
            display.Plot.Skipped.Single().Index.Should().Be(1);
            display.Selected.Attempts[0].Decision.Should().Be(Loc.Instance["LblSkyFlatTooDim"]);
            var end = display.FinishUtc;
            end.Should().BeAfter(clock.Utc);
            clock.Utc = clock.Utc.AddSeconds(1);
            display.Tick();
            display.FinishUtc.Should().Be(end);
            display.Stop(Loc.Instance["LblSkyFlatCancelled"]);
            display.Projection.Should().BeNull();
            display.Active.Should().BeNull();
            display.Plot.Points.Should().HaveCount(3);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void MonitorPairsEveryTickWithTheSolarPositionAndClipsOnlyKnownWindows(bool dawn) {
            options.Dawn = dawn;
            var first = AddFilter("L", FilterType.Luminance);
            var other = AddFilter("Ha", FilterType.Narrowband);
            var rows = new[] { first, other };
            var display = new SkyFlatMonitor(clock, rows);
            var site = SkyFlatSessionController.Site(profile);
            double Sun(DateTime utc) => controller.Altitude(utc, site);

            clock.Utc = Anchor.AddHours(-2);
            var forecasts = controller.Forecast(options, rows).ToArray();
            var window = forecasts[0].Window;
            clock.Utc = Anchor;
            forecasts[0] = forecasts[0] with {
                // Both edges lie outside the default band of −12° to +15°.
                OpeningAltitude = dawn ? -20 : 25,
                ClosingAltitude = dawn ? 25 : -20
            };
            display.Start(window, Sun, forecasts);
            display.Tracks[0].Opening.Should().Be(window.StartUtc);
            display.Tracks[0].Closing.Should().Be(window.EndUtc);
            display.Tracks[1].Opening.Should().BeNull();
            display.Tracks[1].Closing.Should().BeNull();
            var ticks = display.Ticks(6).ToList();
            ticks.Should().HaveCount(7);
            ticks.First().Utc.Should().Be(window.StartUtc);
            ticks.Last().Utc.Should().Be(window.EndUtc);
            for (int i = 0; i < ticks.Count; i++) {
                var tick = ticks[i];
                display.Fraction(tick.Utc).Should().BeApproximately(i / 6.0, 1e-8);
                tick.Altitude.Should().BeApproximately(Sun(tick.Utc), 1e-8);
            }

            // The synthetic Sun is sinusoidal. Linear interpolation would give a different midpoint.
            ticks[3].Altitude.Should().NotBeApproximately((ticks[0].Altitude + ticks[6].Altitude) / 2, 1e-6);
            display.CurrentAltitude.Should().BeApproximately(Sun(clock.Utc), 1e-8);
        }

        [Test]
        public async Task DelayedSaveFailurePreservesOutstandingQuotaOnRetry() {
            var row = new SkyFlatFilter { Count = 2 };
            var run = new SkyFlatRun();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            saves.SetupSequence(s => s.SaveAndWait(It.IsAny<IImageData>(), It.IsAny<Task<IRenderedImage>>(),
                It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask).Returns(() => {
                    started.SetResult();
                    return write.Task;
                }).Returns(Task.CompletedTask);

            var display = new SkyFlatMonitor(clock, [row]);
            var session = controller.Run(options, [row], run, "test", null, null, null, CancellationToken.None, monitor: display);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            row.Saved.Should().Be(1);
            display.Selected.Saved.Should().Be(1);
            session.IsCompleted.Should().BeFalse();
            write.SetException(new IOException("disk unavailable"));
            Func<Task> finish = () => session;
            await finish.Should().ThrowAsync<IOException>();
            display.Selected.Saved.Should().Be(1);
            History.Observations.Should().ContainSingle();
            await Run([row], run);
            row.Saved.Should().Be(2);
            History.Observations.Should().HaveCount(2);
            captured.Should().HaveCount(3);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ConfirmedAdverseBoundaryEndsWithPartialQuota(bool dawn) {
            options.Dawn = dawn;
            options.ParkAfterSession = true;
            mount.Connected = true;
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            mean = _ => dawn ? 65535 : 0;
            var row = new SkyFlatFilter { Count = 4, Minimum = 1, Maximum = 1 };
            var summary = await Run([row]);
            summary.Should().Contain("0/4");
            VerifyPark(Times.Once());
            captured.Should().HaveCount(2);
            row.Saved.Should().Be(0);
            (History.Observations[1].StartUtc - History.Observations[0].StartUtc).TotalSeconds.Should().BeGreaterThanOrEqualTo(15);
        }

        [Test]
        public void UnmeasuredWindowUsesTheLocalizedUnknownLabel() {
            var forecast = controller.Forecast(options, [new SkyFlatFilter()]).Single();
            var unknown = NINA.Core.Locale.Loc.Instance["LblFlatDeviceUnknown"];
            forecast.Opening.Should().Be(unknown);
            forecast.Closing.Should().Be(unknown);
            forecast.Basis.Should().Be(unknown);
        }

        [Test]
        public async Task ReclassifiedOpaqueRowIsIgnoredInSavedSessionsAndForecasts() {
            var blocked = AddFilter("arbitrary A", FilterType.Broadband);
            var clear = AddFilter("opaque by name only", FilterType.Luminance);
            profile.FlatWizardSettings.FlatCount = 1;
            var item = new TwilightSkyFlatSession(controller);
            item.RefreshFilters();
            profile.FilterWheelSettings.FilterWheelFilters[0].FilterType = FilterType.Opaque;

            controller.Forecast(options, [blocked, clear]).Select(x => x.FilterId).Should().Equal(clear.FilterId);
            await item.Execute(null, CancellationToken.None);
            History.Observations.Should().OnlyContain(x => x.FilterId == clear.FilterId);
            captured.Should().ContainSingle();
            item.RefreshFilters();
            item.Filters.Select(x => x.FilterId).Should().Equal(clear.FilterId);

            profile.FilterWheelSettings.FilterWheelFilters[1].FilterType = FilterType.Opaque;
            item.ResetProgress();
            Func<Task> run = () => item.Execute(null, CancellationToken.None);
            await run.Should().ThrowAsync<SequenceItemSkippedException>();
            item.RefreshFilters();
            item.Filters.Should().BeEmpty();
            captured.Should().ContainSingle();
        }

        [Test]
        public async Task DisjointFilterWindowsCanReopenWithinOneSession() {
            var later = AddFilter("later", FilterType.Luminance);
            var now = AddFilter("now", FilterType.Narrowband);
            options.AutomaticOrder = false;
            mean = seq => seq.FilterType.Name == "later" && clock.Utc < Anchor.AddSeconds(15) ? 65535 : 32768;
            await Run([later, now]);
            captured.Select(x => x.FilterType.Name).Should().Equal("later", "now", "later");
            History.Observations.Count(x => x.Outcome == SkyFlatOutcome.Accepted).Should().Be(2);
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FailedGuideStopAllowsInitialSlewAndRecentering(bool throws) {
            var pulses = TrackDithers();
            options.DitherStrategy = SkyFlatDitherStrategy.EverySavedFrame;
            options.AutomaticPointing = true;
            mount.CanSlewAltAz = true;
            mount.Altitude = 10; // Keep the reported position off target to force a second slew.
            guider.Object.GetInfo().Connected = true;
            var stop = guider.Setup(g => g.StopGuiding(It.IsAny<CancellationToken>()));
            if (throws) {
                stop.ThrowsAsync(new IOException("Guider unavailable"));
            } else {
                stop.ReturnsAsync(false);
            }

            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var row = new SkyFlatFilter { Count = 2 };
            await Run([row]);

            guider.Verify(g => g.StopGuiding(It.IsAny<CancellationToken>()), Times.Exactly(2));
            telescope.Verify(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            pulses.Should().BeEmpty("the recentering slew replaces the scheduled dither");
            row.Saved.Should().Be(2);
        }

        [Test]
        public async Task ClearingTheFinishedSessionAlsoClearsTheWizardDisplays() {
            mount.Connected = true;
            mount.CanSlewAltAz = true;
            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var cleared = 0;
            var workflow = new SkyFlatWorkflow(controller, null, () => [], () => { }) { Cleared = () => cleared++ };
            workflow.SetProfile(profile.FlatWizardSettings);
            workflow.ClearMonitorCommand.CanExecute(null).Should().BeFalse();

            await workflow.Run([new SkyFlatFilter { Count = 1 }], "twilight", null, null, default);
            cleared.Should().Be(0);
            workflow.ClearMonitorCommand.Execute(null);

            workflow.Monitor.Should().BeNull();
            workflow.Result.Should().BeNull();
            cleared.Should().Be(1);
        }

        [Test]
        public async Task RepositioningAndDitheringAreReportedOnTheProgressBar() {
            var pulses = TrackDithers();
            options.DitherStrategy = SkyFlatDitherStrategy.EverySavedFrame;
            options.AutomaticPointing = true;
            mount.CanSlewAltAz = true;
            var slews = 0;
            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()))
                .Callback<TopocentricCoordinates, CancellationToken>((target, _) => {
                    slews++;
                    mount.Altitude = target.Altitude.Degree;
                    mount.Azimuth = target.Azimuth.Degree;
                })
                .ReturnsAsync(true);

            // The dither knocks the mount off the field, so the next preparation has to reposition.
            telescope.Setup(t => t.PulseGuide(It.IsAny<GuideDirections>(), It.IsAny<int>()))
                .Callback(() => {
                    pulses.Add(captured.Count);
                    mount.Altitude = 10;
                });
            var statuses = new List<ApplicationStatus>();
            var progress = new Mock<IProgress<ApplicationStatus>>();
            progress.Setup(p => p.Report(It.IsAny<ApplicationStatus>())).Callback<ApplicationStatus>(statuses.Add);

            await controller.Run(options, [new SkyFlatFilter { Count = 3 }], new(), "twilight", "clear", null, progress.Object, default);

            string source = Loc.Instance["LblSkyFlatSession"];
            string reposition = Loc.Instance["LblSkyFlatRepositioning"];
            string prefix = reposition[..reposition.IndexOf('{')];
            slews.Should().Be(2);
            pulses.Should().ContainSingle("the second frame keeps the field and dithers; the third repositions instead");
            statuses.Count(s => s.Source == source && s.Status?.StartsWith(prefix) == true).Should().Be(slews);
            statuses.Count(s => s.Source == source && s.Status == Loc.Instance["LblSkyFlatDithering"]).Should().Be(1);
        }

        [Test]
        public async Task CancellationWhileStoppingGuidingPreventsSlew() {
            using var cancel = new CancellationTokenSource();
            options.AutomaticPointing = true;
            mount.Connected = true;
            guider.Object.GetInfo().Connected = true;
            guider.Setup(g => g.StopGuiding(It.IsAny<CancellationToken>()))
                .Callback(() => cancel.Cancel())
                .ReturnsAsync(false);

            Func<Task> run = () => Run([new SkyFlatFilter()], token: cancel.Token);
            await run.Should().ThrowAsync<OperationCanceledException>();
            VerifyNoMotion();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task SlewCompletesBeforeAnyProbeAndFailureStopsSession(bool native) {
            options.AutomaticPointing = true;
            mount.Connected = true;
            mount.CanSlewAltAz = native;
            var slew = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>())).Returns(slew.Task);
            telescope.Setup(t => t.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>())).Returns(slew.Task);
            var session = Run([new SkyFlatFilter { Count = 1 }]);
            captured.Should().BeEmpty();
            session.IsCompleted.Should().BeFalse();
            slew.SetResult(false);
            Func<Task> finish = () => session;
            await finish.Should().ThrowAsync<SequenceEntityFailedException>();
            telescope.Verify(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()), native ? Times.Once() : Times.Never());
            captured.Should().BeEmpty();
        }

        private void ConfigureParkedMount() {
            options.AutomaticPointing = true;
            options.UnparkBeforeSlew = true;
            options.OfferToOpenShutter = true;
            mount.Connected = true;
            mount.AtPark = true;
            mount.CanSlewAltAz = true;
            enclosure.Connected = true;
            enclosure.CanSetShutter = true;
            enclosure.ShutterStatus = ShutterState.ShutterClosed;
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FirstSlewWaitsForConfirmedShutterAndUnpark(bool monitorConnected) {
            ConfigureParkedMount();
            monitor.Connected = monitorConnected;
            monitor.IsSafe = monitorConnected;
            var actions = new List<string>();
            confirmOpenShutter.Setup(p => p(It.IsAny<CancellationToken>())).Returns(() => {
                actions.Add("confirm");
                return true;
            });
            dome.Setup(d => d.OpenShutter(It.IsAny<CancellationToken>())).ReturnsAsync(() => {
                actions.Add("open");
                enclosure.ShutterStatus = ShutterState.ShutterOpen;
                return true;
            });
            telescope.Setup(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => {
                actions.Add("unpark");
                mount.AtPark = false;
                return true;
            });
            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((TopocentricCoordinates target, CancellationToken _) => {
                    actions.Add("slew");
                    mount.Altitude = target.Altitude.Degree;
                    mount.Azimuth = target.Azimuth.Degree;
                    return true;
                });

            await Run([new SkyFlatFilter { Count = 2 }]);
            actions.Should().Equal("confirm", "open", "unpark", "slew");
            VerifyPark(Times.Never());
            captured.Should().HaveCount(2);
        }

        [TestCase(false, true, true, ShutterState.ShutterClosed)]
        [TestCase(true, false, true, ShutterState.ShutterClosed)]
        [TestCase(true, true, false, ShutterState.ShutterClosed)]
        [TestCase(true, true, true, ShutterState.ShutterClosing)]
        [TestCase(true, true, true, ShutterState.ShutterOpening)]
        [TestCase(true, true, true, ShutterState.ShutterError)]
        public async Task UnavailableShutterOrDisabledOptionBlocksParkedSlew(bool unpark, bool offer, bool controllable, ShutterState state) {
            ConfigureParkedMount();
            options.UnparkBeforeSlew = unpark;
            options.OfferToOpenShutter = offer;
            enclosure.CanSetShutter = controllable;
            enclosure.ShutterStatus = state;

            Func<Task> run = () => Run([new SkyFlatFilter()]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>();
            VerifyNoMotion();
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task UnsafeConditionsOrShutterInterlocksPreventPrompt(bool requireMonitor, bool requirePark) {
            ConfigureParkedMount();
            profile.DomeSettings.RefuseUnsafeShutterOpenSansSafetyDevice = requireMonitor;
            profile.DomeSettings.RefuseUnsafeShutterMove = requirePark;
            monitor.Connected = !requireMonitor;
            monitor.IsSafe = requirePark;
            mount.AtPark = !requirePark;

            Func<Task> run = () => Run([new SkyFlatFilter()]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>();
            VerifyNoMotion();
        }

        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task DeclineOrUnsafeAnswerBlocksShutterAndMount(bool answer, bool stillSafe) {
            ConfigureParkedMount();
            monitor.Connected = true;
            monitor.IsSafe = true;
            confirmOpenShutter.Setup(p => p(It.IsAny<CancellationToken>())).Returns(() => {
                monitor.IsSafe = stillSafe;
                return answer;
            });

            Func<Task> run = () => Run([new SkyFlatFilter()]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>();
            confirmOpenShutter.Verify(p => p(It.IsAny<CancellationToken>()), Times.Once);
            VerifyNoMotion();
        }

        private void VerifyNoMotion() {
            VerifyPark(Times.Never());
            dome.Verify(d => d.OpenShutter(It.IsAny<CancellationToken>()), Times.Never);
            telescope.Verify(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
            VerifyNoSlew();
        }

        private void VerifyNoSlew() {
            telescope.Verify(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()), Times.Never);
            telescope.Verify(t => t.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>()), Times.Never);
            captured.Should().BeEmpty();
        }

        [TestCase(false, true, true)]
        [TestCase(true, false, true)]
        [TestCase(true, true, false)]
        public async Task ShutterFailureOrUnsafeWeatherAfterOpeningPreventsUnpark(bool succeeded, bool opened, bool safe) {
            ConfigureParkedMount();
            monitor.Connected = true;
            monitor.IsSafe = true;
            confirmOpenShutter.Setup(p => p(It.IsAny<CancellationToken>())).Returns(true);
            dome.Setup(d => d.OpenShutter(It.IsAny<CancellationToken>())).ReturnsAsync(() => {
                monitor.IsSafe = safe;
                enclosure.ShutterStatus = opened ? ShutterState.ShutterOpen : ShutterState.ShutterClosed;
                return succeeded;
            });

            Func<Task> run = () => Run([new SkyFlatFilter()]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>();
            dome.Verify(d => d.OpenShutter(It.IsAny<CancellationToken>()), Times.Once);
            telescope.Verify(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
            VerifyNoSlew();
        }

        [TestCase(false, false, true)]
        [TestCase(true, true, true)]
        [TestCase(true, false, false)]
        public async Task FailedUnparkOrUnsafeWeatherAfterUnparkingPreventsSlew(bool succeeded, bool parked, bool safe) {
            ConfigureParkedMount();
            monitor.Connected = true;
            monitor.IsSafe = true;
            enclosure.ShutterStatus = ShutterState.ShutterOpen;
            telescope.Setup(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => {
                mount.AtPark = parked;
                monitor.IsSafe = safe;
                return succeeded;
            });

            Func<Task> run = () => Run([new SkyFlatFilter()]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>();
            telescope.Verify(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Once);
            VerifyNoSlew();
        }

        [Test]
        public async Task CurrentPointingIgnoresAutomaticUnparkAndShutterOptions() {
            ConfigureParkedMount();
            options.AutomaticPointing = false;
            enclosure.Connected = false;

            await Run([new SkyFlatFilter { Count = 1 }]);
            captured.Should().ContainSingle();
            telescope.Verify(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Never);

            options.Dither = true;
            Func<Task> dither = () => Run([new SkyFlatFilter()]);
            await dither.Should().ThrowAsync<SequenceEntityFailedException>();
            captured.Should().ContainSingle();
            confirmOpenShutter.VerifyNoOtherCalls();
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task LaterParkOrShutterClosureStopsTheSession(bool parked) {
            ConfigureParkedMount();
            options.ParkAfterSession = true;
            mount.AtPark = false;
            enclosure.ShutterStatus = ShutterState.ShutterOpen;
            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            mean = _ => {
                mount.AtPark = parked;
                enclosure.ShutterStatus = parked ? ShutterState.ShutterOpen : ShutterState.ShutterClosed;
                return 32768;
            };

            Func<Task> run = () => Run([new SkyFlatFilter { Count = 2 }]);
            await run.Should().ThrowAsync<SequenceEntityFailedException>();
            VerifyPark(Times.Never());
            dome.Verify(d => d.OpenShutter(It.IsAny<CancellationToken>()), Times.Never);
            telescope.Verify(t => t.UnparkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()), Times.Never);
            captured.Should().ContainSingle();
        }

        [Test]
        public async Task CancelledShutterPromptCannotAuthorizeMotion() {
            ConfigureParkedMount();
            using var cancel = new CancellationTokenSource();
            confirmOpenShutter.Setup(p => p(It.IsAny<CancellationToken>())).Returns((CancellationToken token) => {
                cancel.Cancel();
                token.IsCancellationRequested.Should().BeTrue();
                return true;
            });

            Func<Task> run = () => Run([new SkyFlatFilter()], token: cancel.Token);
            await run.Should().ThrowAsync<OperationCanceledException>();
            VerifyNoMotion();
        }

        [Test]
        public async Task MisalignedFollowingDomePreventsExposureAtCurrentPointing() {
            enclosure.Connected = true;
            enclosure.CanSetAzimuth = true;
            dome.SetupGet(d => d.IsFollowingScope).Returns(true);
            var aligning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dome.Setup(d => d.WaitForDomeSynchronization(It.IsAny<CancellationToken>())).Returns(aligning.Task);
            var session = Run([new SkyFlatFilter()]);
            captured.Should().BeEmpty();
            session.IsCompleted.Should().BeFalse();
            aligning.SetResult();
            Func<Task> finish = () => session;
            await finish.Should().ThrowAsync<SequenceEntityFailedException>();
            captured.Should().BeEmpty();
        }

        [Test]
        public async Task InterruptedSessionCannotResumeAgainstAnotherProfile() {
            var run = new SkyFlatRun();
            var row = new SkyFlatFilter { Count = 1 };
            await Run([row], run);
            profile.Id = Guid.NewGuid();
            Func<Task> resume = () => Run([row], run);
            await resume.Should().ThrowAsync<SequenceEntityFailedException>();
            captured.Should().ContainSingle();
        }

        [Test]
        public async Task TrainingAndStableFilterIdentitySurviveProfileSerialization() {
            var row = AddFilter("my filter", FilterType.Broadband);
            await Run([row]);
            T RoundTrip<T>(T value) {
                using var stream = new MemoryStream();
                var serializer = new DataContractSerializer(typeof(T));
                serializer.WriteObject(stream, value);
                stream.Position = 0;
                return (T)serializer.ReadObject(stream)!;
            }

            History.UnparkBeforeSlew = true;
            History.OfferToOpenShutter = true;
            History.ParkAfterSession = true;
            History.LowerSunAltitude = -12;
            History.UpperSunAltitude = 0;
            History.DitherStrategy = SkyFlatDitherStrategy.Automatic;
            History.DitherBelowSunAltitude = -2.5;
            History.DitherInterval = 7;
            History.CloudThresholdPercent = 0;
            var restored = RoundTrip((FlatWizardSettings)profile.FlatWizardSettings);
            restored.SkyFlats.UnparkBeforeSlew.Should().BeTrue();
            restored.SkyFlats.OfferToOpenShutter.Should().BeTrue();
            restored.SkyFlats.ParkAfterSession.Should().BeTrue();
            restored.SkyFlats.Observations.Should().Equal(History.Observations);
            restored.SkyFlats.LowerSunAltitude.Should().Be(-12);
            restored.SkyFlats.UpperSunAltitude.Should().Be(0);
            restored.SkyFlats.CloudThresholdPercent.Should().Be(0);
            restored.SkyFlats.Dither.Should().BeTrue();
            restored.SkyFlats.DitherStrategy.Should().Be(SkyFlatDitherStrategy.Automatic);
            restored.SkyFlats.DitherBelowSunAltitude.Should().Be(-2.5);
            restored.SkyFlats.DitherInterval.Should().Be(7);
            var f = RoundTrip(profile.FilterWheelSettings.FilterWheelFilters.Single());
            f.Name = "new name";
            f.SkyFlatId.Should().Be(row.FilterId);
            f.FilterType.Should().Be(FilterType.Broadband);
            var wheelSettings = (FilterWheelSettings)profile.FilterWheelSettings;
            wheelSettings.UseOpaqueFilterForDarkAndBias.Should().BeFalse();
            wheelSettings.UseOpaqueFilterForDarkAndBias = true;
            wheelSettings.FilterWheelFilters[0].FilterType = FilterType.Opaque;
            var restoredWheel = RoundTrip(wheelSettings);
            restoredWheel.UseOpaqueFilterForDarkAndBias.Should().BeTrue();
            restoredWheel.FilterWheelFilters.Single().IsOpaque.Should().BeTrue();

            restored.SkyFlats.Forget(f.SkyFlatId);
            restored.SkyFlats.Observations.Should().BeEmpty();
        }

        [Test]
        public void SequenceCloneAndResetUseFreshCountsAndIndependentOptions() {
            History.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            History.DitherInterval = 5;
            History.DitherBelowSunAltitude = -1;
            var item = new TwilightSkyFlatSession(controller);
            item.Options.DitherInterval.Should().Be(5);
            item.Options.DitherInterval = 4;
            History.DitherInterval.Should().Be(5);
            item.RefreshFilters();
            item.Filters[0].Saved = 5;
            item.Options.Dawn = true;
            item.Options.UnparkBeforeSlew = true;
            item.Options.OfferToOpenShutter = true;
            item.Options.ParkAfterSession = true;
            item.Options.CloudThresholdPercent = 12;
            item.RunProgress.DitherPending = true;
            var clone = (TwilightSkyFlatSession)item.Clone();
            clone.Options.CloudThresholdPercent.Should().Be(12);
            clone.Options.Dither.Should().BeTrue();
            clone.Options.DitherStrategy.Should().Be(SkyFlatDitherStrategy.EveryNSavedFrames);
            clone.Options.DitherInterval.Should().Be(4);
            clone.Options.DitherBelowSunAltitude.Should().Be(-1);
            clone.RunProgress.DitherPending.Should().BeFalse();
            clone.Options.Dawn.Should().BeTrue();
            clone.Options.UnparkBeforeSlew.Should().BeTrue();
            clone.Options.OfferToOpenShutter.Should().BeTrue();
            clone.Options.ParkAfterSession.Should().BeTrue();
            clone.Options.Should().NotBeSameAs(item.Options);
            clone.Filters[0].Saved.Should().Be(0);
            clone.RunProgress.Id.Should().NotBe(item.RunProgress.Id);
            item.ResetProgress();
            item.RunProgress.DitherPending.Should().BeFalse();
            item.Options.DitherInterval.Should().Be(4);
            item.Options.ParkAfterSession.Should().BeTrue();
            item.Filters[0].Saved.Should().Be(0);
        }

        [Test, NonParallelizable]
        public async Task CancellingWhilePausedLeavesTheWizardReadyForAnotherRun() {
            var directory = Directory.CreateTempSubdirectory();
            try {
                profile.ImageFileSettings.FilePath = directory.FullName;
                profile.FlatWizardSettings.FlatCount = 1;
                mount.Connected = true;
                mount.CanSlewAltAz = true;
                telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(true);
                using var wizard = FlatWizardTestFactory.Create(profiles.Object, mount: telescope.Object,
                    preview: imaging.Object, skySessions: controller);
                wizard.FlatWizardMode = FlatWizardMode.SKYFLAT;
                wizard.PauseFlatExposureSequenceCommand.Execute(null);
                var run = wizard.StartFlatSequenceCommand.ExecuteAsync(null);
                run.IsCompleted.Should().BeFalse();
                wizard.CancelFlatExposureSequenceCommand.Execute(null);
                await run.WaitAsync(TimeSpan.FromSeconds(5));

                wizard.IsPaused.Should().BeFalse();
                captured.Should().BeEmpty();
                var cancelled = wizard.Sky.Monitor;
                cancelled.Running.Should().BeFalse();
                cancelled.Status.Should().Be(Loc.Instance["LblSkyFlatCancelled"]);
                await wizard.StartFlatSequenceCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
                wizard.Sky.Monitor.Should().NotBeSameAs(cancelled);
                wizard.Sky.Monitor.Selected.Saved.Should().Be(1);
                wizard.Sky.Result.Should().Contain("1/1");
            } finally {
                directory.Delete(true);
            }
        }

        [Test, NonParallelizable]
        public async Task WizardRejectsUncheckedFiltersBeforeStartingASkySession() {
            profile.FilterWheelSettings.FilterWheelFilters.Add(new FilterInfo("Red", 0, 0) { FilterType = FilterType.Broadband });
            profile.FilterWheelSettings.FilterWheelFilters.Add(new FilterInfo("Ha", 0, 1) { FilterType = FilterType.Narrowband });
            var directory = Directory.CreateTempSubdirectory();
            try {
                profile.ImageFileSettings.FilePath = directory.FullName;
                using var wizard = FlatWizardTestFactory.Create(profiles.Object, skySessions: controller);
                wizard.FlatWizardMode = FlatWizardMode.SKYFLAT;
                wizard.MultiFilterTab = 1;
                profiles.Invocations.Clear();

                var started = await wizard.StartFlatMagic(wizard.Filters, default);

                started.Should().BeFalse();
                profiles.VerifyAdd(p => p.LocationChanged += It.IsAny<EventHandler>(), Times.Never);
            } finally {
                directory.Delete(true);
            }
        }

        [Test, NonParallelizable]
        public async Task WizardAndSequencerUseTheSameFilterChoicesAndTraining() {
            AddFilter("opaque", FilterType.Narrowband);
            AddFilter("clear", FilterType.Luminance);
            AddFilter("light blocker", FilterType.Opaque);
            foreach (var filter in profile.FilterWheelSettings.FilterWheelFilters) {
                filter.FlatWizardFilterSettings = new FlatWizardFilterSettings { MinFlatExposureTime = 1, MaxFlatExposureTime = 10 };
            }

            profile.FlatWizardSettings.FlatCount = 1;
            mount.Connected = true;
            mount.CanSlewAltAz = true;
            telescope.Setup(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((TopocentricCoordinates target, CancellationToken _) => {
                    mount.Azimuth = target.Azimuth.Degree;
                    mount.Altitude = target.Altitude.Degree;
                    return true;
                });
            History.AutomaticOrder = true;
            History.ParkAfterSession = true;
            telescope.Setup(t => t.ParkTelescope(It.IsAny<IProgress<ApplicationStatus>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var directory = Directory.CreateTempSubdirectory();
            profile.ImageFileSettings.FilePath = directory.FullName;
            var panel = new Mock<IFlatDeviceMediator>();
            var preview = CreateImagingMediator();
            using var wizard = FlatWizardTestFactory.Create(profiles.Object, wheel: wheel.Object, mount: telescope.Object,
                device: panel.Object, preview: preview.Object, skySessions: controller);
            wizard.FlatWizardMode = FlatWizardMode.SKYFLAT;
            wizard.MultiFilterTab = 1;
            wizard.Filters[0].IsChecked = true;
            profile.FilterWheelSettings.FilterWheelFilters.Add(new FilterInfo("extra slot", 0, 3));
            wizard.Filters[0].IsChecked.Should().BeTrue();
            profile.FilterWheelSettings.FilterWheelFilters.RemoveAt(profile.FilterWheelSettings.FilterWheelFilters.Count - 1);
            wizard.Filters[0].IsChecked.Should().BeTrue();

            var importedFilters = new ObserveAllCollection<FilterInfo>();
            foreach (var filter in profile.FilterWheelSettings.FilterWheelFilters) {
                importedFilters.Add(filter);
            }

            var importedSlot = new FilterInfo("imported slot", 0, 4);
            importedFilters.Add(importedSlot);
            profile.FilterWheelSettings.FilterWheelFilters = importedFilters;
            wizard.FilterInfos.Should().Contain(importedSlot);
            importedFilters.Remove(importedSlot);
            wizard.FilterInfos.Should().NotContain(importedSlot);
            wizard.FilterInfos.Select(f => f.Name).Should().Equal("opaque", "clear");
            var blocker = profile.FilterWheelSettings.FilterWheelFilters.Last();
            blocker.FilterType = null;
            wizard.FilterInfos.Should().Contain(blocker);
            blocker.FilterType = FilterType.Opaque;
            wizard.FilterInfos.Should().NotContain(blocker);
            foreach (var row in wizard.Filters) {
                row.IsChecked = true;
            }

            var uncheckedFilter = new FilterInfo("Red", 0, 3) { FilterType = FilterType.Broadband };
            profile.FilterWheelSettings.FilterWheelFilters.Add(uncheckedFilter);

            try {
                (await wizard.StartFlatMagic(wizard.Filters, new Nito.AsyncEx.PauseTokenSource().Token)).Should().BeTrue();
                imaging.Invocations.Should().BeEmpty();
                var evening = History.Observations.ToArray();
                evening.Should().OnlyContain(x => x.AutomaticPointing);
                telescope.Verify(t => t.SlewToTopocentricCoordinates(It.IsAny<TopocentricCoordinates>(), It.IsAny<CancellationToken>()), Times.Once);
                evening.Select(x => x.FilterName).Should().Equal("opaque", "clear");
                wizard.Sky.Result.Should().Contain("1/1");
                VerifyPark(Times.Once());
                wizard.Sky.Forecast.Should().HaveCount(2).And.OnlyContain(row => row.Nights == 1);
                var display = wizard.Sky.Monitor;
                display.Tracks.Should().HaveCount(2).And.OnlyContain(track => track.Saved == 1);
                display.Running.Should().BeFalse();
                display.Status.Should().Be(wizard.Sky.Result);
                wizard.Sky.ClearMonitorCommand.Execute(null);
                wizard.Sky.Monitor.Should().BeNull();
                History.Observations.Should().HaveCount(2);
                wizard.Sky.RefreshForecastCommand.Execute(null);
                wizard.Sky.Monitor.IsForecast.Should().BeTrue();
                wizard.Sky.SetProfile(null);
                wizard.Sky.Monitor.Should().BeNull();
                History.AutomaticPointing.Should().BeFalse();
                panel.Invocations.Select(x => x.Method.Name).Should().OnlyContain(x => x == "RegisterConsumer");

                foreach (var sample in evening) {
                    History.Forget(sample.FilterId);
                }

                clock.Utc = Anchor;
                var item = new TwilightSkyFlatSession(controller);
                item.RefreshFilters();
                item.Filters.Single(row => row.FilterId == uncheckedFilter.SkyFlatId).Enabled = false;
                await item.Execute(null, CancellationToken.None);
                VerifyPark(Times.Exactly(2));
                History.Observations.Select(x => (x.FilterId, x.Exposure, x.Mean, x.Outcome))
                    .Should().Equal(evening.Select(x => (x.FilterId, x.Exposure, x.Mean, x.Outcome)));
            } finally {
                directory.Delete(true);
            }
        }

        [Test]
        public async Task CurrentSessionMeasurementsOverrideEarlierThroughputEstimates() {
            var row = AddFilter("same glass", FilterType.Broadband);
            await Run([row]);
            var seed = History.Observations.Single();
            var prior = Guid.NewGuid();
            var current = Guid.NewGuid();
            var samples = Enumerable.Range(0, 4).Select(i => seed with {
                SessionId = prior, StartUtc = Anchor.AddDays(-1).AddMinutes(i),
                SolarAltitude = -i, Exposure = Math.Exp(0.6 * i)
            }).Append(seed with { SessionId = current, SolarAltitude = -2, Exposure = 8 });
            var fit = SkyFlatPrediction.Fit(samples, current);
            fit.Slope.Should().BeApproximately(-0.6, 1e-6);
            fit.At(-2).Should().BeApproximately(8, 0.01);
            fit.At(-3).Should().BeGreaterThan(8);
        }

        // A twilight whose log exposure slope eases from about -1.1 per degree at -4.5° to -0.2 per degree at +1.5°,
        // as on the Krypton dawn of 2026-12-15. Returns the log exposure relative to 0°.
        private static double EasingTwilight(double altitude) => -0.42 * altitude + 0.08 * altitude * altitude;

        private static SkyFlatCandidate Candidate(SkyFlatFilter row, FilterInfo filter, ObserverInfo site, SkyFlatSessionOptions options) =>
            new(row, filter, new CameraInfo { DeviceId = "camera", DefaultGain = -1, DefaultOffset = -1 }, filter == null ? null : "wheel", site, options);

        [Test]
        public async Task FilterReturningAfterSunriseFollowsTheTwilightRateMeasuredThroughOtherFilters() {
            // L was too dim at its 1 s limit at -4.0° and came back at 0°. One slope fitted to earlier twilights after
            // sunrise predicted 0.99 s, where 0.079 s was needed, and the first four frames were rejected as too bright.
            options.Dawn = true;
            var row = new SkyFlatFilter { Minimum = 0.01, Maximum = 1, Count = 1 };
            await Run([row]);
            var seed = History.Observations.Single();
            var fullScale = Math.Pow(2, seed.BitDepth) - 1;
            var tonight = Guid.NewGuid();
            var earlier = Guid.NewGuid();
            var start = Anchor.AddDays(1);

            SkyFlatObservation Flat(Guid session, Guid filter, DateTime time, double altitude, double needed) => seed with {
                SessionId = session, FilterId = filter, StartUtc = time, SolarAltitude = altitude,
                Exposure = needed, Mean = seed.Target * fullScale, Outcome = SkyFlatOutcome.Accepted
            };

            var observations = new List<SkyFlatObservation>();
            // An earlier dawn measured L only after sunrise, where the twilight changes slowly.
            for (int i = 0; i <= 15; i++) {
                double altitude = 0.5 + 0.1 * i;
                observations.Add(Flat(earlier, seed.FilterId, Anchor.AddSeconds(30 * i), altitude, 0.079 * Math.Exp(EasingTwilight(altitude))));
            }

            // Tonight B and then OIII were metered while L waited.
            var blue = Guid.NewGuid();
            var oxygen = Guid.NewGuid();
            for (int i = 0; i <= 15; i++) {
                double altitude = -5 + 0.1 * i;
                observations.Add(Flat(tonight, blue, start.AddSeconds(30 * i), altitude, 4 * Math.Exp(EasingTwilight(altitude))));
            }

            double lAltitude = -4.04;
            double lNeeded = 0.079 * Math.Exp(EasingTwilight(lAltitude));
            observations.Add(seed with {
                SessionId = tonight, StartUtc = start.AddSeconds(500), SolarAltitude = lAltitude, Exposure = 1,
                Mean = seed.Target * fullScale / lNeeded, Outcome = SkyFlatOutcome.TooDim
            });
            for (int i = 0; i <= 25; i++) {
                double altitude = -2.7 + 0.1 * i;
                observations.Add(Flat(tonight, oxygen, start.AddSeconds(600 + 30 * i), altitude, 20 * Math.Exp(EasingTwilight(altitude))));
            }

            var candidate = Candidate(row, null!, SkyFlatSessionController.Site(profile), options);
            candidate.UpdatePrediction([.. observations], tonight);

            candidate.Pedestal.Should().Be(0);
            candidate.Prediction.At(0).Should().BeApproximately(0.079, 0.079 * 0.1);
            candidate.Prediction.SlopeAt(-4.5).Should().BeApproximately(-0.42 + 0.16 * -4.5, 0.05);
            candidate.Prediction.SlopeAt(1.5).Should().BeApproximately(-0.42 + 0.16 * 1.5, 0.05);
            candidate.Prediction.At(candidate.Prediction.AltitudeAt(0.05)).Should().BeApproximately(0.05, 1e-9);
        }

        [Test]
        public async Task LatestReadingAnchorsTheFitOverAnOlderReadingFarAlongTheTwilight() {
            // G was accepted at 0.118 s at +2.27°. Its next frame was predicted at the 1 s limit because a 1 s reading at
            // -3.77°, 33 minutes earlier, was carried along a shallow slope and was the upper of the two anchors.
            options.Dawn = true;
            var row = new SkyFlatFilter { Minimum = 0.01, Maximum = 1, Count = 1 };
            await Run([row]);
            var seed = History.Observations.Single();
            var fullScale = Math.Pow(2, seed.BitDepth) - 1;
            var earlier = Guid.NewGuid();
            var tonight = Guid.NewGuid();
            var history = Enumerable.Range(0, 10).Select(i => seed with {
                SessionId = earlier, StartUtc = Anchor.AddSeconds(30 * i), SolarAltitude = 1 + 0.2 * i,
                Exposure = 0.1 * Math.Exp(-0.2 * 0.2 * i), Mean = seed.Target * fullScale
            }).ToList();
            history.Add(seed with {
                SessionId = tonight, StartUtc = Anchor.AddDays(1), SolarAltitude = -3.77, Exposure = 1, Mean = 7774 / 65535.0 * fullScale,
                Outcome = SkyFlatOutcome.TooDim
            });
            var accepted = seed with {
                SessionId = tonight, StartUtc = Anchor.AddDays(1).AddMinutes(33), SolarAltitude = 2.27, Exposure = 0.118,
                Mean = 35408 / 65535.0 * fullScale
            };
            history.Add(accepted);

            var fit = SkyFlatPrediction.Fit(history, tonight);

            fit.At(accepted.SolarAltitude).Should().BeApproximately(0.118 * seed.Target * fullScale / accepted.Mean, 1e-9);
        }

        [Test]
        public async Task SaturatedFrameIsNotMistakenForCloudAndKeepsTheReference() {
            // A frame saturated at 1 s right after an accepted 0.118 s frame was logged as a -78% brightness change.
            await Run([new SkyFlatFilter { Minimum = 0.01, Maximum = 1, Count = 1 }]);
            var accepted = History.Observations.Single() with { Exposure = 0.118, Mean = 35408 };
            var check = new SkyFlatCloudCheck(15);
            check.SuspectChangePercent(accepted, null).Should().BeNull();

            var saturated = accepted with { StartUtc = accepted.StartUtc.AddSeconds(5), Exposure = 1, Mean = 65535, Outcome = SkyFlatOutcome.TooBright };
            check.SuspectChangePercent(saturated, null).Should().BeNull();
            check.SuspectChangePercent(saturated with { StartUtc = saturated.StartUtc.AddSeconds(1), Mean = 1000 }, null).Should().BeNull();

            var dip = accepted with { StartUtc = accepted.StartUtc.AddSeconds(10), Mean = 20000 };
            check.SuspectChangePercent(dip, null).Should().BeLessThan(-15);
        }

        private (SkyFlatCandidate Candidate, FilterInfo Filter)[] OrderingCandidates(bool dawn, params (string Name, FilterType Type, double Maximum, double Needed)[] filters) {
            options.Dawn = dawn;
            var rows = filters.Select(x => {
                var row = AddFilter(x.Name, x.Type);
                row.Minimum = 0.01;
                row.Maximum = x.Maximum;
                row.Count = 20;
                return row;
            }).ToArray();
            var site = SkyFlatSessionController.Site(profile);
            var tonight = Guid.NewGuid();
            return rows.Select((row, i) => {
                var filter = profile.FilterWheelSettings.FilterWheelFilters.Single(x => x.SkyFlatId == row.FilterId);
                var candidate = Candidate(row, filter, site, options);
                var reading = new SkyFlatObservation(tonight, row.FilterId, row.Name, "camera", site.Latitude, site.Longitude, site.Elevation,
                    dawn, candidate.Gain, candidate.Offset, row.BinX, row.BinY, candidate.ReadoutMode, Anchor, 0, 75, 90, filters[i].Needed,
                    row.Minimum, row.Maximum, row.Target, row.Target * 65535, 16, SkyFlatOutcome.Accepted, null, "wheel");
                candidate.UpdatePrediction([reading], tonight);
                return (candidate, filter);
            }).ToArray();
        }

        [TestCase(true, "L")]
        [TestCase(false, "Ha")]
        public void FiltersWithoutADeadlineInTheWindowFollowTheTypeOrder(bool dawn, string first) {
            // Every closing edge lies beyond the window, so slack only measured remaining work and the 30 s
            // narrowband filters always came first, even at dawn when L closes soonest.
            var set = OrderingCandidates(dawn, ("L", FilterType.Luminance, 1, 0.08), ("R", FilterType.Broadband, 1, 0.25),
                ("Ha", FilterType.Narrowband, 30, 8));
            var current = set.Single(x => x.Filter.Name == (dawn ? "Ha" : "L")).Filter.Position;

            var chosen = SkyFlatSessionController.Choose(set.Select(x => x.Candidate), current, 0, dawn ? 0.003 : -0.003, 1, 2,
                TimeSpan.FromSeconds(60));

            chosen.Row.Name.Should().Be(first);
        }

        [Test]
        public void FiltersOutsideTheirRangeGoInTheOrderTheyOpen() {
            // At dawn, L needs twice its 1 s maximum and Ha four times its 30 s maximum. L opens first.
            var set = OrderingCandidates(true, ("Ha", FilterType.Narrowband, 30, 120), ("L", FilterType.Luminance, 1, 2));
            set.Should().OnlyContain(x => !x.Candidate.InRange(0));

            var chosen = SkyFlatSessionController.Choose(set.Select(x => x.Candidate), null, 0, 0.003, 1, 2, TimeSpan.FromHours(1));

            chosen.Row.Name.Should().Be("L");
        }

        [TestCase(0.45, "R")]
        [TestCase(0.2, "G")]
        public void FilterInPlaceStaysUnlessAnotherIsClearlyMoreUrgent(double green, string chosen) {
            var set = OrderingCandidates(true, ("R", FilterType.Broadband, 1, 0.5), ("G", FilterType.Broadband, 1, green));
            var red = set.Single(x => x.Filter.Name == "R").Filter.Position;
            var urgency = set.Select(x => x.Candidate.Urgency(0, 0.003, 10, 2, TimeSpan.FromHours(1))).ToArray();
            urgency.Should().OnlyContain(x => !x.Capped);

            SkyFlatSessionController.Choose(set.Select(x => x.Candidate), red, 0, 0.003, 10, 2, TimeSpan.FromHours(1))
                .Row.Name.Should().Be(chosen);
        }

        [Test]
        public void FilterFarBeyondItsLimitWaitsUntilItsEstimateComesWithinTheProbeLead() {
            // On the Krypton dawn of 2026-12-16 OIII and Ha were probed at 30 s while about three times too dim,
            // filling the 15 s gaps between luminance probes.
            var set = OrderingCandidates(true, ("Ha", FilterType.Narrowband, 30, 90), ("L", FilterType.Luminance, 1, 1.5),
                ("OIII", FilterType.Narrowband, 30, 1e12));
            var site = SkyFlatSessionController.Site(profile);
            double Sun(DateTime utc) => controller.Altitude(utc, site);
            var window = TwilightFlatWindow.Find(Anchor.AddHours(-2), true, options.LowerSunAltitude, options.UpperSunAltitude, Sun);
            var now = window.Crossing(0, Sun)!.Value;
            var ha = set.Single(x => x.Filter.Name == "Ha").Candidate;
            var luminance = set.Single(x => x.Filter.Name == "L").Candidate;
            var oxygen = set.Single(x => x.Filter.Name == "OIII").Candidate;

            var gate = SkyFlatSessionController.ProbeGate(ha, now, window, Sun, true);
            gate.Should().BeAfter(now);
            Sun(gate).Should().BeApproximately(ha.Prediction.AltitudeAt(60), 0.01);
            SkyFlatSessionController.ProbeGate(luminance, now, window, Sun, true).Should().BeOnOrBefore(now);

            // An estimate that never reaches the lead within the window is still read every five minutes.
            SkyFlatSessionController.ProbeGate(oxygen, now, window, Sun, true).Should().BeOnOrBefore(now);
            var limit = new SkyFlatObservation(Guid.NewGuid(), oxygen.Row.FilterId, "OIII", "camera", site.Latitude, site.Longitude,
                site.Elevation, true, oxygen.Gain, oxygen.Offset, 1, 1, oxygen.ReadoutMode, now, 0, 75, 90, 30, 0.01, 30, 0.5, 100, 16,
                SkyFlatOutcome.TooDim, null, "wheel");
            oxygen.Measured(limit, now);
            SkyFlatSessionController.ProbeGate(oxygen, now, window, Sun, true).Should().Be(now.AddMinutes(5));
        }

        [Test]
        public async Task OnlyTheMostRecentTwilightsInformTheFit() {
            var row = new SkyFlatFilter { Count = 1 };
            await Run([row]);
            var seed = History.Observations.Single();
            var current = Guid.NewGuid();
            var sessions = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
            var observations = sessions.Select((session, night) => seed with { SessionId = session, StartUtc = Anchor.AddDays(night) })
                .Append(seed with { SessionId = current, StartUtc = Anchor.AddDays(-30) }).ToArray();
            var candidate = Candidate(row, null!, SkyFlatSessionController.Site(profile), options);

            candidate.History(observations, current).Select(x => x.SessionId).Should()
                .BeEquivalentTo(sessions.Skip(8 - SkyFlatCandidate.RecentTwilights).Append(current));
        }

        [Test]
        public async Task ForgettingTrainingAsksFirstAndCanClearEveryFilter() {
            var clear = AddFilter("L", FilterType.Luminance);
            var narrow = AddFilter("Ha", FilterType.Narrowband);
            await Run([clear, narrow]);
            // The Flat Wizard always runs and forecasts sky flats with automatic pointing.
            var recorded = History.Observations;
            History.ForgetAll();
            foreach (var observation in recorded) {
                History.Record(observation with { AutomaticPointing = true, NominalAltitude = History.PointingAltitude });
            }

            History.Observations.Should().HaveCount(2);
            var answer = false;
            var questions = new List<string>();
            var workflow = new SkyFlatWorkflow(controller, imaging.Object, () => [clear, narrow], () => { }) {
                Confirm = question => {
                    questions.Add(question);
                    return answer;
                }
            };
            workflow.SetProfile(profile.FlatWizardSettings);
            History.Dawn = options.Dawn;
            History.LowerSunAltitude = options.LowerSunAltitude;
            History.UpperSunAltitude = options.UpperSunAltitude;
            workflow.RefreshForecastCommand.Execute(null);
            workflow.Forecast.Select(x => (x.Frames, x.LastObserved.HasValue)).Should().Equal((1, true), (1, true));

            workflow.ForgetTrainingCommand.CanExecute(null).Should().BeFalse();
            workflow.SelectedForecast = workflow.Forecast.Single(x => x.FilterId == clear.FilterId);
            workflow.ForgetTrainingCommand.Execute(null);
            History.Observations.Should().HaveCount(2);
            answer = true;
            workflow.ForgetTrainingCommand.Execute(null);
            History.Observations.Should().ContainSingle().Which.FilterId.Should().Be(narrow.FilterId);

            workflow.ForgetAllTrainingCommand.Execute(null);
            History.Observations.Should().BeEmpty();
            questions.Should().HaveCount(3);
        }

        [Test]
        public async Task WindowEdgeRequiresTwoLimitReadingsAndAnAcceptedFlat() {
            var row = new SkyFlatFilter { Count = 1 };
            await Run([row]);
            var flat = History.Observations.Single() with { SolarAltitude = -5 };
            var limit = flat with { StartUtc = Anchor.AddMinutes(1), SolarAltitude = -6, Outcome = SkyFlatOutcome.TooDim, Exposure = flat.Maximum };
            var repeat = limit with { StartUtc = Anchor.AddMinutes(2), SolarAltitude = -7 };
            SkyFlatPrediction.ObservedEdge([flat, limit], false).Should().BeNull();
            SkyFlatPrediction.ObservedEdge([flat, limit, repeat], false).Should().Be((-6d, flat.SolarAltitude));
            SkyFlatPrediction.ObservedEdge([flat, limit, repeat], true).Should().BeNull();
        }

        [Test]
        public void AntisolarAzimuthMatchesPublishedSolarPositionExample() {
            // Reda & Andreas, NREL/TP-560-34302, Appendix A.5. UTC = 12:30:30 MST + 7 h.
            // https://www.osti.gov/biblio/15003974
            var utc = new DateTime(2003, 10, 17, 19, 30, 30, DateTimeKind.Utc);
            var site = new ObserverInfo { Latitude = 39.742476, Longitude = -105.1786, Elevation = 1830.14 };
            var target = TwilightFlatWindow.Pointing(utc, site, 75);
            target.Azimuth.Degree.Should().BeApproximately(194.34024 - 180, 0.05);
            target.Altitude.Degree.Should().Be(75);
        }

        [Test]
        public void SavedSequenceJsonKeepsCountsAndSelectedOccurrence() {
            AddFilter("slot 1", null);
            var original = new TwilightSkyFlatSession(controller);
            original.RefreshFilters();
            original.Filters[0].Saved = 3;
            original.Options.Dawn = true;
            original.Options.UnparkBeforeSlew = true;
            original.Options.OfferToOpenShutter = true;
            original.Options.ParkAfterSession = true;
            original.Options.LowerSunAltitude = -12;
            original.Options.UpperSunAltitude = 10;
            original.Options.CloudThresholdPercent = 25;
            original.Options.DitherStrategy = SkyFlatDitherStrategy.EveryNSavedFrames;
            original.Options.DitherInterval = 4;
            original.Options.DitherBelowSunAltitude = 0;
            original.RunProgress.DitherPending = true;
            original.RunProgress.ParkPending = true;
            original.RunProgress.Window = new TwilightFlatWindow(Anchor, Anchor.AddMinutes(30), true);
            var restored = new TwilightSkyFlatSession(controller);
            JsonConvert.PopulateObject(JsonConvert.SerializeObject(original), restored);
            restored.Filters.Should().ContainSingle();
            restored.Filters[0].Saved.Should().Be(3);
            restored.Filters[0].FilterId.Should().Be(original.Filters[0].FilterId);
            restored.Options.Dawn.Should().BeTrue();
            restored.Options.UnparkBeforeSlew.Should().BeTrue();
            restored.Options.OfferToOpenShutter.Should().BeTrue();
            restored.Options.ParkAfterSession.Should().BeTrue();
            restored.Options.LowerSunAltitude.Should().Be(-12);
            restored.Options.UpperSunAltitude.Should().Be(10);
            restored.Options.CloudThresholdPercent.Should().Be(25);
            restored.Options.Dither.Should().BeTrue();
            restored.Options.DitherStrategy.Should().Be(SkyFlatDitherStrategy.EveryNSavedFrames);
            restored.Options.DitherInterval.Should().Be(4);
            restored.Options.DitherBelowSunAltitude.Should().Be(0);
            restored.RunProgress.DitherPending.Should().BeTrue();
            restored.RunProgress.ParkPending.Should().BeFalse();
            restored.RunProgress.Id.Should().Be(original.RunProgress.Id);
            restored.RunProgress.Window.Should().Be(original.RunProgress.Window);
        }

        [TestCase(true, SkyFlatDitherStrategy.EverySavedFrame)]
        [TestCase(false, SkyFlatDitherStrategy.Never)]
        public void LegacySequenceDitherSwitchSelectsTheMatchingStrategy(bool enabled, SkyFlatDitherStrategy expected) {
            var item = new TwilightSkyFlatSession(controller);
            JsonConvert.PopulateObject(JsonConvert.SerializeObject(new { Options = new { Dither = enabled } }), item);

            item.Options.DitherStrategy.Should().Be(expected);
            item.Options.DitherInterval.Should().Be(3);
            item.Options.DitherBelowSunAltitude.Should().Be(3);
        }

        [Test]
        public void LegacyProfileSectionsGetConservativeDefaultsAndAnIdentity() {
            static T LoadLegacy<T>(T value, params string[] additions) {
                var serializer = new DataContractSerializer(typeof(T));
                using var stream = new MemoryStream();
                serializer.WriteObject(stream, value);
                stream.Position = 0;
                var xml = XDocument.Load(stream);
                xml.Descendants().Where(e => additions.Contains(e.Name.LocalName)).Remove();
                using var reader = xml.CreateReader();
                return (T)serializer.ReadObject(reader)!;
            }

            var settings = LoadLegacy((FlatWizardSettings)profile.FlatWizardSettings, "SkyFlats").SkyFlats;
            settings.LowerSunAltitude.Should().Be(-12);
            settings.UpperSunAltitude.Should().Be(15);
            settings.Dither.Should().BeFalse();
            settings.DitherStrategy.Should().Be(SkyFlatDitherStrategy.Never);
            History.Dither = true;
            var legacy = LoadLegacy(History, "DitherStrategy", "DitherInterval", "DitherBelowSunAltitude");
            legacy.DitherStrategy.Should().Be(SkyFlatDitherStrategy.EverySavedFrame);
            legacy.DitherInterval.Should().Be(3);
            legacy.DitherBelowSunAltitude.Should().Be(3);
            settings.CloudThresholdPercent.Should().Be(15);

            var missing = LoadLegacy(History, "UpperSunAltitude", "LowerSunAltitude", "CloudThresholdPercent");
            missing.LowerSunAltitude.Should().Be(-12);
            missing.UpperSunAltitude.Should().Be(15);
            missing.CloudThresholdPercent.Should().Be(15);
            LoadLegacy(History, "AutomaticOrder").AutomaticOrder.Should().BeTrue();
            settings.AutomaticOrder.Should().BeTrue();
            settings.AutomaticPointing.Should().BeFalse();
            settings.UnparkBeforeSlew.Should().BeFalse();
            settings.OfferToOpenShutter.Should().BeFalse();
            settings.ParkAfterSession.Should().BeFalse();
            settings.Observations.Should().BeEmpty();
            var filter = LoadLegacy(new FilterInfo { Name = "custom", FilterType = FilterType.Opaque }, "SkyFlatId", "FilterType");
            filter.SkyFlatId.Should().NotBeEmpty();
            filter.FilterType.Should().BeNull();
        }

        [TestCase(true, "LblSkyFlatUpperLimitReached", 15)]
        [TestCase(false, "LblSkyFlatLowerLimitReached", -12)]
        public async Task PauseCrossingTheSolarLimitCannotOpenAnotherShutter(bool dawn, string label, double limit) {
            options.Dawn = dawn;
            var row = new SkyFlatFilter { Count = 1 };
            var result = await controller.Run(options, [row], new(), "test", string.Empty, null, null, CancellationToken.None, _ => {
                clock.Utc = Anchor.AddHours(8);
                return Task.CompletedTask;
            });
            result.Should().StartWith(SkyFlatSessionController.Label(label, limit)).And.Contain("0/1");
            captured.Should().BeEmpty();
        }

        [Test]
        public void PartialPolarWindowEndsAtTurningPointAndAbsentWindowTerminates() {
            double Sun(DateTime t) => -2 - 3 * Math.Sin((t - Anchor).TotalHours * Math.PI / 12);
            var window = TwilightFlatWindow.Find(Anchor, false, -12, 0, Sun);
            window.StartUtc.Should().Be(Anchor);
            window.EndUtc.Should().BeCloseTo(Anchor.AddHours(6), TimeSpan.FromSeconds(2));
            window.Crossing(-7, Sun).Should().BeNull();
            TwilightFlatWindow.Find(Anchor, false, -15, -10, Sun).Should().BeNull();
            TwilightFlatWindow.Separation(359, 0, 1, 0).Should().BeApproximately(2, 1e-8);
        }
    }
}
