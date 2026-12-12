using NINA.Core.Model;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem.FilterWheel;
using NINA.Sequencer.SequenceItem.Imaging;
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    internal interface IPanelFlatInstruction : ISequenceContainer, INotifyPropertyChanged {
        bool KeepPanelClosed { get; set; }

        double HistogramTargetPercentage { get; set; }

        double HistogramTolerancePercentage { get; set; }

        double DeterminedHistogramADU { get; }

        SwitchFilter GetSwitchFilterItem();

        TakeExposure GetExposureItem();

        LoopCondition GetIterations();

        Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token);
    }
}
