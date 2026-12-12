using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Newtonsoft.Json;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Image.ImageData;
using NINA.Profile;
using NINA.Sequencer.Container;
using NINA.Sequencer.Editing;
using NINA.Sequencer.Utility;
using NINA.Sequencer.Validations;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    [ExportMetadata("Name", "LblSkyFlatSession")]
    [ExportMetadata("Description", "LblSkyFlatSessionDescription")]
    [ExportMetadata("Icon", "FlatWizardSVG")]
    [ExportMetadata("Category", "Lbl_SequenceCategory_FlatDevice")]
    [Export(typeof(ISequenceItem))]
    [JsonObject(MemberSerialization.OptIn)]
    public partial class TwilightSkyFlatSession : SequenceItem, IValidatable, ISequenceCustomPropertyEditProvider {
        private readonly SkyFlatSessionController controller;

        [ImportingConstructor]
        public TwilightSkyFlatSession(SkyFlatSessionController controller) {
            this.controller = controller;
            Options = (controller.Profile?.FlatWizardSettings as IHasSkyFlatSettings)?.SkyFlats.Copy() ?? new();
            Filters = [];
        }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace), ObservableProperty]
        public partial SkyFlatSessionOptions Options { get; set; }

        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace), ObservableProperty]
        public partial ObserveAllCollection<SkyFlatFilter> Filters { get; set; }

        [JsonProperty, ObservableProperty]
        public partial string Note { get; set; }

        [ObservableProperty]
        public partial string Result { get; private set; }

        [ObservableProperty]
        public partial IList<string> Issues { get; private set; } = [];

        [JsonProperty]
        public SkyFlatRun RunProgress { get; private set; } = new();

        partial void OnFiltersChanged(ObserveAllCollection<SkyFlatFilter> oldValue, ObserveAllCollection<SkyFlatFilter> newValue) {
            if (oldValue != null) {
                oldValue.CollectionChanged -= FiltersChanged;
            }

            if (newValue != null) {
                newValue.CollectionChanged += FiltersChanged;
            }
        }

        partial void OnOptionsChanged(SkyFlatSessionOptions oldValue, SkyFlatSessionOptions newValue) {
            if (oldValue != null) {
                oldValue.PropertyChanged -= OptionsChanged;
            }

            if (newValue != null) {
                newValue.PropertyChanged += OptionsChanged;
            }
        }

        private void OptionsChanged(object sender, PropertyChangedEventArgs args) => RaisePropertyChanged(nameof(Options));

        private void FiltersChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args) =>
            RaisePropertyChanged(nameof(Filters));

        bool ISequenceCustomPropertyEditProvider.TryCapturePropertyState(object source, string propertyName, out ISequenceEditSnapshot snapshot) {
            snapshot = null;
            if (source is not SkyFlatFilter row || !Filters.Contains(row)) {
                return false;
            }

            var property = typeof(SkyFlatFilter).GetProperty(propertyName);
            if (property?.CanWrite != true || propertyName is nameof(row.Saved) or nameof(row.Name) or nameof(row.FilterId)) {
                return false;
            }

            SkyFlatFilter Resolve() => Filters.FirstOrDefault(x => x.FilterId == row.FilterId) ?? throw new SequenceEditConflictException();
            snapshot = new SequenceEditSnapshot<object>(() => property.GetValue(Resolve()), value => property.SetValue(Resolve(), value));
            return true;
        }

        [RelayCommand]
        public void RefreshFilters() {
            var profile = controller.Profile;
            var filters = profile.FilterWheelSettings.FilterWheelFilters;
            var rows = filters.Where(f => !f.IsOpaque).Select(f => {
                var existing = Filters.FirstOrDefault(x => x.FilterId == f.SkyFlatId);
                if (existing != null) {
                    existing.Name = f.Name;
                    return existing;
                }

                return SkyFlatFilter.Create(f, f.FlatWizardFilterSettings, profile.FlatWizardSettings.FlatCount);
            }).ToList();

            if (filters.Count == 0) {
                rows.Add(Filters.FirstOrDefault(x => x.FilterId == Guid.Empty)
                    ?? SkyFlatFilter.Create(null, null, profile.FlatWizardSettings.FlatCount));
            }

            Filters = new ObserveAllCollection<SkyFlatFilter>(rows);
        }

        public override object Clone() {
            var clone = new TwilightSkyFlatSession(controller) {
                Options = Options.Copy(),
                Filters = new ObserveAllCollection<SkyFlatFilter>(Filters.Select(x => x.Copy())),
                Note = Note
            };
            clone.CopyMetaData(this);
            return clone;
        }

        public override void AfterParentChanged() {
            base.AfterParentChanged();
            if (Parent != null && Filters.Count == 0) {
                RefreshFilters();
            }
        }

        public bool Validate() {
            var enabled = Filters.Where(x => x.Enabled).ToList();
            var rows = enabled.Where(x => !controller.IsOpaque(x)).ToList();
            string issue = enabled.Count > 0 && rows.Count == 0 ? null : controller.Validate(Options, rows);
            Issues = issue == null ? [] : [issue];
            return issue == null;
        }

        public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
            var rows = Filters.Where(x => x.Enabled && !controller.IsOpaque(x)).ToList();
            if (rows.Count == 0 && Filters.Any(x => x.Enabled && controller.IsOpaque(x))) {
                Result = Loc.Instance["LblNoEligibleFlatFilter"];
                throw new SequenceItemSkippedException(Result);
            }

            var target = Parent;
            while (target != null && target is not IDeepSkyObjectContainer) {
                target = target.Parent;
            }

            var objectTarget = (target as IDeepSkyObjectContainer)?.Target;
            var targetName = objectTarget?.DeepSkyObject?.NameAsAscii ?? string.Empty;
            void FillMetadata(ImageMetaData info) {
                info.Sequence.Title = ItemUtility.GetRootContainer(Parent)?.SequenceTitle;
                info.Target.Name = targetName;
                if (objectTarget != null) {
                    info.Target.Coordinates = objectTarget.InputCoordinates?.Coordinates;
                    info.Target.PositionAngle = objectTarget.PositionAngle;
                }
            }

            Result = await controller.Run(Options, rows, RunProgress, targetName, Note, FillMetadata, progress, token,
                isLastAttempt: IsLastAttempt);
            progress?.Report(new ApplicationStatus { Source = Loc.Instance["LblSkyFlatSession"], Status = Result });
            if (rows.Any(x => x.Saved < x.Count)) {
                Notification.ShowWarning(Result);
            }
        }

        public override void ResetProgress() {
            base.ResetProgress();
            RunProgress = new SkyFlatRun();
            Result = null;
            foreach (var filter in Filters) {
                filter.Saved = 0;
            }
        }
    }
}
