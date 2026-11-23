# ForgeSweeper 0.12.0 audit

Audit date: 2026-11-23 (America/Mexico_City)
Revision: 21556b543bfb916a33134b9113ebde3c839c4649 (local main and release tag v0.12.0)

The public release is currently inaccessible. The application review also found a default cleanup scope issue and cases where current exclusions or schedule settings can be lost or ignored. The released binary passed its standalone self-test and the local test harnesses passed.

## Findings

| Priority | Finding | Evidence |
| --- | --- | --- |
| P1 release | Public source, downloads and privacy policy are inaccessible | Confirmed remotely |
| P1 safety | Redirected TEMP can put ordinary files in a default unattended cleanup scope | Confirmed in a scan-only fixture |
| P2 safety | Open copies continue using stale cleaning and schedule settings | Snapshot behavior reproduced and application path traced |
| P2 settings | Damaged settings silently drop exclusions and prevent recovery through Import | Replacement failure reproduced and application path traced |
| P2 hardening | Some portable writers create directories before validating their path | Confirmed by code review |
| P2 release | The published SBOM leaves out bundled runtime components | Confirmed by comparing publish flags and SBOM |
| P3 release | Portable ZIP omits project license and third-party notices | Confirmed in the release archive |
| P3 verification | Overview self-test accepts unavailable storage and restart results | Confirmed by tracing the test assertions |

### P1. Public release and SignPath links return 404

Authenticated GitHub API reports the repository as private. It still reports the release tag and all three uploaded assets. A fresh unauthenticated request to the repository, release, download page, ZIP, EXE and privacy policy returned HTTP 404. The authenticated Pages settings endpoint also returned 404. Old search snapshots can still show the formerly public repository.

The submitted SignPath links are therefore unavailable to anonymous reviewers. GitHub documents that a visibility change can unpublish Pages on GitHub Free, and SignPath requires an open-source release with documented functionality. The audit did not establish who changed visibility or the status of the pending application.

Decide the intended distribution and signing model before changing access. If public distribution is intended, verify the visibility, Pages deployment and full public download flow together.

Sources: https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/managing-repository-settings/setting-repository-visibility and https://signpath.org/terms

### P1. Redirected TEMP broadens default cleanup scope

See src/OSCleaner.Core/CleanupCatalog.cs:14 and src/OSCleaner.App/MainWindow.xaml.cs:527. The default user-temp target trusts an ambient temp path after a broad root filter. This filter rejects known personal paths and overly broad ancestors but does not establish that the accepted folder is dedicated to temporary files. The scheduled auto-clean path uses all default categories and selects every eligible result from that scan.

A generated test redirected TEMP and TMP only inside the fixture process. The default category accepted an ordinary project folder and previewed its generated aged notes file. The probe did not invoke cleanup. Age, exclusions, path checks and file-identity validation still apply, but none of those establish that the accepted root contains disposable files.

Use the dedicated standard user temp location for the automatic profile. Make other locations an explicitly reviewed scope and test the default profile with redirected TEMP.

### P2. Settings saves do not invalidate another open copy's cleanup policy

See src/OSCleaner.App/MainWindow.xaml.cs:449, :491, :514, and :537. The settings mutex serializes writes. Windows still keep separate in-memory preferences loaded at startup. When one window saves a new exclusion, increases file age, or disables a schedule, an already open window can retain the previous values. It can also act on a previously reviewed scan using its captured options. Browser keep rules and exclusions are similarly copied into the browser preview and clean path, so a later preservation change in another window does not revoke the earlier review.

A fixture verified that two snapshots can diverge after an atomic commit. The user-visible timer behavior was established by inspection of its use of cached preferences. No scheduled deletion or browser edit was performed for this finding.

Bind review and automatic execution to a durable settings revision. Require a fresh revision check when authorizing changes and stop safely when another instance updates the rules.

### P2. Corrupt settings remove exclusions and cannot be replaced through normal import

See src/OSCleaner.App/MainWindow.xaml.cs:449–462, src/OSCleaner.App/MainWindow.Settings.cs:68, and src/OSCleaner.Core/PortableSettingsStore.cs:40. The load-failure path creates fresh preferences with an empty exclusion list and default minimum age. It disables scheduling, but the Cleaner is still available with these defaults. An explicit settings import still calls the store's read-before-update method. Invalid JSON prevents its replacement callback from running even though import already has a validated replacement. A generated corrupt-settings fixture reproduced the failed replacement and showed that the original bytes remained intact.

Surface an explicit recovery state for unreadable settings, hold destructive cleaning while exclusion policy is unknown, and provide a reviewed method to preserve the damaged file and replace it with a verified backup or consciously reset defaults.

### P2. Directory creation precedes reparse validation in portable writers

See src/OSCleaner.App/AppPaths.cs:18–24 and src/OSCleaner.Core/ActivityHistory.cs:36–37. These paths call Directory.CreateDirectory before checking the resulting path for a reparse ancestor. With an existing linked ancestor and a missing child, a directory may already have been created by the time the guard rejects the path. This is relevant to elevated repair or driver workspaces. The ordering finding is limited to directory creation and does not establish arbitrary file writes. It was reviewed statically.

Validate the existing parent first, create one component at a time with a guarded parent, and retain the final path check. Exercise this against fixtures under both normal and elevated test contexts.

### P2. The published SBOM omits the self-contained runtime

See scripts/New-Sbom.ps1:22 and scripts/build.ps1:31–42. The generator inventories normal solution NuGet references. The published SBOM contains seven package components and omits the .NET and Windows Desktop runtime components that the Windows x64 self-contained release bundles. This limits artifact-based dependency and advisory tracking.

Generate the release inventory from the exact Windows x64 publish graph and bundle, including runtime versions. Check that the components and artifact identity agree before publishing.

### P3. The portable ZIP omits license and notice files

See scripts/package.ps1:35–37 and :71. Archive inspection found the EXE, WinGet metadata, README, hashes and unblock helper. The source repository contains LICENSE and THIRD-PARTY-NOTICES.md, but the verified ZIP does not include them. The hash list confirms the same file set.

Add project and applicable third-party notices to the release package. Review the standalone EXE distribution too, since it can be downloaded separately.

### P3. Overview smoke test accepts unavailable results

See src/OSCleaner.App/MainWindow.Overview.cs:86–95. The test rejects an initial or in-progress label but passes when storage and restart reads both report unavailable. The test therefore confirms that the page leaves its loading state. It does not independently establish successful rendering of a drive row or each restart state.

Test the present, empty, pending, unknown and error states with deterministic fixtures. Assert that a valid local-drive result reaches the displayed row. Retain the existing noninteractive startup coverage.

## Release evidence and scope

- Source and tag match the audited commit. Hosted release CI passed and locally all 11 harnesses passed. A single symbolic-link scenario was skipped for lack of creation privilege. The hosted runner skipped standard-user native pause scenarios and tested the elevated rejection path.
- The cached CI ZIP and internal manifest passed CRC and SHA-256 checks. The authenticated release asset digests match the archived ZIP, SBOM and checksum file. ZIP SHA-256 is 36547dff2e6980d0b8637ece7947cea1708e15eba8d1337e92b0cebfa0d6c94b. EXE SHA-256 is 5c35903b62257f7cd144f578749a5dfb4f201583abf0e914bf16188fca212b6d. Current public downloads cannot be rehashed because the URLs return 404.
- The release EXE ran its self-test from a fresh folder. Product identity, startup splash branding, overview startup wiring, SQLite, cleanup catalog, root checks, cookie normalization, optional restore API availability and activity history passed. The self-test did not create a Data folder beside the EXE. Authenticode reports NotSigned.
- Direct and transitive NuGet advisory query returned no flagged packages. Scope is the resolved NuGet package graph and does not include the missing runtime inventory, operating-system components or unknown issues.
- Reviewed the cleanup identity and reparse checks, browser transaction and fingerprint checks, bounded process-pause controls, Recycle Bin review, driver and WinGet policy/readiness gates, repair diagnostics, overview, and portable publishing. Recycle Bin, maintenance commands, browser edits, and driver or software installations used test fixtures or source review. No live delete, update install, system repair or policy change was performed for this audit.
- The earlier elevation concern remains relevant. The release is unsigned and native components are extracted at runtime. Existing startup hash and held-handle checks verify the running executable before relaunch. Public distribution, signing and any stronger guarantees around elevated dependency loading should be treated separately from the no-install design.

Evidence files are under artifacts/full-audit-0.12-*. The report is local. No production code, GitHub settings or release artifacts were changed.
