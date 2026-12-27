using MicSwitch.MainWindow.Models;

namespace MicSwitch.MainWindow.ViewModels
{
    internal interface IHotkeyEditorViewModel : IDisposableReactiveObject
    {
        HotkeyConfig Properties { get; }

        /// <summary>True while <see cref="Load"/> applies stored values (config echoes, not user edits).</summary>
        bool IsLoading { get; }
        
        string Description { get; set; }
        
        HotkeyGesture Key { get; set; }
        
        HotkeyGesture AlternativeKey { get; set; }
        
        bool SuppressKey { get; set; }
        
        bool IgnoreModifiers { get; set; }

        void Load(HotkeyConfig properties);
    }
}