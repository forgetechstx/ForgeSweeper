# Remediation status — OSCleaner 0.10.0

Maps every finding in [AUDIT.md](AUDIT.md) to the change made in 0.10.0. "Done" means
the defect is fixed in code and covered by the harness where practical. "Mitigated"
means the practical attack path is closed or made visible but a residual environmental
requirement remains. "Partial" is called out explicitly.

## High

| ID | Status | Change |
| --- | --- | --- |
| H-1 | Mitigated | `Elevation.Prepare()` verifies the running executable's SHA-256 against a startup hash, resolves its final path, rejects reparse-point paths, and holds a read-only/deny-write handle across the `runas` launch (`src/OSCleaner.App/Elevation.cs`). Unsigned builds show an explicit warning before UAC. `scripts/build.ps1` supports signing with `OSCLEANER_SIGN_CERT_SHA1`. **Residual:** without a code-signing certificate and a protected install location, a same-user attacker who can write the portable folder can still replace the binary before it starts; the app now makes that trust decision visible and refuses post-start replacement. Native self-extraction remains (the portable single-file design); the extraction directory is excluded from cleanup. |

## Medium

| ID | Status | Change |
| --- | --- | --- |
| M-1 | Done | `PathSafety.IsValidCleanupRoot` rejects roots inside Documents/Desktop/Pictures/Music/Videos/OneDrive/Downloads; `CleanupCatalog` uses ambient `%TEMP%` only when it is a valid root and otherwise falls back to the canonical per-user temp folder. Covered by a new Core harness test. |
| M-2 | Done | `TimerTick` postpones a scheduled auto-clean while `_scan` is open, advances the schedule, and reports why. |
| M-3 | Done | `BrowserProfile.Id` is now browser + profile directory name; `BrowserProfileCatalog.LegacyId` supports one-time migration; `CookieKeepListStore.Save` removes the legacy key. |
| M-4 | Done | One `ActivityHistory.MaximumDetailedReportBytes` (64 MiB) is used by the reader; the limit exceeds the largest report the 250,000-file ceiling can produce. |
| M-5 | Done | `build.ps1` publishes to `artifacts\publish\win-x64` and copies only the executable and WinMD into `dist\win-x64`; `scripts/package.ps1` builds a clean archive with `SHA256SUMS.txt`; the build warns when `Data` is present. |
| M-6 | Done | `CreateInstallPlanAsync`/`CreateRollbackPlanAsync` run on the thread pool; the UI sets `_driverPlanBusy`, re-checks the selected row, and keeps the buttons consistent. |
| M-7 | Done | `AppPaths.EnsureDataDirectory` checks every component for reparse points; all report/preferences writers use it. |

## Low / informational

| ID | Status | Change |
| --- | --- | --- |
| L-1 | Done | `DeleteUnchanged` rejects `NumberOfLinks > 1` with an explicit reason; new hard-link harness test. |
| L-2 | Done | Per-directory exclusion/reparse checks moved inside the per-directory `try`; a vanished directory no longer abandons the queue. |
| L-3 | Done (documentation) | README and the workflow now describe the running-application check as recognized process names; a renamed portable browser is not detected. |
| L-4 | Done | Saving an exclusion requires an existing path and resolves its long form (`GetLongPathName`); loading keeps accepting stored paths. |
| L-5 | Improved | `IsValidCleanupRoot` caches forbidden/personal paths and per-root results; the merged process-name union is computed once per category and one process snapshot answers all names. The per-candidate process snapshot is retained for action-time safety, so large cleanups remain slower than a cache-only design. |
| L-6 | Done | `CookieKeepListStore` caps the file at 256 KiB, rejects reparse-point paths on read and write, and uses GUID staging. |
| L-7 | Done | A malformed entry reports the offending profile; the page names the file, resets `_browserProfilesLoaded`, and is retryable. |
| L-8 | Done | IPv4, IPv6 and single-label hosts can be kept exactly; suffix matching is limited to multi-label domains. New harness assertions. |
| L-9 | Done | Cancellation adds "Cancelled / not attempted" items for every remaining selected database. |
| L-10 | Done | The result item is constructed before `Commit`; a post-commit failure can no longer be reported as "Skipped". |
| L-11 | Done | SFC output containing `Error:` is `Failed`, matching DISM; conflict handling included. New interpreter fixtures. |
| L-12 | Done | Install and rollback re-check `ReviewLifetime` after download/export and before entering the native operation. |
| L-13 | Done | `SoftwareUpdatePolicy.SamePublisher` compares vendor names (punctuation/legal suffixes ignored); a mismatch blocks the offer and the confirm dialog shows both publishers. |
| L-14 | Done | Activity history keeps the newest records with a bounded 100,000-file scan and tolerates `FileShare.Delete` readers. Retention remains manual by design (records are not auto-deleted). |
| L-15 | Done | Pauses are released only on the path where the window actually closes. |
| L-16 | Done | `ExportClick` chooses a path first and serializes on the thread pool inside a `try`. |
| L-17 | Done | `preferences.json` uses GUID-suffixed staging and cleans it up in `finally`. |
| L-18 | Done | `BuildExclusions` skips an unusable base directory and the app no longer appends `AppContext.BaseDirectory` twice. |
| L-19 | Done | Removed the direct `SQLitePCLRaw.lib.e_sqlite3` 3.53.3 reference so the bundle's pinned 3.53.4 is used; README updated. |
| L-20 | Done | `test.ps1` derives the harness list from `OSCleaner.slnx`; exit code 2 is reported as a platform skip; the process-pause harness returns 2. The runner self-test was updated. |
| L-21 | Done | Added `LICENSE` (MIT), `THIRD-PARTY-NOTICES.md`, NuGet lock files, `scripts\New-Sbom.ps1` (CycloneDX), a GitHub Actions CI workflow, signing support in `scripts\build.ps1`, and a development-certificate helper. Version control was initialized after validation. |
| L-22 | Partial | Recovery export now requires the exact reviewed OEM INF in `CaptureExport` and `Verify`, so the `InfName` equality check is meaningful. The export directory's DACL is still inherited from the user-writable portable Data folder; hardening it needs an explicit ACL change and was left as a follow-up. |
| L-23 | Done | Inventory evidence is timestamped when the device inventory is captured, not when the WUA search finishes. |
| L-24 | Done | The maintenance preflight message is operation-neutral and names DISM/SFC/PnPUtil. |
| L-25 | Done | README feature table, workflow, SQLite version, build/test sections, and process-pause scope updated; 0.10.0 section added. |
| L-26 | Done | `ProcessControlPolicy` also checks `OriginalFilename`/`InternalName` version metadata, catching renamed copies of protected tools. |
| L-27 | Done | Ancestor identities are captured as `(PID, creation time)`, so a reused PID no longer blocks an unrelated process. |
| L-28 | Done | `WindowsProcessPauseLease.Acquire` is internal (tests use `InternalsVisibleTo`). The audit's suggestion to drop `PROCESS_SET_INFORMATION` was wrong: `NtCreateProcessStateChange` returns `STATUS_ACCESS_DENIED` without it, and the harness caught it. The right is documented and retained. |
| L-29 | Done | `ProcessPauseController.Pause` performs policy inspection and lease acquisition outside `_gate`, re-checks for a concurrent pause under the lock, and disposes a duplicate lease. |

## Validation

Executed on 2026-11-18:

- `dotnet build OSCleaner.slnx -c Release`: succeeded with **0 warnings, 0 errors**.
- `scripts\test.ps1`: **11/11 harnesses passed, 0 skipped** (Core 49, browser privacy 34/34, repair 43/43, drivers 103/103, software 35/35, process-pause 42, and the rest; the Windows portability harness reports one in-harness privilege-dependent symlink skip and still exits 0). Full log: `artifacts/audit-testrun-0.10.0.log`.
- `scripts\build.ps1`: published version **0.10.0**, verified the published WinMD against the pinned NuGet package, copied only the portable files into `dist\win-x64`. Final unsigned executable SHA-256 `073819CC412A6C7BF7A41D8F9E7E3B5063D69E87FBCB71C00832F2BC4B3E1C10` (73,259,423 bytes, 69.9 MiB). The script warned, as intended, that `dist\win-x64` still holds a live `Data` folder from local use.
- `scripts\package.ps1`: created `dist\OSCleaner-0.10.0-win-x64.zip` containing `OSCleaner.exe`, `Microsoft.Management.Deployment.winmd`, `README.txt`, `Unblock-Portable.ps1`, and `SHA256SUMS.txt` (67,309,253 bytes; archive SHA-256 `E2903646D9D9F38AD7E2FD5238D2CA28E9E570AE75F98D7F8D59CB87C92B1CC4`).
- Published executable: FileVersion/ProductVersion **0.10.0**; startup smoke test stayed alive for 5 seconds and was then terminated.
- `--self-test` on the published executable: exit code 0, report `ok: true`, seven checks passed (SQLite capability, cleanup catalog, personal-root rejection, temp root, cookie keep normalization, System Restore API availability, activity history).
- Signing pipeline: a temporary self-signed code-signing certificate was created, a PFX was imported with an ephemeral key set, `build.ps1 -AllowUntrustedSignature` signed the executable, and `Get-AuthenticodeSignature` reported the expected `UnknownError` (untrusted root) with the development signer. The certificate and PFX were then removed and the release was rebuilt unsigned.
- `scripts\New-Sbom.ps1`: generated a CycloneDX 1.5 SBOM with 7 resolved NuGet components.
- NuGet lock files were generated for the normal build/test graph and a locked restore passes. The single-file/RID publish graph uses a separate `packages.publish.lock.json` (ignored by version control) so it cannot rewrite the committed lock files.
- SQLite: the resolved native package is `sqlite/3.53.4` (win-x64 `e_sqlite3.dll` 1,972,224 bytes, SHA-256 `6AD8E149…`), matching the README. The redundant direct `SQLitePCLRaw.lib.e_sqlite3` 3.53.3 reference is gone.
- Added harness coverage: personal-folder root rejection, hard-link skip, portable-settings round-trip/rejection, legacy keep-list migration and malformed-entry reporting, exact-host keep matching, publisher continuity, SFC `Error:` handling.
- The process-pause harness caught that `PROCESS_SET_INFORMATION` is required by `NtCreateProcessStateChange` (the audit's L-28 suggestion to drop it was wrong); the right is restored and documented.
- Not executed: Windows Sandbox (the optional feature is not enabled on this machine), real DISM/SFC, driver installation/rollback, WinGet installer, real browser profiles, and a release signed by a trusted CA certificate. The sandbox script and the disposable-VM matrix are ready for those environments.

## Additional recommendations implemented

Beyond the audit findings:

- **Cleanup-wide mutual exclusion** — `CleanupEngine.Clean` takes a session-wide
  cross-process lease, so a second portable copy reports every selected path as
  skipped instead of racing the first (`CrossProcessMutex.cs`).
- **System Restore checkpoints** — attempted before component-store/file repairs and
  before driver installation or rollback; success or failure is recorded in the
  operation output (`SystemRestore.cs`, `SystemRepairWindows.cs`,
  `DriverUpdateEngine.cs`).
- **Settings export/import** — a validated JSON bundle covering preferences and
  cookie keep lists, with settings-page controls (`PortableSettings.cs`,
  `MainWindow.Settings.cs`, `CookieKeepListStore.Replace`).
- **Structured CBS readiness** — `CBS\SessionsPending` is treated as a pending
  restart, and TrustedInstaller/TiWorker processes block a new servicing command.
- **Signing and verification** — thumbprint/PFX signing in `build.ps1`, a
  development-certificate helper, and full Authenticode chain validation via
  `WinVerifyTrust` before elevation.
- **Supply chain and CI** — NuGet lock files, a CycloneDX SBOM script, a GitHub
  Actions workflow, an MIT license, third-party notices, and a Git repository.
- **Website distribution** — `scripts\New-WebsiteRelease.ps1` generates a
  self-contained download page, versioned ZIP/EXE, checksums, `release.json`, and
  an unblock helper under `dist\site\`; `docs\WEBSITE.md` covers hosting, signing,
  reputation, and SmartScreen.

Still requiring owner resources: a **trusted code-signing certificate** (the only
way to close H-1 completely), and **disposable-VM/hardware testing** for real
DISM/SFC, driver installation, WinGet installers, and released browser profile
schemas.

## Remaining owner decisions

1. **Trusted code-signing certificate** — required to close H-1 completely; sign with `build.ps1` once the certificate is available. The dev-certificate helper is for local testing only.
2. **License review** — the project now ships an MIT `LICENSE`; confirm that is the intended license before distributing source.
3. **Backup-directory ACL** — if driver recovery exports must resist same-user tampering, create the export root with an administrator-owned DACL.
4. **VM/hardware validation** — run `scripts\Test-InWindowsSandbox.ps1` and the matrix in `tests\INTEGRATION.md` against real DISM/SFC, a disposable test device, WinGet installers, and released browser profiles.
