# Changelog

## 0.13.1

- Show a category breakdown for cleanup reminders. Fresh reviews clear the path filter, and hidden selections block deletion. Empty results allow future reminders and scheduled jobs.
- Preserve recovered settings across open windows and match equivalent IPv6 addresses in browser cookie keep lists.
- Exclude multiply linked files from eligible space. Prepare exclusion paths once per scan and reduce idle settings reads.
- Verify driver recovery exports against the original driver-store INF, avoid an extra package hash pass, and recheck cancellation and review freshness at the final native install and rollback calls.
- Require serviced runtime packs and verify the executable version, release hashes and resolved WinGet metadata before packaging. Verify a temporary ZIP before replacing a previous archive.

## 0.13.0

- Add optional in-app reminders when eligible default caches reach a selected size, with a fresh review scan and a one-hour snooze.

## 0.12.1

- Restrict default user-temp scans to the standard user Temp directory.
- Invalidate stale cleanup plans across open windows and pause cleaning when portable settings are unreadable. Reviewed recovery preserves the old file.
- Check portable directory ancestors before creating children.
- Inventory the self-contained runtime from the bundled dependency graph and publish license and notice files.
- Test storage rows and restart indicator states using deterministic overview fixtures.

## 0.12.0

- Add a read-only Maintenance Overview for the active cleanup scan, local drives, existing software and driver check results, and common Windows restart indicators.
- Show timestamps and distinguish unchecked, incomplete, unverified and expired update results. Refreshing local status reads drive and restart information.

## 0.11.1

- Show the Forge Technologies logo and actual build version at startup.
- Save imported preferences and cookie keep lists together. Confirm automatic deletion separately when importing a cleanup schedule.
- Stream cleanup reports and detailed exports, improve selection and history refresh performance, and preserve the existing cleanup checks.
- Allow repeat GitHub Pages publishing while preserving branch history and checking for concurrent changes.

## 0.11.0 — ForgeSweeper

- Rename the portable app, executable, public repository and download site to ForgeSweeper.
- Retain the Data layout, legacy driver recovery manifest and cross-version maintenance locks.
- Protect both ForgeSweeper and legacy OSCleaner process names from pausing.
- Update portable packaging, SBOM, CI and SignPath application details. Releases remain unsigned pending approval.

## 0.10.0 — 2026-11-18

Security and reliability release addressing the 0.9.0 audit.

### Security

- Verify the running executable's SHA-256 and resolved path before a UAC elevation,
  hold a deny-write/deny-delete handle across the launch, and warn before elevating
  an unsigned portable build.
- Reject cleanup roots inside Documents, Desktop, Pictures, Music, Videos, OneDrive
  and Downloads, and use the ambient `%TEMP%` only when it is a safe root.
- Reject junction/symlink redirection for every portable `Data` write in the WPF
  layer, matching the Core writers.
- Compare the offered software publisher with the installed publisher.
- Treat an SFC `Error:` line as a failed check.
- Make the process-pause lease internal and keep the required native access rights
  documented.
- Detect protected tools by image metadata as well as executable name.
- Identify launcher ancestors by PID and creation time, so PID reuse cannot target
  an unrelated process.
- Skip hard-linked cleanup files instead of reporting them as deleted.

### Reliability

- Postpone scheduled auto-clean while a reviewed plan is open.
- Key cookie keep lists by browser and profile directory name; migrate legacy keys.
- Support exact keep entries for IPv4, IPv6 and single-label hosts.
- Share a 64 MiB limit between report writing and detailed-report export.
- Keep the newest activity records regardless of directory enumeration order.
- Run driver review preparation off the UI thread; refuse an install/rollback whose
  review expired during download or export.
- Stop one vanished directory from aborting the rest of a scan.
- Require exclusion paths to exist and resolve their long form.
- Bound and validate the cookie keep-list file; name a malformed entry.
- Make the Windows maintenance preflight message operation-neutral, so a running
  `dism`/`sfc`/`pnputil` no longer refuses a software update with driver-specific
  wording.
- Close only releases process pauses when the close actually proceeds.
- Serialize report exports off the UI thread and use GUID-staged preferences writes.

### Additions

- One cross-process lease serializes cleanup deletion across portable copies.
- System Restore checkpoints are attempted before component-store/file repairs and
  driver installation or rollback; the outcome is recorded in the operation output.
- Settings export/import as a validated JSON bundle (preferences and cookie keep
  lists), with new settings-page controls.
- Repair readiness also treats CBS `SessionsPending` as a pending restart and blocks
  while TrustedInstaller/TiWorker servicing processes run.
- NuGet lock files for reproducible restore, a CycloneDX SBOM script, a GitHub
  Actions CI workflow, and an MIT `LICENSE`.
- Release signing supports a certificate thumbprint or a PFX, timestamps the
  signature, and requires a trusted chain unless explicitly overridden; a helper
  script creates a temporary self-signed development certificate.
- Elevation now validates the full Authenticode chain with `WinVerifyTrust` instead
  of only detecting a signature blob.
- Added `scripts\Unblock-Portable.ps1`, a release `README.txt`, and documentation for
  the Windows SmartScreen/Mark-of-the-Web prompt and the limits of locally installed
  certificates.
- Added `scripts\New-WebsiteRelease.ps1` and `docs\WEBSITE.md` for producing a
  ready-to-upload download page, versioned binaries, checksums, `release.json`, and
  hosting/signing guidance.
- Added `scripts\Publish-GitHubPages.ps1` to publish the generated site to a
  repository's `gh-pages` branch.

### Build, tests, docs

- Publish through a clean staging folder; copy only the executable and WinGet
  metadata; verify the metadata against the pinned package; warn when `Data` is
  present; add optional `signtool` signing and `scripts/package.ps1`.
- Remove the redundant SQLite direct reference so the bundle's pinned 3.53.4 is used.
- Derive the test harness list from `OSCleaner.slnx`; report platform skips via
  exit code 2 instead of counting them as passes.
- Update the README for keep lists, SQLite 3.53.4, publishing, and process-pause
  scope; add third-party notices.
