# Proton Drive conversation continuity

This guide describes the Proton Drive integration in `oaiResponsesAvalonia` (sometimes referred to as “proton-sync”). It is based on the current implementation in `Services/ProtonSyncWorkflow.cs`, `Services/ProtonFileSyncService.cs`, `Services/ProtonDatabaseSyncService.cs`, and the startup/shutdown window code. It is an operational handoff mechanism, not a general-purpose synchronization product.

## What this is—and is not

The feature is intended to let one person continue supported app work on another device, such as moving between Windows 11 and Kubuntu 26.04.1 LTS. It transfers selected application files and a verified SQLite database snapshot through the Proton Drive CLI.

It is **not a full sync application**:

- It does not sync arbitrary folders, the entire computer, or every application setting.
- It does not provide continuous/background synchronization. The main automatic workflow is a pull during app startup and a push when the app closes.
- It does not merge conversation database records from two independently used devices. A database snapshot is a whole-database handoff; use one active device at a time.
- It does not guarantee that every other application state or local cache is available on another device. Only the areas listed below are part of this integration.
- The recovery copies described below are limited safeguards, not a complete backup system.

> **Recommended rule:** Close the app on the current device, wait for its shutdown push to succeed, and only then start the app on the next device.

## Prerequisites

On each device:

1. Have a Proton account with Proton Drive access.
2. Install and configure the Proton Drive command-line client. The application launches the executable `proton-drive` by default; the setting labelled for the CLI can point to a different executable path/name if needed. Ensure it is usable by the same user account that runs the app.
3. Open the app’s **Settings → Proton Sync** window and use **Login**. The app runs `proton-drive auth login`; credentials are managed by the CLI and are **not stored by this application**. The window also exposes **Logout**.
   - On Linux, the CLI opens the browser for authentication.
   - On Windows, the app looks for the authentication URL emitted by the CLI and opens it in the default browser.
4. Verify that the CLI path and remote root in the Proton Sync window are correct, then save settings.
5. Keep Proton Sync enabled if you expect automatic startup pulls and close-time pushes. It is enabled by default in the current settings, but check the setting on every device.

The default CLI executable is `proton-drive`. The default remote application root is `/my-files/oaiResponsesAvalonia`. The remote-root setting must be a non-empty POSIX-style path beginning with `/`; avoid pointing two unrelated app installations at the same remote root.

## What is transferred

The combined workflow handles **regular files first, then the database snapshot**. The remote layout beneath the configured root is:

| Remote area | Local content covered |
| --- | --- |
| `images/` | The configured images folder, excluding the separately handled saved-images directory. |
| `files/` | The configured files folder. |
| `user/` | The configured saved-images directory (defaults to `user` under the images folder). This area has baseline-aware change and deletion reconciliation. |
| `db/` | Numbered, verified SQLite snapshots, named `db-<number>-<device>.db`. |

The local `sync-state.json` manifest records regular-file baselines and the device’s last database snapshot number/hash. The same manifest is used by both regular-file and database synchronization. Do not delete or copy it casually: losing it can make existing remote content appear untracked and can block a database push until a pull establishes a baseline.

Regular files outside the configured areas are not included. The database in use is `AppDbContext.DatabaseFilePath` (normally the app’s `localhistory.db` under its local application data directory); this is not a promise that every file in `AppRoot` is synced.

## Startup workflow: pull before opening the database

When Proton Sync is enabled, application startup does the following:

1. Shows a Proton Sync progress window.
2. Runs the combined pull: reconcile/pull the regular-file areas, then pull the newest database snapshot if available.
3. Opens the main window and initializes normal application use after that attempt.

Allow the startup pull to finish and read its output before working. A successful pull reports `Ok`. If the pull returns a conflict or failure, the app **still opens using local data** and displays a warning. That is a deliberate non-blocking startup behavior, not evidence that this device has the latest data.

A regular-file conflict or failure stops the combined workflow before the database operation is attempted. In particular, a startup warning can mean that the database snapshot was never checked or downloaded. Resolve the regular-file issue and use the combined pull again before relying on this device as the continuation of another device’s session.

If no remote database snapshot exists yet, pulling the database is a no-op. This is expected for a fresh remote root. A later push can establish the first snapshot, provided the regular-file phase succeeds.

## Normal device-switch workflow

### First-time setup

1. Install the app and Proton Drive CLI on both devices and authenticate each CLI separately.
2. Use the same intended remote root on both devices. Confirm it in **Settings → Proton Sync** on each.
3. On the device whose local conversations/files should become the initial shared state, run the combined **Push files and database** operation in the Proton Sync window, or close the app and allow its automatic shutdown push.
4. Wait for an `Ok` result. On the other device, start the app and allow the automatic startup pull to finish before use.

A device with no recorded database baseline cannot push over an already-existing remote database snapshot. The database service reports a conflict and asks for a pull first. This guard is intentional; use the combined pull to establish the baseline rather than forcing a first push.

### Every subsequent handoff

1. Finish work on the current device and close the application normally.
2. Wait until the shutdown progress window reports success and the app actually closes.
3. Only then start the app on the destination device.
4. Wait for the startup pull to finish. If it reports anything other than `Ok`, stop and inspect/resolve the issue before continuing or switching again.
5. Work on that one device, then repeat the close-and-wait handoff.

The numbered remote database snapshot is the handoff source of truth when its number is newer than the local recorded baseline. Pull verifies the download’s metadata and content before replacing the local database. It refuses ambiguous duplicate highest-numbered snapshots and refuses an older remote snapshot when local sync state records a newer one.

## Closing workflow: push before exit

With Proton Sync enabled, the main window’s normal close action is intercepted:

1. The app keeps the main window open and displays a progress window.
2. It pushes regular files first. Only if that phase returns `Ok` does it try to push a database snapshot.
3. If the combined push succeeds, the app closes.
4. If it does not succeed, the app explains that recent changes may remain only on this device. Choose **Retry** to try again or **No** to close anyway.

Choosing to close anyway permits exit; it does **not** confirm that the data was uploaded. Do not start the other device assuming the latest work is present remotely. If the failed push was caused by a conflict, retrying without resolving the conflict is unlikely to help.

When Proton Sync is disabled, the automatic startup pull and close-time push are bypassed. Manual sync actions also require Proton Sync to be enabled.

## Multiple-process and concurrency pitfalls

Treat the remote root as a **single-writer handoff location**, not a shared live workspace.

- Do not use the app on two devices at once with the same remote root. A second device can pull an older snapshot while the first device still has unsent changes, then diverge.
- Avoid launching multiple app instances or manual sync operations against the same local app data and remote root. The integration’s `SemaphoreSlim` guards prevent overlapping operations within the relevant process/runtime; they are **not a cross-process or cross-device lock** and do not provide a distributed lease.
- Do not manually run a push while the app is open and changing the SQLite database. The snapshot operation is designed to make a database snapshot, but parallel app activity and multiple sync clients undermine the sequential handoff model.
- Do not copy `sync-state.json` between devices as a substitute for pulling. It contains device-specific state as well as baselines.
- A database push compares the highest remote snapshot number to the local manifest’s last synced number. A mismatch, duplicate highest number, or missing initial baseline produces a conflict rather than silently replacing the remote snapshot. Pull or investigate the remote snapshots; do not delete/rename remote snapshots just to force a push.
- A completed regular-file push/pull is not sufficient if the combined workflow ended with `Conflict` or `Failed`: the database phase is intentionally skipped unless regular-file sync returns `Ok`.
- If a manual database pull replaces the local database while an app instance is open, close and restart that app before continuing. Database contexts/connections may have already been initialized against the previous file.

## Regular-file conflict behavior

The regular-file service is conservative, and the `images`/`files` areas are not general bidirectional merge folders:

- Pull downloads files that are absent locally. If a same-path file exists on both sides with different content, neither copy is overwritten and the workflow reports a conflict.
- Push uploads files absent remotely. Existing same-path files with differing content are not replaced in these areas; the workflow reports a conflict.
- The `user` area uses the local manifest baseline to distinguish local-only, remote-only, and concurrent edits. A local-only or remote-only edit can be transferred after verification. If both sides changed the same file differently, the local version is preserved as a uniquely named conflict copy, while the remote version remains at the original path and is downloaded locally. Review both versions and resolve the conflict deliberately.
- For tracked `user` files, deletions are handled conservatively and may be moved to Proton Trash or to the local backup folder described below. Review logs and backups before assuming a deletion is permanent or fully propagated.

New files are uploaded in batches grouped by their destination folder and checked against a fresh remote listing. Only files accepted by the local scan are uploaded; symlinks, non-portable paths, the separately handled saved-images subtree, and temporary `user` files are excluded. Remote listings still walk the tree, and changes or deletions of tracked `user` files require additional safety checks.

The progress window’s output is the best diagnostic record. The overall result statuses are `Ok`, `Conflict`, and `Failed`; a conflict is not a successful clean handoff.

## Backups and working folders

Backup and temporary paths are based on the configured `AppRoot`, unless stated otherwise. With the default local app data path, `AppRoot` normally points to the app’s data directory.

| Path | Contents and purpose |
| --- | --- |
| `<AppRoot>/backups/proton-sync/database/` | Before installing a pulled database snapshot, the current local database is captured as a timestamped `localhistory-*.db` SQLite snapshot. This includes committed WAL contents through SQLite snapshot creation. |
| `<AppRoot>/backups/proton-sync/user/` | A tracked local file in the `user` area that is confirmed to have been deleted remotely may be moved here. Its relative subfolder is retained; a timestamp suffix is added if the backup name already exists. |
| `<AppRoot>/tmp/proton-db-sync/` | Temporary download/snapshot working area for database synchronization. The service attempts to remove it when the operation finishes. It is not a backup location. |
| `<AppRoot>/tmp/proton-sync/` | Per-transfer temporary folders for regular-file downloads. These are intended to be cleaned up after transfer. |
| `<AppRoot>/sync-state.json` | Sync manifest and baselines. This is operational state, not a user-data backup. |

The regular-file backup described above applies to the `user` saved-images area’s confirmed remote deletion case; it does **not** imply that every replaced, deleted, or conflicting file in every area is backed up. Keep independent backups of important data.

The default `AppRoot` is derived from the app’s local application data directory. On Windows this is typically `%LOCALAPPDATA%\oaiResponsesAvalonia`. On Linux it is whatever .NET resolves for `Environment.SpecialFolder.LocalApplicationData` (the app uses `~/.local/share` only if that lookup is empty), followed by `oaiResponsesAvalonia`. The database path is shown separately in Proton Sync settings and is normally the same data directory’s `localhistory.db`. If `AppRoot` or the database path has been customized, use the paths shown by the app rather than assuming these defaults.

## Troubleshooting checklist

### CLI or authentication problem

- Check that `proton-drive` (or the configured executable) can be started by the app’s user account.
- Verify the CLI executable path in the Proton Sync window.
- Use **Login** and inspect the captured output. Authentication is CLI-managed; the application does not keep account credentials.
- Confirm the remote-root path is correct and identical on the devices intended to hand off data.

### Startup pull did not complete

- Read the progress output and warning summary; determine whether the status is `Conflict` or `Failed`.
- Remember that the app continues with local data after an unsuccessful pull.
- If the regular-file phase did not return `Ok`, the database phase was not attempted. Resolve that issue and run the combined pull before continuing.

### Shutdown push did not complete

- Choose **Retry** only after checking whether the reported issue is transient or has been resolved.
- If the output reports a snapshot-number mismatch or missing baseline, run a combined pull and verify it before attempting the next handoff.
- If you choose to close anyway, treat the work as local-only until you verify it on the other device.

### Conflicting files or snapshots

- Keep both devices closed while investigating.
- Review the exact conflicting paths, local copies, `user` conflict copies, and local database backups.
- Do not manually remove the manifest or remote snapshot files to bypass guards.
- Once you have selected the intended data, establish a clean baseline with the appropriate pull/push workflow and verify an `Ok` result before resuming normal device switching.

## Quick operating checklist

### Before starting work on a device

- [ ] Other device is closed and its last shutdown push completed with `Ok`.
- [ ] Proton CLI is authenticated and Proton Sync is enabled.
- [ ] Startup pull completed with `Ok` before editing or creating conversations.

### Before switching devices

- [ ] Close the app normally on the current device.
- [ ] Wait for shutdown push to report `Ok` and for the app to close.
- [ ] Start the other device only after the first process has exited.
- [ ] Confirm its startup pull reports `Ok` before continuing.

### Before accepting a failed push

- [ ] Understand that closing anyway may leave recent changes only on this device.
- [ ] Preserve local files and inspect the sync output/backups before trying another device.
