using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Model;
using NINA.Image.Interfaces;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.Sequencer.SequenceItem.FlatDevice {
    internal sealed record SkyFlatFrame(IExposureData Exposure, IImageData Data, Task<IRenderedImage> Prepared, double Mean) {
        public static async Task<SkyFlatFrame> Capture(IImagingMediator imaging, CaptureSequence sequence,
            IProgress<ApplicationStatus> progress, CancellationToken token, string targetName = "") {
            var exposure = await imaging.CaptureImage(sequence, token, progress, targetName);
            var data = await exposure.ToImageData(progress, token);
            var prepared = imaging.PrepareImage(data, new PrepareImageParameters(true, false), token);
            var statistics = await data.Statistics;
            return new SkyFlatFrame(exposure, data, prepared, statistics.Mean);
        }
    }
}
