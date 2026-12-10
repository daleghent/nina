using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyFilterWheel;
using NINA.Equipment.Exceptions;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Equipment.Model {
    public static class CalibrationFilter {
        public static bool IsOpaque(IFilterWheelSettings settings, FilterInfo filter) {
            if (filter == null) {
                return false;
            }

            var profileFilter = settings?.FilterWheelFilters?.FirstOrDefault(f => f.Position == filter.Position);
            return (profileFilter ?? filter).IsOpaque;
        }

        public static void CheckFlat(IFilterWheelSettings settings, FilterInfo requested, FilterWheelInfo wheel) {
            if (IsOpaque(settings, requested) || (wheel?.Connected == true && IsOpaque(settings, wheel.SelectedFilter))) {
                throw new SequenceItemSkippedException(Loc.Instance["LblOpaqueFlatSkipped"]);
            }

            if (wheel?.Connected == true && (wheel.IsMoving || wheel.SelectedFilter == null)
                && settings?.FilterWheelFilters?.Any(f => f.IsOpaque) == true) {
                throw new CameraExposureFailedException(Loc.Instance["LblFlatFilterPositionUnknown"]);
            }
        }

        public static Task<CaptureSequence> PrepareDark(CaptureSequence sequence, IFilterWheelSettings settings,
            IFilterWheelMediator wheel, CancellationToken token, IProgress<ApplicationStatus> progress) {
            return PrepareDark(sequence, settings, wheel, token, progress, null);
        }

        public static async Task<CaptureSequence> PrepareDark(CaptureSequence sequence, IFilterWheelSettings settings,
            IFilterWheelMediator wheel, CancellationToken token, IProgress<ApplicationStatus> progress, IProfileService profiles) {
            var target = settings.FilterWheelFilters?.Where(f => f.IsOpaque && f.Position >= 0).MinBy(f => f.Position);
            var info = wheel?.GetInfo();
            if (target == null || info?.Connected != true) {
                throw new CameraExposureFailedException(Loc.Instance["LblOpaqueFilterUnavailable"]);
            }

            var position = target.Position;
            var device = info.DeviceId;
            token.ThrowIfCancellationRequested();
            var moveToken = OpaqueFilterSeries.PrepareMove(wheel, info, position, profiles, settings, progress, token);
            if (info.IsMoving || info.SelectedFilter?.Position != position) {
                var selected = await wheel.ChangeFilter(target, moveToken, progress);
                if (selected?.Position != position) {
                    throw new CameraExposureFailedException(Loc.Instance["LblOpaqueFilterUnavailable"]);
                }
            }

            token.ThrowIfCancellationRequested();
            info = wheel.GetInfo();
            if (info?.Connected != true || info.DeviceId != device || info.IsMoving || info.SelectedFilter?.Position != position
                || (profiles != null && !ReferenceEquals(settings, profiles.ActiveProfile?.FilterWheelSettings))
                || target.Position != position || !target.IsOpaque || !settings.FilterWheelFilters.Contains(target)) {
                throw new CameraExposureFailedException(Loc.Instance["LblOpaqueFilterUnavailable"]);
            }

            if (ReferenceEquals(sequence.FilterType, target)) {
                return sequence;
            }

            // Preserve the requested filter for subsequent runs and use the physical filter for this frame's metadata.
            var exposure = sequence.Clone();
            exposure.FilterType = target;
            exposure.Enabled = sequence.Enabled;
            exposure.ProgressExposureCount = sequence.ProgressExposureCount;
            exposure.EnableSubSample = sequence.EnableSubSample;
            exposure.SubSambleRectangle = sequence.SubSambleRectangle;
            return exposure;
        }
    }
}
