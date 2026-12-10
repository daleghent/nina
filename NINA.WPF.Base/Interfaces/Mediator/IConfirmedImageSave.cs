using NINA.Core.Model;
using NINA.Image.Interfaces;
using NINA.WPF.Base.Interfaces.ViewModel;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.WPF.Base.Interfaces.Mediator {
    public interface IConfirmedImageSave {
        Task SaveAndWait(IImageData image, Task<IRenderedImage> prepared, IProgress<ApplicationStatus> progress, CancellationToken token);
    }
}
