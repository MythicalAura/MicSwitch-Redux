using System.Collections.Generic;

namespace MicSwitch.Modularity
{
    /// <summary>
    ///     Per-device buffer of config edits captured at the moment the user makes them: every save
    ///     pipeline records a (device, value snapshot) pair on UI emissions, and the throttled save
    ///     drains the buffer. Capturing at edit time is what keeps a fast device switch from losing
    ///     the last edit: the reload that follows the switch re-emits the new device's values into
    ///     the same throttled stream, and a save that reads the live UI/device state at fire time
    ///     would write those (or nothing at all) instead of the edit the user just made.
    ///     Not thread-safe by design: captures happen on the UI thread (user input) and drains run
    ///     on the UI scheduler - the same single thread every pipeline marshals to.
    /// </summary>
    /// <typeparam name="TSnapshot">The per-device value snapshot the pipeline saves.</typeparam>
    internal sealed class DeviceScopedSaveBuffer<TSnapshot>
    {
        private readonly Dictionary<string, TSnapshot> pending = new();

        /// <summary>
        ///     Records an edit of the device identified by <paramref name="lineId"/>; the latest
        ///     snapshot per device wins, edits of different devices coexist until the drain
        /// </summary>
        public void Capture(string lineId, TSnapshot snapshot)
        {
            pending[lineId ?? string.Empty] = snapshot;
        }

        /// <summary>True when at least one device has an edit awaiting the next save.</summary>
        public bool HasPending => pending.Count > 0;

        /// <summary>
        ///     Discards every captured edit without handing them over: a deliberate reset is the
        ///     latest user intent, so the in-flight edits must not survive to be saved
        /// </summary>
        public void Clear()
        {
            pending.Clear();
        }

        /// <summary>Removes and returns every captured edit; an empty buffer drains to an empty dictionary.</summary>
        public Dictionary<string, TSnapshot> Drain()
        {
            var drained = new Dictionary<string, TSnapshot>(pending);
            pending.Clear();
            return drained;
        }
    }
}