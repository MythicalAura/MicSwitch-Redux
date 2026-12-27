namespace MicSwitch.MainWindow.ViewModels
{
    public interface IMainWindowViewModel : IDisposableReactiveObject
    {
        /// <summary>
        ///     Persists any config edits still sitting in the save buffers (inside their throttle
        ///     window or re-queued after a failed drain). Called by the app on exit: the timers
        ///     and retries would otherwise never get to run.
        /// </summary>
        void FlushPendingEdits();
    }
}