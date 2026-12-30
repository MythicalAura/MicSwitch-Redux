# Changelog

All notable changes to **MicSwitch-Redux** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.13] - 2026-12-31

### Fixed
- **Mic state shown stale after waking the PC from sleep**: the mute/volume display was driven
  solely by the audio endpoint's volume notifications, and those are not guaranteed to arrive -
  around a sleep/resume transition the driver can reset the endpoint state silently, so the app
  kept showing the pre-sleep state (e.g. "unmuted") while the mic was actually muted, and only a
  manual mute/unmute cycle re-synced it. Each bound device controller now re-reads the live device
  state every second as a safety net (merged alongside the notification stream, which keeps its
  immediate behavior); a change is raised to the UI only after two consecutive polls agree on the
  same differing value, so the post-resume endpoint flap cannot flicker the display or replay the
  per-device notification sounds. This also heals any other missed-notification desync (hardware
  mute buttons, changes made outside the Windows volume API).

## [0.1.12] - 2026-12-28

### Fixed
- **Stray "7-Zip" desktop/Start Menu shortcut created on install**: the Squirrel installer
  creates desktop/Start Menu shortcuts for *every* top-level executable in the app directory
  when the app's own executable does not advertise Squirrel awareness in a way its stock
  detector can read - the `SquirrelAwareVersion` attribute lives in the sibling `.dll`, but a
  .NET app exposes a native apphost `.exe`, so the detector sees nothing and falls back to
  shortcutting every `.exe` it finds. PoeEye's `PoeShared.Native` shipped `7za.exe` at that
  top level, so the fallback also shortcut it - named from 7za's PE metadata ("7-Zip" by
  "Igor Pavlov") and pointing at a nonexistent root-level `7za.exe`. The helper now ships
  under a `native\` subfolder (PoeEye fork, branch `fix/squirrel-shortcuts`, commit
  `efca7393`); `SevenZipWrapper` resolves the new layout and still honors a legacy root-level
  copy, so existing installations keep working.

### Changed
- **Dependency sources repointed to the MythicalDepot forks**: all three submodules (PoeEye,
  PropertyBinder, gong-wpf-dragdrop) now track their public forks under MythicalDepot instead
  of iXab3r's repositories. The stale `branch = MicSwitch` pin is dropped - the
  superproject-recorded submodule SHAs are now the single source of truth, and the PoeEye
  pointer advances to the 7za shortcut fix above.

## [0.1.11] - 2026-12-27

### Fixed
- **Lost edits and cross-device contamination on a failed save**: when the device-switch reload's
  flush save threw, the reload skipped loading the new device's state (the editors stayed stale)
  while the switch-in-flight guard cleared anyway - so the next edit snapshotted the *previous*
  device's values under the *new* device's key, and the drained edit was lost. The flush is now
  failure-tolerant: a failed save logs a warning, re-queues every drained edit under its original
  device key, and the reload proceeds to load the new state. Applies to the hotkey bindings, the
  mute-mode / initial-state and the notification-settings pipelines alike.
- **Notification volume guard protected the wrong endpoint**: playback sounds on the selected
  output device, but when that device's name was ambiguous or stale (unmatched to exactly one
  endpoint) the guard fell back to protecting the *default* endpoint - the endpoint actually
  playing went unguarded, and a genuine user volume change on the default during playback could
  be reverted. The guard is now skipped in that case (playback still honors the selection); when
  playback falls back to the default, the default endpoint keeps being guarded as before.
- **Edits stuck after a failed save**: when a throttled save drain failed, its throttle window
  was consumed by the failure, so the re-queued edits had no trigger left and waited for the next
  user edit or reload - and were lost if the app exited first. Failed drains now retry on a
  capped backoff (1s, 2s, 4s, 8s, 16s) before giving up until the next edit, reload or exit; a
  successful save resets the backoff, and an empty drain resets it too so a stale attempt count
  cannot carry over. Applies to the hotkey bindings, mute-mode / initial-state and
  notification-settings pipelines alike.
- **Pending edits lost on exit**: settings edited within the 250 ms debounce window (or waiting
  for a retry) were lost when the app exited, since the throttle timers never got to run. The
  app now flushes every pending edit when exiting: the hotkey, mute-mode / initial-state and
  notification-settings save buffers, plus the remaining throttled settings still inside their
  window (the advanced-hotkeys flag, device/volume settings, main-window settings and overlay
  configuration). A flush save that fails transiently is retried once after the remaining
  pipelines ran, so their successful saves cannot overwrite the re-queued edits.
- **"Reset all hotkeys" left the editors stale when its save failed**: the reset discarded the
  pending edits and wiped the stored bindings, but an exception from its own save skipped the
  editor reloads - leaving the UI on the discarded bindings while the config still held them.
  The save now logs a warning and the reloads always run, restoring the persisted state;
  resetting also discards the pending retry state of the edits it dropped.

### Changed
- **Rebranded to MicSwitch-Redux**: the repository moved from `MythicalAura/MicSwitch-Revamped`
  (removed) to `MythicalAura/MicSwitch-Redux`, and the product follows it: the assembly / exe
  name, installer and package names, the `%APPDATA%` / `%LOCALAPPDATA%` folders, the "Run at
  login" registry value and the log file names all switch to `MicSwitch-Redux`. Settings from a
  previous install are not migrated automatically - to keep them, copy
  `%APPDATA%\MicSwitch-Revamped` to `%APPDATA%\MicSwitch-Redux` before the first run, and
  uninstall the previous install so the two tray apps cannot overlap.
- **Update feed repointed**: the in-app update source now resolves against the new repository.
  Copies installed from the removed repository can no longer auto-update; reinstall from the new
  releases page to move onto this one.

## [0.1.10] - 2026-12-27

### Fixed
- **Guards could wedge after a failed save**: every config-driven reload flushes the captured
  edits before reading the config; when that flush's save threw (the error was logged and
  swallowed), the device-switch guard stayed set and every later edit was silently dropped
  until the next successful reload. The flush now runs inside the guard's `finally`, so
  captures keep working after a failed save.
- **"Reset all hotkeys" discarded pending global mode edits**: the reset only wipes the
  per-device entries, yet it also cleared pending *global* mute-mode / initial-state edits -
  which are stored in the config root, untouched by the reset. A global edit made inside the
  debounce window now survives alongside the reset; per-device overrides are still discarded
  (they live inside the entries the reset wipes, and a surviving snapshot would resurrect
  them).
- **Ambiguous output device names**: when two output endpoints share a friendly name
  (duplicates, case differences, or a stored name that is a prefix of several), the
  notification volume guard's endpoint lookup protected the first match in enumeration order.
  Ambiguous matches are now rejected and the guard falls back to the default endpoint (the
  same deterministic fallback as no match); unique matches keep winning as before.

## [0.1.9] - 2026-12-27

### Fixed
- **"Reset all hotkeys" vs pending edits**: an edit captured within the debounce window (250 ms)
  no longer resurrects the entry the reset just wiped - the reset now cancels the pending
  per-device edits, and it only writes the config when there was something to wipe (an
  already-empty reset no longer emits a redundant config event).
- **Edits lost on a fast device switch**: switching away and back to a device inside the debounce
  window re-showed the stored settings, and the next edit overwrote the pending snapshot with
  them - the first edit was lost. Reloads now flush the pending edits before reading the config,
  so both edits survive.
- **Notification volume guard on truncated device names**: the playback endpoint lookup matched
  names exactly, but waveOut product names are truncated ("DELL S2721HGF (NVIDIA High Defi") -
  on a mismatch playback fell back to the default device and the guard protected the wrong
  endpoint, leaving the selected one's volume reset unguarded. The lookup now uses the same
  bidirectional prefix rule as the output-device list (exact matches win first).

### Changed
- **Device-switch hardening**: per-device captures made between the selection changing and the
  queued reload running (where the UI still shows the previous device's values) are skipped, so
  one device's settings can no longer be written under another device's key.

## [0.1.8] - 2026-12-27

### Fixed
- **Inert hotkey entries**: an entry whose slots are all unbound ("None") is now dropped like one
  with empty keys - inert records no longer accumulate, and an empty entry is no longer recreated
  right after "Reset all hotkeys" (the reload that follows a reset used to re-emit stored values
  into the save pipeline, and one of those echoes rebuilt the entry the reset had just wiped).
- **Settings lost on a fast device switch**: per-device edits (hotkeys, mute mode / initial state,
  notification settings) are captured at the moment they are made, so switching devices inside the
  debounce window can no longer lose the last edit or write it against the wrong device.

### Changed
- **Settings saves**: config-driven reloads no longer feed their own values back into the save
  pipelines, so a reload no longer schedules a redundant rewrite.
- **"Reset all hotkeys"**: the tooltip now says the button also clears the per-device mute-mode /
  initial-state overrides (the behavior is unchanged - it always wiped them - the wording was the
  gap).

## [0.1.7] - 2026-12-27

### Fixed
- **All-devices mute**: muting in "All devices" mode now always reaches the devices, even with
  "Enable microphone volume control" off (the default) - previously the UI could show muted
  while the microphones stayed live. The volume-control flag now only gates volume, as
  documented, so muting stays responsive for push-to-talk / push-to-mute hotkeys. A device
  muted outside MicSwitch now mutes the rest in All-devices mode.
- **Per-device settings**: clearing a device's hotkeys (or resetting its mute mode) no longer
  deletes the device's other per-device settings - both save paths now share one "is this entry
  empty" rule that accounts for every stored value (hotkeys, flags, mute mode, initial state).
- **Notification volume guard**: when the selected output device isn't exposed to the legacy
  waveOut mapper and playback falls back to the default device, the guard now protects the
  default device (the one actually playing) instead of the selected one.
- **Notification playback**: a cancelled playback no longer loads the sound file first, and the
  per-playback synchronization handle is now disposed.

## [0.1.6] - 2026-12-26

### Fixed
- **Config migration**: obsolete hotkey/overlay settings now migrate even when a config
  file carries only some of the legacy fields (hand-edited or partially migrated files
  no longer strand them), and the overlay location/size are preserved instead of dropped.
  The migrated Suppress flag defaults to off, matching the current default.
- **Config loading**: a hand-edited config with an explicit null for the global
  notification sounds no longer fails to load - the defaults are kept instead of the
  whole file being discarded.
- **Notification output device**: switching from a device with a custom output device to
  "All devices" now shows the default output device instead of keeping the previous
  selection, which a later save could have persisted to the wrong target.
- **All-devices synchronization**: with synchronization disabled, newly connected devices
  keep their own state, and device-side changes no longer rewrite the collection's
  mute/volume behind its back.
- **Notification playback**: the volume guard no longer races between the playback thread
  and the audio callback thread, and a cancelled playback no longer touches the audio
  endpoints.

### Changed
- **Settings saves**: every settings pipeline now skips the write when the values were
  just applied from the config itself (e.g. on a device switch), so switching devices no
  longer rewrites the config file and re-triggers settings updates.

## [0.1.5] - 2026-12-26

### Fixed
- **Notification playback**: sounds now play through the legacy waveOut mapper - the same path the
  preview button uses - instead of starting a WASAPI session, which on some machines resets the
  output device's master volume to full scale and blasts the notification. The volume guard also
  restores the device volume if anything moves it during playback.

## [0.1.4] - 2026-12-26

### Changed
- **Hotkey Suppress** is now off by default for every hotkey slot, and clicking **Reset all**
  restores the Suppress / Ignore-modifiers checkboxes to the defaults as well.

## [0.1.3] - 2026-12-26

### Fixed
- **Updater version display**: update dialogs and status messages now show the public
  x.y.z version instead of the internal four-part numbering (v0.1.2 instead of v0.1.2.0).

## [0.1.2] - 2026-12-26

### Fixed
- **Restart handoff race**: after clicking Restart, the successor instance now
  waits for the single-instance mutex instead of reporting a duplicate launch,
  so the handoff no longer fails while the old instance is still shutting down.
- **Debug-build restart**: debug builds restart themselves instead of the
  elevated launcher stub, which failed with Win32 error 740 when started from
  a non-elevated instance.
- The **"already running"** notice shows the public x.y.z version instead of
  the internal four-part version.

### Changed
- **Bottom actions** are grouped into one centered row (Reset all hotkeys,
  Reset overlay, Unlock/Lock overlay) with a separator above it.
- **Window height** growth is capped at the height where the settings scrollbar
  disappears, so no dead space appears below the content.
- The **title bar** renders the window title in normal case instead of forced
  uppercase.

## [0.1.1] - 2026-12-25

First release of MicSwitch-Revamped.

### Added
- **Per-device configuration**: hotkeys, notification sound and volume, notification
  output device, mute mode, initial microphone state, and modifier suppression can each
  be set per microphone device (config v2). Selecting "All devices" edits the global
  defaults.
- **Core Audio output endpoints**: the notification output-device list now includes
  active Core Audio render endpoints the legacy waveOut API misses, and notifications
  play on them via WASAPI.
- **Isolated testing mode** (`-p <profile>`): run a build with its own config and logs
  under `%APPDATA%` without touching an installed release; the updater and "run at
  login" are disabled and the window title is marked.
- **Strict single-instance**: only one instance runs at a time; a duplicate launch shows
  a friendly notice and exits.
- **DEBUG badge**: debug builds are marked in the title bar.

### Changed
- **.NET 10**: migrated the target framework from .NET 6 to .NET 10 (LTS). .NET 6
  reached end of support on November 12, 2024 and no longer receives security updates,
  so the app now runs on a supported runtime (patched through November 2028).
- The **notification output-device list** hides playback endpoints that mirror a capture
  device (virtual-audio loopbacks named after microphones).
- The error-monitor button is shortened to **Report**.

### Removed
- The **volume control** section and the output-device control feature. Microphone mute,
  microphone volume, and per-device notifications are unaffected.

### Fixed
- **GDI handle leaks** in icon conversion (measured +3000 GDI objects per 1000
  conversions on the old path, 0 on the new one).
- **Device-notification churn**: volume/mute change events now fire only on an actual
  change (previously up to ~40 notifications/second/device).
- **Config-save hygiene**: the main config is rewritten only when a migration actually
  happened, and unchanged writes are skipped.
- **Deadlocks and races** in the per-device config pipelines: config saves are now
  serialized on the UI scheduler (confirmed from a frozen-instance dump).
- **Hotkey config migration**: fixed the chain for a missing v1 file and gated the
  per-device migration on legacy fields so upgrading never drops existing hotkey data.
- Swapped mute-mode log messages; sync semantics when synchronization is disabled;
  exception-safe COM volume/mute getters; startup-manager null guards.
- Main-window move (window-level title-bar drag and system menu).
