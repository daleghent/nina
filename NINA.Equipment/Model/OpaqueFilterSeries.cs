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
    /// <summary>Shares the return position across captures in one Wizard or Sequencer run.</summary>
    public sealed class OpaqueFilterSeries : IAsyncDisposable {
        private static readonly AsyncLocal<OpaqueFilterSeries> current = new();
        private static readonly AsyncLocal<OpaqueFilterSeries> capturing = new();

        private readonly SemaphoreSlim gate = new(1, 1);
        private ReturnPosition pending;

        private sealed record ReturnPosition(IFilterWheelMediator Wheel, string DeviceId, short Original,
            FilterInfo OriginalFilter, short Opaque, IProfileService Profiles, IFilterWheelSettings Settings, IProgress<ApplicationStatus> Progress);

        private OpaqueFilterSeries() { }

        // Only the outermost caller owns cleanup. The imaging and camera layers join the same capture.
        public static OpaqueFilterSeries Begin() {
            if (current.Value != null) {
                return null;
            }

            return current.Value = new OpaqueFilterSeries();
        }

        public static async Task<T> Capture<T>(bool useOpaque, CancellationToken token, Func<Task<T>> capture) {
            if (current.Value == null && !useOpaque) {
                return await capture();
            }

            await using var owner = Begin();
            var series = current.Value;
            if (capturing.Value == series) {
                return await capture();
            }

            await series.gate.WaitAsync(token);
            try {
                capturing.Value = series;
                if (!useOpaque) {
                    await series.Restore();
                }

                return await capture();
            } finally {
                capturing.Value = null;
                series.gate.Release();
            }
        }

        public static Task Capture(bool useOpaque, CancellationToken token, Func<Task> capture) {
            return Capture(useOpaque, token, async () => {
                await capture();
                return true;
            });
        }

        internal static CancellationToken PrepareMove(IFilterWheelMediator wheel, FilterWheelInfo info, short opaque,
            IProfileService profiles, IFilterWheelSettings settings, IProgress<ApplicationStatus> progress, CancellationToken token) {
            var series = current.Value;
            if (series == null) {
                return token;
            }

            var saved = series.pending;
            if (saved != null && (saved.DeviceId != info.DeviceId || saved.Settings != settings || saved.Wheel != wheel)) {
                throw RestoreFailed(saved);
            }

            if (info.IsMoving || info.SelectedFilter?.Position is not short position || position < 0) {
                throw new CameraExposureFailedException(Loc.Instance["LblOpaqueFilterUnknownStart"]);
            }

            if (position != opaque) {
                series.pending = saved != null && saved.Opaque == position
                    ? saved with { Opaque = opaque }
                    : new ReturnPosition(wheel, info.DeviceId, position, info.SelectedFilter, opaque, profiles, settings, progress);
            }

            // Once motion starts, wait for its final position before handling Stop and returning the wheel.
            return CancellationToken.None;
        }

        public static Task RestorePending() => current.Value?.Finish() ?? Task.CompletedTask;

        private async Task Finish() {
            if (capturing.Value == this) {
                await Restore();
                return;
            }

            await gate.WaitAsync();
            try {
                await Restore();
            } finally {
                gate.Release();
            }
        }

        private async Task Restore() {
            var saved = pending;
            if (saved == null) {
                return;
            }

            var info = saved.Wheel.GetInfo();
            if (info?.Connected != true || info.DeviceId != saved.DeviceId
                || (saved.Profiles != null && !ReferenceEquals(saved.Settings, saved.Profiles.ActiveProfile?.FilterWheelSettings))) {
                throw RestoreFailed(saved);
            }

            // An explicit or manual selection after the dark takes precedence.
            if (!info.IsMoving && info.SelectedFilter?.Position is >= 0 && info.SelectedFilter.Position != saved.Opaque) {
                pending = null;
                return;
            }

            var original = saved.OriginalFilter.Position == saved.Original ? saved.OriginalFilter
                : saved.Settings.FilterWheelFilters?.FirstOrDefault(f => f.Position == saved.Original);
            if (original == null) {
                throw RestoreFailed(saved);
            }

            // The user's Stop token can already be canceled. ChangeFilter applies its own device timeout.
            FilterInfo selected;
            try {
                selected = await saved.Wheel.ChangeFilter(original, CancellationToken.None, saved.Progress);
            } catch (Exception ex) {
                throw RestoreFailed(saved, ex);
            }

            info = saved.Wheel.GetInfo();
            if (selected?.Position != saved.Original || info?.Connected != true || info.DeviceId != saved.DeviceId
                || info.IsMoving || info.SelectedFilter?.Position != saved.Original) {
                throw RestoreFailed(saved);
            }

            pending = null;
        }

        private static CameraExposureFailedException RestoreFailed(ReturnPosition saved, Exception cause = null) =>
            new CameraExposureFailedException(string.Format(Loc.Instance["LblOpaqueFilterRestoreFailed"], saved.Original + 1), cause);

        public ValueTask DisposeAsync() {
            current.Value = null;
            return new ValueTask(Finish());
        }
    }
}
