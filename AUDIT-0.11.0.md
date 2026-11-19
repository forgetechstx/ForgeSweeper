# ForgeSweeper 0.11.0 — follow-up audit and portable roadmap

Date: 2026-11-18. Source commit: `c727cff`.

Scope: static review of cleanup, browser privacy/keep lists, portable settings,
activity/report persistence, process monitoring/control, reviewed repair/driver/software
workflows, Recycle Bin handling and build/publishing scripts; existing harnesses and
isolated reproductions. No application feature changes or public publishing were made.

## Result

Five actionable P2 findings. No new high/critical finding was confirmed in the reviewed
paths. This is not proof that the application is free of other defects. Signing remains
pending; the previously documented portable-folder/native-extraction trust limits remain.
The existing review evidence, file identity checks, database transactions, process
protections and update-policy restrictions should remain intact during remediation.

### F-1 [P2] Settings import can enable scheduled deletion without showing it in the review

Location: `src/OSCleaner.App/MainWindow.Settings.cs:58-60,65-88`.
The import confirmation shows exclusion/keep-list counts and a generic replacement
warning. It does not display `AutoClean`, `ScheduleEnabled`, the schedule time, or a
permanent-deletion warning. Those imported flags are copied into live preferences and
`UpdateSchedule()` activates them. Normal preference saving separately warns before
newly enabling unattended deletion (`MainWindow.xaml.cs:395-399`). A user importing a
shared settings file can therefore enable daily permanent cache cleaning without the
specific consent used elsewhere in the app. The file-age and cleanup-scope checks still
apply; this finding does not claim deletion outside eligible cleanup locations.

Fix: show the imported schedule/action and relevant exclusions in the review; require an
explicit unattended-deletion opt-in, or import scheduling in a disabled state until that
opt-in. Test false-to-true transitions, declined consent and the next timer occurrence
using fake cleanup, without deleting user files.

### F-2 [P2] Import can leave disk preferences committed after reporting failure

Location: `src/OSCleaner.App/MainWindow.Settings.cs:74-76`.
`WritePreferences` commits first, followed by `CookieKeepListStore.Replace`. If the
second write fails, the catch displays an import error while the on-disk preferences
have already changed; `_preferences` and the schedule in the running instance remain
old because their update follows both writes. Restarting loads the new preferences,
including a possible scheduled-cleaning change, despite the import failure.

Evidence: an isolated fixture held the old valid keep-list file open without sharing.
The second write failed with access denied after the simulated first commit persisted
`{"ScheduleEnabled":true,"AutoClean":true}`. The production UI ordering is confirmed
by source review; no real UI settings or scheduler were exercised.

Fix: validate/stage both outputs before committing; use a recoverable composite-settings
transaction (or one versioned settings snapshot), handle interrupted commits and coordinate
portable instances. Change live state only after a successful composite commit. Fault-inject
the second write and restart/recovery path in tests.

### F-3 [P2] Keep-list writer can create a file its own loader refuses

Location: `src/OSCleaner.Core/CookieKeepListStore.cs:8,16-17,46-64`.
`Load` caps the whole file at 256 KiB, but `Replace` has no matching serialized-byte cap.
`PortableSettings.Parse` accepts a larger bundle (up to its 1 MiB input limit, 256 profiles
and 200 normalized domains per profile). Ordinary accumulated profile saves can also
cross the keep-list limit. The successful write then makes subsequent loading fail;
browser previews fail closed and further Save operations cannot load the existing file.

Reproduction: eight profiles with 200 valid domains each produced an accepted
350,005-byte portable-settings bundle and a 346,563-byte keep-list file. `Replace`
succeeded; the immediately following `Load` rejected it as exceeding 256 KiB.

Fix: one shared UTF-8 byte limit enforced before replacing a good file, a precise error,
and agreement between imports, writers and readers. Test boundary bytes, multiple profiles,
Unicode serialization, and preservation of the previous file on rejection.

### F-4 [P2] Detailed-report size mismatch remains after the prior remediation

Location: `src/OSCleaner.App/MainWindow.xaml.cs:281-288` and
`src/OSCleaner.Core/ActivityHistory.cs:15,115-118`.
The writer serializes every result without a byte bound; the history reader refuses
more than 64 MiB. Raising the previous limit did not establish a writer/reader invariant.
The 250,000-file default does not bound serialized paths/escaping/detail strings below
64 MiB. A report can be saved and linked from history yet be unavailable through
Export detailed report. Serialization also builds a large string on the UI thread.

Evidence: a counting stream serialized a synthetic supported-count CleanupResult with
250,000 ordinary-length ASCII paths (each under 260 characters), producing approximately
77,639,111 bytes versus the 67,108,864-byte reader limit. This used model fixtures, not
250,000 real files or a cleanup. The reader's length rejection is explicit in source.
This reopens the prior audit's M-4 claim that 64 MiB necessarily exceeds every report.

Fix: stream reports and implement a documented bounded/chunked format with matching
reader/export support; retain complete outcomes or explicitly mark summaries/truncation.
Do not silently discard outcomes or merely raise an unproven constant. Test the largest
supported item count, long/escaped paths, failures and end-to-end detailed export.

### F-5 [P2] Pages helper cannot update an existing publishing branch

Location: `scripts/Publish-GitHubPages.ps1:23-41`.
The helper initializes an empty repository and adds an origin but never fetches the
existing `gh-pages` ref. Its `--force-with-lease` thus expects that ref not to exist.
Subsequent publishing fails with `stale info` when the branch already exists. The live
site is unaffected; previous publication used a separate fetched checkout.

Evidence: two disposable repositories and a local bare remote reproduced the helper's
sequence. The first commit created gh-pages; the second fresh checkout's identical
push command was rejected with `HEAD -> gh-pages (stale info)`. No GitHub write occurred.

Fix: fetch/clone the current branch, preserve its history and push a normal descendant;
reject concurrent changes, or use an explicit expected-SHA lease if replacement is
intentional. Keep the protection; do not substitute unconditional force. Test initial
publish, subsequent publish and a concurrent remote change against a local bare remote.

## Safe performance opportunities

These are source-based recommendations, not measured speedup claims or applied changes.

1. Move report serialization, reads and disk writes off the dispatcher, stream output,
   and retain fresh path checks on the actual worker write boundary. Automatic cleanup
   reporting and detailed-history export currently do substantial synchronous UI work.
2. Aggregate category counts/bytes in one pass rather than allocating a filtered array
   for every category (`MainWindow.xaml.cs:115`). Maintain selected counts/bytes with
   row deltas/batching instead of rescanning all rows on every checkbox change
   (`UpdateSelection`, line 235). Still derive the destructive selection from current
   rows immediately before confirmation/execution.
3. Precompute immutable process-name membership sets once per cleanup category. The
   engine already computes merged names once but allocates a new HashSet inside
   `IsRunning` for each candidate. Preserve the fresh action-time process check and
   every file-handle/path/identity check; do not cache browser-closed authorization.
4. Coalesce duplicate history refreshes and reuse captured modification timestamps.
   `ActivityHistory.Read` scans up to 100,000 files and then reads timestamps again for
   ordering. An in-flight refresh guard/generation prevents redundant I/O and stale UI
   completions. Keep bounded scans and explicit limited/unreadable results.
5. Add opt-in local timing diagnostics for scan phases/report serialization, with no
   uploaded paths or telemetry, to choose further optimizations from measurements.

## Remaining Professional-style features worth adding

The current app already has manual process pause/resume, reviewable cleanup and browser
privacy, keep lists, app-open monitoring/scheduling, update checks, repair diagnostics,
Recycle Bin previews and portable reports. Compare against the official CCleaner feature
list without claiming equivalent coverage:
https://support.ccleaner.com/articles/en_US/Master_Article/benefits-of-ccleaner-professional

Suggested order after fixing the findings:

1. **Maintenance overview:** one read-only summary linking existing scan, restart,
   storage and update results; show freshness, incomplete checks and blocked states.
   Online checks remain explicitly requested; no health score or automatic repairs.
2. **Update deferrals:** portable ignore/snooze entries for one app/driver/version,
   visible exclusions and easy undo. Deferrals filter presentation only; action-time
   source, identity, expiry, license and restart checks remain authoritative.
3. **Report/history retention:** preview size/age/count, export first and review before
   pruning selected logs. Exclude preferences, keep lists and driver recovery material.
4. **Smarter app-open monitoring:** configurable scan intervals/size thresholds,
   snooze and a clear next-run view, initially notify-only. No service, startup entry,
   installed task or new unattended destructive default.
5. **Browser date ranges and reviewable cookie-domain discovery:** last hour/day/week,
   counts by domain without cookie values; preserve password/bookmark relationships
   and unknown-host behavior. Requires schema-specific fixtures before enabling.
6. **More vetted cache/profile adapters:** opt-in per-application allowlists with known
   cache-only locations, running-app checks, conservative schema handling and fixture
   coverage. Never recursively treat an entire application/profile directory as cache.

Defer broad process-tree pausing, registry deletion and drive wiping until their safety
boundaries and recovery/verification limits can be demonstrated. Avoid performance
promises based solely on driver age or working-set totals. All recommendations can
retain portable Data storage and require no installation of ForgeSweeper.

## Verification and limits

- All 11 existing harnesses passed. Native pause: 48 checks on owned fixture children.
  One Windows metadata symlink-creation scenario was skipped for missing privilege;
  no entire harness was skipped.
- NuGet advisory check: `dotnet list OSCleaner.slnx package --include-transitive
  --vulnerable --format json`, official nuget.org source, no vulnerable packages
  reported. This does not cover every native/OS component or unknown vulnerability.
- Website Git byte-preservation regression passed for seven text assets with
  `core.autocrlf=true`.
- Reproductions only wrote generated files under `artifacts`. The report-size probe
  used a counting stream; it did not write a giant report or clean real files.
- No real browser profile cleanup, Recycle Bin emptying, DISM/SFC run, online driver
  scan, driver change, WinGet install, credential change or public publishing occurred.
- The WPF consent finding and import sequencing were traced in source; the live UI was
  not used to import settings. No performance benchmark was run.

Local evidence: `artifacts/audit-0.11-tests.log`,
`artifacts/audit-0.11-probes.log`, `artifacts/audit-0.11-pages-probe.log`,
`artifacts/audit-0.11-dependencies.json`, and `artifacts/audit-0.11-probes/`.

## ForgeSweeper 0.11.1 follow-up

The local 0.11.1 build addresses the five findings above.

| Finding | Change and verification |
| --- | --- |
| F-1 | Import review displays the schedule and requires separate confirmation for permanent scheduled cleaning. Verified the confirmation and save ordering in source. |
| F-2 | One staged, atomic settings file stores both preferences and cookie lists. The Windows regression test held the existing snapshot open and confirmed that a failed commit preserved its bytes. |
| F-3 | The legacy writer applies the same 256 KiB limit as its reader. New settings snapshots share a 1 MiB UTF-8 limit with import and export. A multi-profile fixture confirmed overflow preserves the legacy rules. |
| F-4 | Detailed history exports copy a validated source stream into a staged destination. The regression harness opened a report above the old 64 MiB string limit for export. Cleanup reports also serialize directly to a file on a worker thread. |
| F-5 | The Pages helper fetches the previous publishing commit and uses an explicit lease. First and repeat publishes to an isolated bare repository preserved branch history and site attributes. |

The cleanup view now computes category totals in one pass and maintains selection totals
as rows change. Cleanup reuses the category's process-name lookups and continues to check
running processes immediately before deleting candidates. History refreshes coalesce
overlapping requests and reuse collected timestamps. Performance changes were verified
by code review and the existing harnesses. No timing benchmark was run.

The Windows x64 Release build completed with zero warnings. All 11 harnesses passed,
with one privilege-dependent symbolic-link scenario skipped. A copy of the EXE in a
fresh folder passed its standalone self-test, including the compiled splash logo and
version check, and opened the app window. The ZIP contents and embedded SHA-256
manifest were verified. The build is unsigned and was prepared locally. Review flows
that would change a live system were exercised through fixtures.
