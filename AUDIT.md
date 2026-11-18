# OSCleaner 0.9.0 — Security and Correctness Audit

> **Remediation:** every finding below is mapped to a 0.10.0 change in [REMEDIATION-0.10.0.md](REMEDIATION-0.10.0.md).

**Date:** 2026-11-18
**Target:** `D:\OScleaner` — source (`src/`, `tests/`, `scripts/`), the published artifact (`dist\win-x64`), and `README.md`
**Method:** Read-only code review across eight risk slices (cleanup/deletion, browser privacy/SQLite, process pausing/Win32, driver updates/WUA, software updates/WinGet, system repair/DISM-SFC, WPF UI/lifecycle, build/dependencies/docs), plus a full test-harness run and targeted on-disk verification (signature, extraction directory ACLs, resolved native-library hashes, report sizes).

**Overall verdict:** This is a carefully engineered, security-conscious application. The destructive paths are bound to private, single-use, identity-checked review evidence, and the automated harnesses genuinely exercise them. The audit found **no critical defect and no path to deleting a file outside the private scan snapshot under normal operation**. It did find **one high-severity privilege-escalation chain** (self-elevation of an unsigned, user-writable binary), **seven medium-severity defects**, and a set of low-severity hardening and honesty issues. The main themes are: trust in ambient environment paths, Windows APIs that block the UI thread, report/history growth, and release hygiene.

---

## 1. Executive summary

| Severity | Count | Headline |
|---|---|---|
| Critical | 0 | — |
| High | 1 | Elevation loads code from a same-user-writable location; the binary is unsigned and native libraries self-extract into `%TEMP%` |
| Medium | 7 | Ambient `%TEMP%` trust; scheduled cleanup overrides an open review; cookie keep lists keyed to a path hash; 16 MiB report-export cap vs unbounded reports; release folder ships maintainer data; WUA COM on the UI thread; elevated report writes bypass the reparse guard |
| Low / info | 29 | Accuracy, partial scans, hardening, test/release process, documentation drift |

**What is demonstrably strong** (see §4): scan→clean binding, held-handle identity and metadata revalidation, reparse/junction rejection, no SQL-injection surface in browser cleaning, rollback-guaranteed SQLite transactions with bookmark/password preservation checks, single-use expiring plans for driver/software/repair/Recycle Bin actions, fixed command catalog with no shell, and non-elevated-by-default operation.

**What a reader should take away:** fix H-1 before shipping to shared or semi-trusted machines; treat the medium items as release-blocking for a product whose core promise is "nothing is deleted without review"; the low items are a backlog, not an emergency.

---

## 2. Baseline

### 2.1 Build and tests

Run with `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\test.ps1` (the machine's execution policy blocks the script by default).

- **All 11 harnesses exited 0**, reporting between 9 and 103 scenarios each (over 400 named checks in total):
  - Core/cleanup/recycle 46, SystemTools 20, Scheduling 9, ProcessPause 42, ResourceMonitor 13, BrowserPrivacy 33 scenarios (208 assertions), BrowserPaths 53 assertions, SystemRepair 43 scenarios (174 assertions), DriverUpdates 103 scenarios (454 assertions), SoftwareUpdates 34 scenarios (467 checks), Windows portability 15 scenarios (66 checks).
- **One privilege-dependent test skipped:** `SKIP file symbolic link is rejected without modifying target` — the non-elevated test process cannot create symbolic links. Junctions are still tested.
- **No real system mutation occurred in tests:** no DISM/SFC command, no driver download/install/rollback, no WinGet installer, no real browser profile. The suites use fakes and generated fixtures, as the README states.
- The `dotnet` SDK is 10.0.303; the solution targets `net10.0` / `net10.0-windows10.0.26100.0`.

### 2.2 Published artifact

- `dist\win-x64\OSCleaner.exe` (73,244,645 bytes, 2026-11-12 20:13:51) is newer than the newest source file (20:13:24), consistent with a publish after the last edit.
- `Get-AuthenticodeSignature` → **NotSigned**.
- `dist\win-x64\Data` contains the maintainer's live data: two cleanup reports (17,775,052 and 11,558,208 bytes) listing full `C:\Users\Brian\...` paths, one software-update report, and four activity records.
- The built native SQLite library does **not** match the declared 3.53.3 package (SHA-256 `6AD8E1…`, 1,972,224 bytes vs. the 3.53.3 package's `B7385D…`, 1,978,880 bytes); the resolved graph contains the transitive `SQLite/3.53.4` meta-package, so the effective library is 3.53.4 (see L-19).

### 2.3 Coverage limits

This was a static review plus the existing harnesses. No real browser profile, DISM/SFC run, driver install/rollback, or WinGet install was executed. Windows API semantics (share modes, single-file extraction reuse, `GetFinalPathNameByHandle` behavior through junctions) were partly reasoned from documentation and observed machine state rather than measured end-to-end. Findings that depend on such behavior are marked accordingly.

---

## 3. Findings

### 3.1 High

#### H-1 — Self-elevation runs code from a same-user-writable location; the binary is unsigned and native libraries self-extract into `%TEMP%`

**Evidence**

- `scripts/build.ps1:22-34` publishes single-file with `-p:IncludeNativeLibrariesForSelfExtract=true`.
- On this machine the extraction directories exist under `%TEMP%\.net\oscleaner\<id>\` (e.g. `D3DCompiler_47_cor3.dll`, `e_sqlite3.dll`, `wpfgfx_cor3.dll`) and the current user has **FullControl** on them:
  `NT AUTHORITY\SYSTEM`, `BUILTIN\Administrators`, `CS-ADMIN\Brian` → FullControl.
- `src/OSCleaner.App/MainWindow.SystemRepair.cs:83-90` and `src/OSCleaner.App/MainWindow.Drivers.cs:83-86` elevate `Environment.ProcessPath` with `Verb = "runas"` after checking only `Path.GetFileName(executable) == "OSCleaner.exe"`. There is no signature, ACL, ownership, or held-handle check.
- The executable is unsigned (§2.2).

**Failure scenario.** An attacker with code execution as the user at medium integrity (the normal malware position) either:

1. replaces `D3DCompiler_47_cor3.dll`/`e_sqlite3.dll`/`wpfgfx_cor3.dll` in `%TEMP%\.net\oscleaner\<id>\` (which .NET reuses without re-hashing on later runs), or
2. replaces `OSCleaner.exe` in a user-writable portable folder while the app is running.

The user then clicks **Open administrator repair workspace** (or **Open administrator driver workspace**) and approves the UAC prompt. The elevated child loads the tampered native library or the planted executable and runs it as administrator. The UAC prompt shows an unsigned `OSCleaner.exe`, but users of a portable "no installer" tool are conditioned to expect that.

**Preconditions (important).** Same-user write access to the app folder or the extraction directory, plus the user's normal consent to the elevation prompt. This is a local privilege escalation on split-token administrator accounts, not a remote attack.

**Recommendation.** Do not self-extract native libraries: publish with `IncludeNativeLibrariesForSelfExtract=false` and ship native dependencies app-local, or set a protected `DOTNET_BUNDLE_EXTRACT_BASE_DIR`. Independently, make elevation trustworthy: sign the binary, refuse to elevate when the app folder is writable by non-administrators, and open the executable with `FILE_SHARE_READ` (deny write/delete) and verify `GetFinalPathNameByHandle` plus the Authenticode signature before launching it. A signed elevated helper that validates the caller's intent would close the class.

**Confidence:** confirmed by independent adversarial verification (high).

---

### 3.2 Medium

#### M-1 — The default "User temporary files" category trusts ambient `%TEMP%`, and `IsValidCleanupRoot` accepts roots *inside* protected folders

**Evidence**

- `src/OSCleaner.Core/CleanupCatalog.cs:13` — `new("user-temp", …, [Path.GetTempPath()])`, selected by default.
- `src/OSCleaner.Core/PathSafety.cs:47-48` — the guard rejects a candidate root only when a forbidden path is **inside** it: `!forbidden.Any(p => IsWithin(p, fullPath))`. It never rejects a root that is itself inside `MyDocuments`, `Desktop`, `Downloads`, or `UserProfile`.
- The same check is repeated at deletion time (`CleanupEngine.cs:194`).

**Failure scenario.** `TEMP` is redirected into a personal tree — by the user, an installer script, a profile-migration tool, or any medium-integrity process writing `HKCU\Environment`. With `TEMP=C:\Users\Brian\Documents\Taxes`, the app presents every file older than 24 h under `Taxes` as "User temporary files". A reviewed clean permanently deletes them; with scheduled auto-clean enabled, no review is shown at all. The review grid does list full paths, which is the mitigating factor.

**Recommendation.** Pin the user-temp root to the canonical per-user temp location (`LocalApplicationData\Temp`, or `GetTempPath2`) and reject the category if the ambient path does not resolve there. Separately, reject roots nested inside personal folders while keeping an explicit allow-list for known cache subdirectories. Show the resolved root in the review UI. Add a regression test for a root nested in `MyDocuments`.

**Confidence:** confirmed; severity corrected from high to medium by adversarial verification (non-default TEMP, no trust boundary crossed, paths visible in review).

#### M-2 — Scheduled auto-clean ignores an open review and can delete files the user deliberately unchecked

**Evidence**

- `src/OSCleaner.App/MainWindow.xaml.cs:414-442`. `TimerTick` guards only `_dialogOpen`, `_softwareWorkspace`, `_softwareBusy`, and `_busy`; it never checks `_scan`/`ReviewPanel`.
- It builds `CreateOptions(defaultsOnly: true)` (ignoring the user's category checkboxes), scans, then `InvalidateScan()` **after** calling `_engine.Clean(result, result.Files.Select(…))`.
- The comment at line 427 — "A scheduled operation must never replace a review the user is editing" — describes a protection the code does not implement.

**Failure scenario.** At 17:55 the user scans, unchecks `%TEMP%\setup-payload.exe` or a save file, and leaves the Review panel open. At 18:00 the scheduled auto-clean runs, deletes every file from a fresh default-category scan (including the unchecked one), and only then discards the review. Deletion is permanent.

**Recommendation.** Defer the scheduled job while a reviewed plan exists (`_scan is not null`), or require an explicit discard confirmation. Honor the current category selection rather than `SelectedByDefault`, and correct the comment.

**Confidence:** confirmed in code.

#### M-3 — Cookie keep lists are keyed to a hash of the profile's absolute path, so a moved profile silently reverts to clear-all

**Evidence**

- `src/OSCleaner.Core/BrowserProfileCatalog.cs:65-70` — `identifier = SHA256(root.ToUpperInvariant())`; `BrowserProfile.Id = browserId + ":" + identifier`.
- `src/OSCleaner.Core/CookieKeepListStore.cs:22` — lists are stored and read by that id; stale keys are never pruned or reported.
- `src/OSCleaner.Core/CookieKeepList.cs:29` — an empty list returns `false` for every host, i.e. clear all.

**Failure scenario.** A Firefox profile is restored under a new directory name, copied to another Windows account, or a Chromium profile directory is re-created. Discovery produces a new `Profile.Id`; the keep list loads as empty; the user re-previews (counts now show "0 kept"), confirms, and every cookie is removed — including the sites they had explicitly preserved. The old policy still sits unused in `Data/cookie-keep-lists.json`.

**Recommendation.** Key by browser plus profile directory name (or store and re-match the rooted path). Warn before cleaning a profile whose stored policy no longer matches. Add a test that moves a fixture profile.

**Confidence:** confirmed.

#### M-4 — Cleanup reports are unbounded, but detailed-report export is capped at 16 MiB

**Evidence**

- `src/OSCleaner.App/MainWindow.xaml.cs:270-281` serializes and writes the full `CleanupResult` with no size limit; `MaximumFiles` allows 250,000 candidates.
- `src/OSCleaner.Core/ActivityHistory.cs:96-99` rejects a detailed report larger than 16 MiB.
- On disk: `dist\win-x64\Data\Reports\cleanup-20261110-220519-….json` is **17,775,052 bytes**, already over the cap.

**Impact.** "Export detailed report" fails for exactly the large cleanups where the audit trail matters most ("Detailed report unavailable: Detailed report exceeds the export limit"). The activity entry remains, but its report cannot be read back through the app.

**Recommendation.** Either write a bounded/summarized report (e.g. per-category totals plus the first N items) or raise/stream the reader limit; keep writer and reader limits in one constant.

**Confidence:** confirmed by code and by the existing artifact.

#### M-5 — The publish directory is also the live `Data` directory, so releases ship the maintainer's history and reports

**Evidence**

- `scripts/build.ps1:19-20` publishes to `dist\win-x64`; the publish does not clean or exclude `Data`.
- On disk: `Data\Reports` holds 29 MB of reports containing full local paths and temp-file names; `Data\Activity` holds four operation records.

**Impact.** Anyone who zips `dist\win-x64` — the documented "copy the portable folder" workflow — distributes the maintainer's file paths and operation history, plus 29 MB of dead weight. The two large reports also expose the M-4 defect.

**Recommendation.** Publish into a clean staging directory and copy only `OSCleaner.exe` and `Microsoft.Management.Deployment.winmd` into the release folder. Fail the build if a release folder contains `Data`. Keep the live `Data` in a separate location.

**Confidence:** observed directly.

#### M-6 — Driver plan preparation activates WUA COM synchronously on the WPF dispatcher

**Evidence**

- `src/OSCleaner.App/MainWindow.Drivers.cs:197` and `:220` call `CreateInstallPlan` / `CreateRollbackPlan` directly in the click handler.
- `src/OSCleaner.Core/DriverUpdateEngine.cs:77` (`CreateInstallPlan`) and the rollback equivalent call `AssertReady()`, which calls `_backend.Inspect()` — Windows Update Agent activation and registry reads.
- `_busy` / `_driverBusy` is not set until `DriverActivity` runs afterwards (`:206`), so the window is fully interactive but frozen, with no Stop button and no cancellable token.

**Impact.** A slow or stalled Windows Update Agent freezes the UI after the user clicks Install/Rollback, before any progress or cancel affordance appears. A user may kill the process; the WUA call is orphaned.

**Recommendation.** Add `CreateInstallPlanAsync`/`CreateRollbackPlanAsync` that run `Task.Run` (as the software-update engine already does), set the busy state first, and re-verify the selected row after the await.

**Confidence:** confirmed.

#### M-7 — Elevated workspaces write report and activity files through an unvalidated `Data` path

**Evidence**

- `_dataFolder = Path.Combine(AppContext.BaseDirectory, "Data")` (`MainWindow.xaml.cs:33`).
- Report writes do `Directory.CreateDirectory(folder)` then `File.WriteAllText` (`MainWindow.xaml.cs:264-281`, `MainWindow.Drivers.cs:248`, `MainWindow.SystemRepair.cs:205-212`, `MainWindow.Activity.cs:38-42`) with no `PathSafety.HasReparseAncestor` check.
- The Core writers do guard: `ActivityHistory.cs:47-50`, `DriverBackupStore`'s `DirectoryLease`, `WinGetMetadata.cs:53-60`.

**Failure scenario.** An attacker who can write the app folder creates `Data` or `Data\Reports` as a junction to a privileged directory. The elevated repair/driver workspace then creates report/probe files at the target with administrator rights (GUID names and JSON content, so this is privileged file creation and path disclosure, not arbitrary code execution).

**Recommendation.** Route every `Data` read/write through a single guarded helper (or the Core `DirectoryLease`), applying the same reparse/junction rejection the Core already uses.

**Confidence:** confirmed in code; impact bounded.

---

### 3.3 Low and informational

| ID | Area | Finding | Evidence |
|---|---|---|---|
| L-1 | Cleanup | Hard links are ignored; a deleted link is reported "Deleted" with full bytes even though the data survives and no space is reclaimed | `WindowsFileDeletion.cs:50-61` reads `NumberOfLinks` but never checks it; `Models.cs:33` sums full sizes |
| L-2 | Cleanup | One transient directory error aborts the rest of a root's traversal, yielding a silently partial scan | `CleanupEngine.cs:51-61` — `HasReparseAncestor` throws past the inner catch to the outer catch at `:107-111` |
| L-3 | Cleanup | Running-application guard is image-name-only; renamed/portable browsers and browsers started mid-clean are not detected | `CleanupEngine.cs:224-234`; catalog names only |
| L-4 | Cleanup | Exclusions are accepted without an existence check or canonicalization; a typo or 8.3 alias silently protects nothing | `MainWindow.xaml.cs:444-448`; `PathSafety.IsWithin` is lexical |
| L-5 | Performance | Per-candidate revalidation (two `IsValidCandidate` calls plus a process enumeration) dominates large cleanups | `CleanupEngine.cs:143-144`; repo's own audit measured ~4.45 ms per process lookup |
| L-6 | Browser privacy | Keep-list file is read with no size cap and no reparse check, unlike activity history | `CookieKeepListStore.cs:8-15`; compare `ActivityHistory.cs:47-50,65` |
| L-7 | Browser privacy | One malformed keep-list entry disables the whole browser-privacy page; `_browserProfilesLoaded` blocks retry | `CookieKeepListStore.cs:8-15`; `MainWindow.BrowserPrivacy.cs:32-35` |
| L-8 | Browser privacy | IP-literal, `localhost`, single-label and underscore hosts are never removed once any keep list exists, and cannot be listed | `CookieKeepList.cs:21-22,27-34` |
| L-9 | Browser privacy | Cancellation before a database starts leaves it out of the result entirely (no Cleared/Skipped/Cancelled item) | `BrowserPrivacyEngine.cs:95-98` |
| L-10 | Browser privacy | A post-commit exception is reported as "Skipped, 0 removed" although the cleanup committed | `BrowserPrivacyEngine.cs:120-133` |
| L-11 | System repair | SFC lacks DISM's explicit `Error:` detection; an exit-0 error line becomes `NeedsReview`, which can authorize a repair | `RepairResultInterpreter.cs:68` vs `:92-129` |
| L-12 | Drivers | Install/rollback may start after the 15-minute review window because `AssertFresh` is not rechecked after download/export | `DriverUpdateEngine.cs:92` vs `:117-127` |
| L-13 | Software updates | Publisher continuity is displayed but never enforced; a catalog ownership change updates an installed app without a publisher comparison | `SoftwareUpdatePolicy.cs:19-27,49-54` |
| L-14 | Activity history | The 10,001-file cap is applied before time ordering, so the newest entries can be omitted; nothing prunes Activity/Reports | `ActivityHistory.cs:59-79` |
| L-15 | Lifecycle | Clicking X during any busy operation releases all process pauses even though the close is then cancelled | `MainWindow.xaml.cs:56-62` |
| L-16 | UI | Report export serializes the entire scan on the UI thread before the save dialog, outside any `try` | `MainWindow.xaml.cs:253-263` |
| L-17 | Settings | `preferences.json` uses a fixed `.tmp` name while other Data writers use GUID staging; concurrent portable copies can interleave | `MainWindow.xaml.cs:398-399` |
| L-18 | Portability | Running from a UNC path makes `PathSafety.Normalize(AppContext.BaseDirectory)` throw, aborting every scan/clean (fail-safe but unusable) | `PathSafety.cs:64-72`; `MainWindow.xaml.cs:91-93` |
| L-19 | Dependencies | Declared `SQLitePCLRaw.lib.e_sqlite3` 3.53.3 is overridden to 3.53.4 by the transitive `SQLite` 3.53.4 meta-package; README still says 3.53.3 | `OSCleaner.Core.csproj:4-6`; built `e_sqlite3.dll` SHA-256 `6AD8E1…` ≠ 3.53.3 package `B7385D…` |
| L-20 | Tests | A skipped harness exits 0, so `test.ps1` reports "Passed 11" even when a suite ran zero assertions; the harness list is hardcoded | `scripts/test.ps1:15-27`; `tests/OSCleaner.ProcessPause.Tests/Program.cs:4-7` |
| L-21 | Process | No version control (no `.git`), no code signing, no license, no SBOM, no third-party NOTICE for the MIT WinGet components | repository root; unsigned artifact |
| L-22 | Drivers | Recovery export is hashed from a user-writable folder and is not bound to the reviewed INF (the `backup.InfName` equality check is vacuous because the exporter copies the requested name) | `DriverBackupStore.cs:32-33,113`; `DriverUpdateEngine.cs:121` |
| L-23 | Drivers | Inventory freshness is stamped with scan completion time rather than device-capture time | `DriverUpdateEngine.cs:55` |
| L-24 | Software updates | Software updates reuse the driver-oriented maintenance preflight and are refused with a driver-specific message when any `dism`/`sfc`/`pnputil` is running | `WindowsSoftwareUpdateBackend.cs:75` |
| L-25 | Docs | README's feature table and browser-privacy workflow still say keep lists are planned and "all cookies" are removed | `README.md:41,65` vs `README.md:244-255` |
| L-26 | Process pausing | The protected-process denylist is name/path based; a renamed or hard-linked copy of a listed tool (`pwsh`, `conhost`, `anydesk`, …) passes every check and can be suspended | `ProcessControlPolicy.cs:94-106`; image identity would need `GetFinalPathNameByHandle` |
| L-27 | Process pausing | Ancestors are identified by Toolhelp parent PID; after an ancestor exits and its PID is reused, an unrelated process becomes ineligible with a misleading "started OSCleaner" reason | `ProcessControlPolicy.cs:199-212` |
| L-28 | Process pausing | `WindowsProcessPauseLease.Acquire` is public, requests `PROCESS_SET_INFORMATION` it never uses, and performs no policy check, so a future caller could suspend an elevated or SYSTEM process | `WindowsProcessPauseLease.cs:17` |
| L-29 | Process pausing | `ProcessPauseController` holds `_gate` across policy and SCM work; UI queries can block on a slow Service Control Manager | `ProcessPauseController.cs:41-58` |

L-2, L-3, L-4, L-9, L-10, L-14, L-15, L-17, L-18, L-20, and L-25 are small, self-contained fixes. L-1/L-22 affect the honesty of what the app reports rather than the safety of what it deletes. L-26–L-29 are defense-in-depth for a feature that already refuses elevated, protected, service, and critical processes.

---

## 4. Verified protections (what an attacker or a bug would have to defeat)

These were traced in code and, where noted, exercised by the harness run. They are the reason the headline is "no critical defect".

**Cleanup and deletion**
- The deleted set is a strict subset of the private scan snapshot; `selectedPaths` can only narrow it. A forged or mutated `ScanResult` fails closed (`CleanupEngine.cs:128-137,168-175`; test: *forged scan cannot authorize deletion*, *mutating displayed snapshot cannot add candidates*).
- Each delete re-opens the file with `ReadAttributes | DeleteAccess` and `ShareRead` only, then re-verifies volume serial + full 128-bit `FILE_ID_INFO`, size, creation time, last-write time, and `GetFinalPathNameByHandle` on that held handle (`WindowsFileDeletion.cs:50-61,89-97`).
- Junctions/reparse points are rejected at scan, at clean, and for every ancestor; no product code calls `Directory.Delete`.
- Age checks are applied at scan and again at clean, with the stricter of the two cutoffs (`CleanupEngine.cs:81-89,145,186-190`).
- Cancellation produces honest partial results with `Cancelled=true`.

**Browser privacy**
- No SQL-injection surface: identifiers come only from validated allow-lists and are quoted; keep domains are passed as a bound argument to a registered C# function (`BrowserPrivacySql.cs:356-360,424-463`).
- Preview identity (DB+WAL byte fingerprint, schema fingerprint, record count) is rechecked inside the writer transaction; rollback is guaranteed by `using` disposal (`BrowserPrivacyEngine.cs:101-127`).
- Passwords are never opened; bookmarks/downloads/kept cookies are hashed before and after and compared with `FixedTimeEquals` (`BrowserPrivacySql.cs:113-114,137-139`).
- Hardlinks (`NumberOfLinks == 1`), junctions, alternate paths, and running browsers are rejected, repeatedly (`BrowserDatabaseGuard.cs:52-99,138-159`).
- Fail-safe opening: `trusted_schema=OFF`, extensions disabled, `query_only` for scans; unknown/trigger/view/generated-column schemas are refused.

**Process pausing**
- PID reuse is prevented by re-verifying creation time and image path on the same handle used for `NtChangeProcessState` (`WindowsProcessPauseLease.cs:51-62`); every native failure becomes a fail-closed block (`ProcessControlPolicy.cs:138-142`).
- Extensive denylist of system/security/remote-access processes, token checks (user, session, elevation, UIAccess, AppContainer, service/scheduled-task SIDs, interactive logon), critical-process check, and protection-level check (`ProcessControlPolicy.cs:77-136`).
- No `TerminateProcess`/`Kill` exists in `src`; handles are non-inheritable; the freeze dies with OSCleaner.

**Driver, software, repair, Recycle Bin**
- Plans are reference-keyed (`ConditionalWeakTable`), generation-bound, single-use, and expiring; forged/copied plans are rejected.
- Driver installs re-resolve the exact update ID/revision and offer on the same worker and require a verified recovery export before installation (`DriverUpdateEngine.cs:102-129`).
- Software updates re-resolve every reviewed field immediately before the installer and require an exact post-install version plus re-proved identity (`SoftwareUpdateEngine`, `SoftwareUpdatePolicy.VerifiedInstalled`).
- Repair commands are a fixed catalog, launched from a verified, non-reparsed `System32` path, with `UseShellExecute=false` and `ArgumentList` only; output is rendered as plain text (`SystemRepairWindows.cs:83-110`).
- WinGet metadata is SHA-256-verified on the same handle that is then held read-only for process lifetime, with final-path and reparse checks; mismatched files are never overwritten (`WinGetMetadata.cs:120-179`).

---

## 5. Assurance gaps and test coverage

1. **No end-to-end destructive test.** The suites deliberately never run DISM/SFC, install a driver, run a WinGet installer, or touch a real browser profile. That is the right choice for CI, but it means the COM interop, WUA/SetupAPI behavior, and real Chromium/Firefox schema compatibility are unproven. A disposable-VM test matrix is the missing layer.
2. **Browser schema allow-lists are unverified against current browsers.** `Validate()` rejects the whole database on any unrecognized table, index, generated column, or FK. A new Chromium History table or a Firefox generated column would make real profiles silently skip cleaning. Fail-safe, but potentially a no-op in the field.
3. **Skipped suites count as passed.** The process-pause harness prints `SKIP` and returns 0; `test.ps1` reports it as passed. Report skips separately and exit non-zero (or a distinct code) when a required suite skips.
4. **The published artifact is not rebuilt or verified in this audit.** Source and artifact timestamps are consistent, but there is no reproducible-build or signature check tying them together.
5. **No dependency/security scanning.** No NuGet lock file, no advisory scan, no SBOM. The declared SQLite pin is already inaccurate (L-19).
6. **No version control.** Without `.git` there is no review trail, no diffable history, and no way to audit regressions or attribute changes.

---

## 6. Prioritized remediation

**Before any distribution to shared or semi-trusted machines**
1. **H-1**: sign the binary; stop native self-extraction into `%TEMP%`; validate the elevated child (signature, ACL/ownership, held handle) before `runas`.
2. **M-2**: defer scheduled auto-clean while a review is open; honor current selections; fix the misleading comment.
3. **M-5**: publish into a clean staging folder; never ship `Data`.
4. **M-1**: pin `user-temp` to the canonical temp directory and reject roots nested in personal folders.

**Next release**
5. **M-3**: re-key cookie keep lists and warn on orphaned policies.
6. **M-4**: align report writer and reader limits.
7. **M-6**: move WUA plan preparation off the dispatcher.
8. **M-7**: one guarded `Data` writer helper used by every App partial.
9. **L-11, L-12, L-13**: close the "failed check can be reviewed as repairable", "install after expiry", and "publisher continuity" gaps.
10. **L-20, L-19**: honest test reporting; fix the SQLite pin and README version.

**Backlog / hardening**
11. L-1/L-2/L-3/L-4 cleanup accuracy and completeness.
12. L-6–L-10 browser-privacy robustness and reporting.
13. L-14–L-18 lifecycle, settings atomicity, UNC support, UI responsiveness.
14. L-21 process: introduce version control, code signing, a license, an SBOM, and third-party notices.

---

## 7. Limitations of this audit

- No real destructive operation was executed (by design). Findings that depend on runtime COM/WUA/SetupAPI behavior are based on code and documented API contracts.
- The Windows share-mode question in `WindowsFileDeletion.cs` (whether `FILE_READ_ATTRIBUTES`-only ancestor handles block rename) was not empirically resolved; the file's identity, metadata, and final-path checks on the held file handle remain the effective protection either way.
- Network access for CVE/advisory lookup was not used; the audit is code-centric.
- The `dist` artifact was inspected but not rebuilt from source.

---

## Appendix — audit slice coverage

| Slice | Files reviewed | Result |
|---|---|---|
| Cleanup & deletion | `CleanupEngine`, `WindowsFileDeletion`, `PathSafety`, `CleanupCatalog`, `Models`, `MainWindow.xaml.cs` | 1 medium, 6 low; core bindings verified |
| Browser privacy | `BrowserPrivacyEngine`, `BrowserPrivacySql`, `BrowserDatabaseGuard`, `BrowserProfileCatalog`, `CookieKeepList*`, `MainWindow.BrowserPrivacy` | 1 medium, 6 low; no injection or unguarded deletion |
| Process pausing / Win32 | `ProcessControlPolicy`, `ProcessPauseController`, `WindowsProcessPauseLease`, `ResourceMonitor`, `SystemTools`, `MainWindow.Processes` | 4 low; identity and policy verified |
| Drivers / WUA | `DriverUpdateEngine`, `DriverUpdatePolicy`, `DriverBackupStore`, `WindowsDriver*`, `MainWindow.Drivers` | 1 medium, 3 low; plan binding verified |
| Software / WinGet | `SoftwareUpdateEngine`, `SoftwareUpdatePolicy`, `WindowsSoftwareUpdateBackend`, `WinGetMetadata`, `MainWindow.SoftwareUpdates` | 2 low; metadata and review binding verified |
| System repair | `SystemRepairEngine`, `SystemRepairWindows`, `RepairCatalog`, `RepairResultInterpreter`, `MainWindow.SystemRepair` | 1 low; command boundary verified |
| WPF / lifecycle | `App.xaml*`, `MainWindow.xaml*`, `MainWindow.*` partials | 3 medium, 4 low |
| Build / deps / docs | csproj, manifest, scripts, README, `ActivityHistory` | 1 high, 1 medium, 3 low |
