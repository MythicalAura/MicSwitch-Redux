using MicSwitch.MainWindow.Models;
using MicSwitch.Services;

namespace MicSwitch.MainWindow.ViewModels
{
    internal interface IMicSwitchOverlayViewModel : IOverlayViewModel
    {
        bool MicrophoneMute { get; }
        
        bool IsEnabled { get; set; }
        
        OverlayVisibilityMode OverlayVisibilityMode { get; set; }
        
        IMMDeviceController MicrophoneDeviceController { get; set; }

        /// <summary>
        ///     Persists overlay settings still inside their throttle window. No-op until the
        ///     overlay has loaded: the save pipeline only starts then, and the UI defaults must
        ///     not overwrite the stored settings before the config has been applied.
        /// </summary>
        void FlushPendingEdits();
    }
}