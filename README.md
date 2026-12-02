# ForgeSweeper

Maintained by **Forge Technologies** on GitHub as **[forgetechstx](https://github.com/forgetechstx)**.
Repository: **[forgetechstx/ForgeSweeper](https://github.com/forgetechstx/ForgeSweeper)** (public source).

See the [code signing policy](CODE-SIGNING.md). The SignPath Foundation application was submitted. Approval and signing are pending.

A portable Windows cleaner built with C# and WPF. Version **0.13.1** adds category details to optional cleanup reminders and blocks cleanup when a path filter hides selected files. ForgeSweeper restricts default temporary-file cleaning to the standard user Temp folder and checks current portable settings before cleanup. It includes a read-only Maintenance Overview for cleanup, storage, updates, and restart status. It retains the previous security and correctness improvements: it verifies the running executable before a UAC elevation and warns on unsigned portable builds, refuses cleanup roots inside personal folders, defers scheduled cleaning while a review is open, stabilises cookie keep-list keys across profile moves, aligns report-export limits with what cleanup writes, publishes releases without the maintainer's Data folder, and moves blocking Windows Update Agent work off the UI thread. It also tightens driver/software/repair evidence, process-pause policy, activity ordering, and test/version reporting. Reviewed Recycle Bin cleaning, portable activity history and exportable activity reports, per-profile browser cookie keep lists, WinGet activation, cleanup, Windows diagnostics and repair, browser privacy cleaning, manual process pausing, monitoring, and inspection tools remain available. The product goal is a broad CCleaner Professional-style toolkit; the current release does **not** have full feature parity.

## Run without installing

The startup splash shows the Forge Technologies logo and build version. Existing portable
preferences and cookie keep lists are read from the original files until the first settings
save. Version 0.11.1 saves both together in Data/settings.json. Keep the whole Data folder
when moving the app. Older ForgeSweeper versions continue to read the original files.

### Windows SmartScreen and the "click to run" prompt

A downloaded portable build can show **"Windows protected your PC"** (SmartScreen) or an **"Open File - Security Warning"**. That decision is made by Microsoft's reputation service or by the file's Mark of the Web, not by a certificate installed in the local store. Installing a root or publisher certificate does not remove the prompt on another PC, and a self-signed signature does not satisfy SmartScreen's reputation check.

For your own copies, either right-click `ForgeSweeper.exe` → **Properties** → **Unblock**, run `Unblock-Portable.ps1` from the release archive, or copy the files to a USB drive/local folder that never received them over the internet. The SmartScreen dialog's **More info** → **Run anyway** is the per-file override.

For distribution to other people, sign the release with a **CA-issued code-signing certificate** (`OSCLEANER_SIGN_CERT_SHA1` or the PFX variables described below). EV certificates no longer bypass SmartScreen automatically; new signed builds can still need reputation, just as OV and Azure Artifact Signing builds do. SmartScreen can still warn about a newly signed, low-reputation publisher. For managed fleets, distribute through your normal application-management channel and use the organization's code-signing and SmartScreen policy rather than disabling SmartScreen.

Build the release, then copy `dist\win-x64\ForgeSweeper.exe` to a writable folder or USB drive and open it. The published Windows x64 executable includes .NET and native SQLite **3.53.4**, so the destination PC needs neither a separate .NET installation nor an installed database dependency. The source project targets .NET 10; this release is intended for current Windows x64 systems and has not been validated across every Windows version.

Keep the small `Microsoft.Management.Deployment.winmd` file beside the executable for WinGet integration. If you copy only the executable, ForgeSweeper restores this bundled metadata file locally when the Software updates page is opened. It verifies the file against its bundled copy and refuses a mismatched or linked file. This is an app-local support file, with no package registration, installer, service or system repair. Software updates still use the PC's existing WinGet provider and its existing source settings and pins.

The executable and window include the **FS** icon. Run `scripts\New-DesktopShortcut.ps1` from the source checkout to create a **ForgeSweeper** desktop shortcut targeting the portable build. The script uses your actual Windows desktop folder and preserves an unrelated existing shortcut. Moving the executable afterward requires recreating or retargeting the shortcut; no startup entry is created.

Preferences, reports, and driver recovery exports live in a `Data` folder beside the executable. Keep that folder with the executable when moving the app if you want to retain them. ForgeSweeper creates no account, service, startup registration, or telemetry. Explicit online driver checks use Windows Update's normal network and device-applicability exchange. App pausing uses the same executable and requires no installed helper. Access-denied files are skipped; running as administrator is optional for cleanup and expands the files Windows will allow it to access. Elevated target processes remain ineligible for pausing.

Windows diagnostics and repairs require administrator access. **Open administrator repair workspace** launches the same portable executable as a separate, repair-focused copy after the Windows permission prompt. That copy opens only System repair, disables its monitoring and scheduling timer, and starts no diagnostic or repair automatically. It does not install a service or add an elevated scheduled task.

Driver inventory and online update checks are available in the normal app. Installation and rollback require administrator access. The driver page's **Open administrator workspace** opens the same executable with `--driver-updates`, confined to the driver page with monitoring and schedules disabled. It starts no check, download, installation, or rollback automatically. Windows owns the driver store and update cache; driver changes are system changes even though ForgeSweeper itself needs no installer.

â€œPortableâ€ means no installer. The bundled .NET and SQLite native libraries still self-extract under the Windows temporary directory when the executable runs. This is normal [Microsoft single-file deployment behavior](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview). The cleaner excludes its own application folder and standard .NET extraction folders.

## Current features

| Area | v0.13.1 behavior | Status |
| --- | --- | --- |
| Maintenance overview | Active cleanup scan, local drive space, software and driver check summaries, and restart indicators in one read-only view | Implemented |
| Windows cleanup | Current-user temp files, Windows temp files, and DirectX shader caches | Implemented |
| Diagnostics cleanup | Optional Windows error reports and application crash dumps | Implemented |
| Browser cache | Chrome, Edge, Brave, and Firefox caches in standard profile locations; recognized running browser processes are skipped | Implemented |
| Browser privacy | Separate, opt-in cookie and history cleaning for supported Chrome, Edge, Brave, and Firefox databases; preview counts, confirmation, and transactions | Implemented; passwords, bookmarks, and downloaded files preserved |
| Recent documents | Optional Explorer recent-document shortcuts; original documents are preserved | Implemented |
| Cleanup review | Category selection, file preview and selection, exclusions, age limit, cancellation, and cleanup reports | Implemented |
| Storage explorer | Largest 200 files and SHA-256 duplicate groups in a chosen folder | Implemented, read-only |
| App monitor | Live CPU and working-set memory, refreshed every five seconds while the page is open; keeps paused processes visible | Implemented |
| Manual app pause | Pause a selected eligible process, resume it or resume all, with expiry and recovery when ForgeSweeper exits | Implemented on supported Windows 11 systems |
| Startup and apps | Run/RunOnce entries, startup folders, and installed Win32 applications; links to Windows settings and Task Manager | Implemented, inspection and Windows handoff |
| Cleanup monitoring | Optional scan every 15 minutes while ForgeSweeper is open | Implemented, scan-only |
| Portable settings | Export and import cleaning preferences and cookie keep lists | Implemented, JSON bundle |
| Daily schedule | One daily local-time scan or cleanup of default cache categories while ForgeSweeper is open | Implemented, in-app scheduling |
| Windows diagnostics and repair | Component-store checks and protected-file verification; separate confirmation for DISM or SFC repairs | Implemented with readiness checks, expiring review plans, and Windows output reports |
| Driver updates | Configured Windows Update source, explicit license review, individual peripheral update installation, and recovery exports | Implemented with conservative eligibility; broader device classes excluded |
| Driver rollback | Explicit request for Windows to restore its retained previous driver for an eligible device | Implemented as a reviewed attempt; availability is not guaranteed |
| App groups and automatic optimization | Whole application groups, process trees and automatic selection of apps to pause | Planned; current pauses are manual and apply to one selected process |
| Selective privacy cleanup | Per-profile cookie keep lists (matched hosts and subdomains preserved) | Implemented; no tracking-cookie classification or date range yet |
| Software updates | Manual checks through an existing WinGet community source; exact application and version review before a single update | Implemented with conservative identity and installer checks; requires working WinGet registration |
| Secure deletion and drive wiping | Separate, media-aware workflows with explicit scope and verifiable limits | Planned |
| Other cleanup coverage | Additional application caches, browser extensions, and broader browser/profile support; Recycle Bin cleaning is implemented | Partly implemented |
| Registry maintenance | A separate registry diagnostic or cleaning module | Planned; reviewed Windows servicing can modify protected Windows state |

CCleaner Professional includes functions such as application optimization, driver and software updating, automatic cleaning, and scheduling. Its [official feature description](https://support.ccleaner.com/articles/en_US/Master_Article/benefits-of-ccleaner-professional) informs the roadmap; those names do not imply that ForgeSweeper already implements the corresponding functionality.

## Cleaning workflow

1. Open **Cleaner** and choose categories. The default selection focuses on temp files and caches. Privacy and diagnostic categories start off.
2. Close browsers whose data you want to clean. A recognized running browser process causes its categories to be skipped during both scanning and deletion; a portable build with a renamed executable is not detected by name.
3. Select **Scan this PC**, inspect **Scan notes**, and open **Review files**. Adjust individual selections before cleaning.
4. Confirm the chosen cleanup. Files are permanently deleted through the filesystem, with results reported individually. They are not moved to the Recycle Bin and there is no undo.

The default file-age threshold is 24 hours. The effective limit is the higher of the preference and the category's minimum age. Browser categories on **Cleaner** remove cache files only; the optional Privacy category covers Explorer recent-document shortcuts. Cookies and browser history have a separate workflow on **Browser privacy**. Saved passwords and bookmarks are never cleanup targets.

Deletion is restricted to the selected catalog locations and scanned files. Scanning captures the volume identifier, 128-bit file identifier, size, creation time, and last-write time from the same file handle. Deletion verifies that identity and metadata on the held deletion handle, along with exclusions, resolved paths, reparse points, and running-browser state. A replacement with matching size and timestamps is skipped. Unreadable or unsupported file identity also prevents deletion. This is identity and metadata verification, not a content fingerprint: in-place edits that preserve all checked metadata are not guaranteed to be detected. Inaccessible or locked files are skipped and directories remain in place. File sizes are logical sizes; they are not a promise of identical increases in physical free space.

## Browser privacy workflow

1. Close the browsers you want to clean, including background processes, and open **Browser privacy**.
2. Select the profiles and enable **Cookies**, **History**, or both. Both categories start off. Discovery covers standard Chrome, Edge, Brave, and Firefox profile locations.
3. Run the preview and review the record counts and any skipped databases. Preview does not show cookie values or visited URLs.
4. Review the confirmation before cleaning. Removing cookies signs you out of websites and can reset site preferences, even though saved passwords remain available. Each profile can keep a list of site domains: matched hosts and their subdomains are preserved, unrecognized host formats are conservatively retained, and the list follows the profile because it is keyed by browser and profile directory name rather than by absolute path.

History cleaning preserves saved passwords, bookmarks, and actual downloaded files. Chromium browsers also retain their download-list records. Firefox history cleaning can remove download-list entries, while preserving bookmark records and the URLs needed by them. Firefox's [Places system](https://firefox-source-docs.mozilla.org/browser/places/index.html) stores history and bookmarks together, so ForgeSweeper edits supported history records instead of deleting `places.sqlite`. Chromium's [history database implementation](https://chromium.googlesource.com/chromium/src/+/main/components/history/core/browser/history_database.cc) similarly includes several related history and download tables.

Each database is cleaned in its own [SQLite transaction](https://www.sqlite.org/lang_transaction.html). The engine verifies the schema and preview identity, obtains a database write lock, rechecks browser state and file safety, and verifies protected data before committing. Exclusions still apply. Running browsers, changed previews, unknown schemas, damaged or locked databases, linked paths, and databases whose main file plus WAL exceed **512 MiB** are skipped. A new preview is required after data changes. SQLite handles its journal, WAL, and shared-memory files; ForgeSweeper never deletes those files independently. The [SQLite WAL documentation](https://www.sqlite.org/wal.html) explains why committed data may still be in the WAL.

Cancellation rolls back the active database transaction; databases already completed remain cleaned. There is no undo after a successful commit and no retained privacy-data backup. Reports contain counts and outcomes, not cookie contents or browsing URLs. Browser privacy cleaning is manual only and is never included in monitoring or scheduled jobs.

This cleans supported local database records. It does not delete cloud or synced copies, and a browser may restore data through synchronization. It does not promise secure erasure or immediate disk-space recovery. File guards block ordinary path replacement and reject discovered links, but the SQLite file interface does not provide complete isolation from a hostile process concurrently replacing database sidecar files. Compatibility testing currently uses generated database fixtures; it does not establish support for every released browser schema or real-world profile.

## System repair workflow

1. Open **System repair** to inspect administrator access, common pending-restart indicators, and free space on the Windows drive. Opening the page runs no DISM or SFC command.
2. If needed, select **Open administrator repair workspace** and approve the Windows permission prompt. The new copy has no automatic checks or schedules. Choose a diagnostic and select **Run diagnostics**.
3. Select each completed result to read its command, timestamps, exit code, assessment, and captured Windows output. A quick component check reads existing corruption flags; it does not establish the result of a full scan.
4. If a full diagnostic identifies issues, select **Review repairâ€¦**. Review the exact command and effects before confirming. The app can also offer manual review when a completed diagnostic has unfamiliar output; that means the output requires your interpretation, not that the app established corruption.
5. After a repair, review its output, restart Windows yourself if requested, and run fresh diagnostics. Old reports cannot authorize another repair.

The command catalog is fixed:

| Action | Windows command | Effect |
| --- | --- | --- |
| Quick component check | `dism.exe /Online /Cleanup-Image /CheckHealth /English /NoRestart` | Checks previously recorded component-store corruption flags |
| Scan Windows component store | `dism.exe /Online /Cleanup-Image /ScanHealth /English /NoRestart` | Scans for component-store corruption without performing repairs |
| Verify protected system files | `sfc.exe /verifyonly` | Verifies protected files without repairing them |
| Repair Windows component store | `dism.exe /Online /Cleanup-Image /RestoreHealth /English /NoRestart` | Scans and repairs the component store; may obtain repair files from Windows Update or configured sources |
| Repair protected system files | `sfc.exe /scannow` | Attempts to repair protected files using Windows' component store |

These operations follow Microsoft's [DISM servicing reference](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/dism-operating-system-package-servicing-command-line-options?view=windows-11) and [SFC command reference](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/sfc). Execution uses Windows' installed tools through a verified System32 path, with fixed argument lists and no command shell, custom command text, downloaded repair executable, or ADK installation. The current execution boundary requires native x64 Windows and the x64 app. Windows maintains its own servicing logs and temporary files even though ForgeSweeper needs no installation.

Diagnostics require elevation and stop if a checked restart indicator is present. Repairs additionally require a known clear restart status and at least **2 GiB** of known free space on the Windows drive. This is ForgeSweeper's conservative policy, not a statement of Microsoft's minimum or a guarantee that Windows needs no additional space. Readiness checks are repeated before execution; missing information blocks repair. Restart detection covers common registry indicators and is not a complete system-health assessment.

A repair must be paired with its full diagnostic: **Scan Windows component store** for a component-store repair, or **Verify protected system files** for a protected-file repair. The quick flag check alone cannot authorize a repair. Diagnostic evidence expires after **30 minutes**; creating a review plan does not extend it. Plans belong to the current app instance and can be used only once. A new diagnostic run supersedes old plans, and starting any repair invalidates previous evidence. Known healthy or nonrepairable results do not authorize repair. A detected component-store issue must be addressed before a protected-file repair in the same diagnostic workflow.

An exit code alone does not establish health. ForgeSweeper recognizes specific English summaries and keeps unfamiliar, localized, conflicting, missing, or truncated output marked for review. DISM's `/English` option does not translate every resource, and SFC has no equivalent documented switch. A reported restart requirement is shown separately; it is not reported as a verified healthy result. See Microsoft's [DISM output and restart options](https://learn.microsoft.com/en-us/windows-hardware/manufacture/desktop/dism-global-options-for-command-line-syntax?view=windows-11).

Only one Windows maintenance command runs through an ForgeSweeper instance at a time. The Windows host also uses a cross-instance mutex and checks for active DISM or SFC processes before launch. **Stop after current check** cancels queued checks while allowing the running Windows command to finish. Closing the app normally requests that same stop and keeps the window open until the command finishes. ForgeSweeper does not forcibly kill servicing tools, undo completed repairs, create a restore point automatically, or restart Windows. If ForgeSweeper is externally terminated, a Windows child may continue running; a later launch checks for active servicing tools before starting another command.

Results and captured output are saved under `Data\Reports` and can be exported with **Export results**. The portable report directory must be writable before a command starts. These reports can contain local paths and Windows diagnostic details. Capture retains up to **4 MiB per output stream** while continuing to drain longer output; truncation is reported and prevents a healthy interpretation. Diagnostic operations do not request repair, but Windows can write logs and corruption-status information. Repair operations can replace protected files or component-store state and have no app-level rollback.

System repair is manual only and never part of monitoring or daily cleanup. The release's automated validation uses an injected fake host and output fixtures: **no real DISM or SFC command is executed by those tests**. Real Windows servicing has not been exercised as part of this release's validation, so the tests establish workflow and interpretation behavior rather than successful repair of a damaged Windows installation.

## Driver update and rollback workflow

1. Open **Driver updates**. **Refresh installed devices** reads local device and installed-driver metadata. **Check for updates** explicitly contacts the configured Windows Update source and exchanges normal device-applicability metadata. A check does not accept license terms, download driver packages, or install drivers.
2. Select an offer to inspect its update identity, provider, offered date, current device, eligibility, and license terms. An available offer is not evidence that the current driver is faulty or that a later date will improve performance. Unknown, partial, ambiguous, and excluded offers remain blocked for app installation.
3. Open the administrator driver workspace if needed and check again there. Explicitly accept any unaccepted terms, then select **Review installationâ€¦**. The confirmation covers one reviewed package and its device match. Windows downloads that package, and ForgeSweeper exports and verifies the current OEM package before requesting installation.
4. Keep the app open while Windows finishes. Inspect the reported result and observed device state. Restart Windows yourself if required, then refresh devices or run a new check before another change.
5. For rollback, select a device under **Installed drivers & rollback**, then **Review rollbackâ€¦**. The app exports the current package and invokes Windows' rollback confirmation. Windows chooses its retained previous driver; its version and availability cannot be established by this review in advance.

The update client uses the built-in [Windows Update Agent API](https://learn.microsoft.com/en-us/windows/win32/wua_sdk/portal-client) with `ssDefault`, preserving Windows' configured routing. It does not register another service, bypass organizational policy, change update settings, disable Windows Update, or download drivers from third-party catalogs. Searches explicitly request available driver installations and exclude hidden updates. A changed or unreadable source, incomplete search, or missing metadata blocks installation.

Source verification checks policy as well as the registered default service. The AU default alone does not establish the effective driver source under [per-category Windows Update policies](https://learn.microsoft.com/en-us/intune/configmgr/sum/deploy-use/integrate-windows-update-client-policies#troubleshoot). Installation is currently limited to unmanaged defaults with no authored update policy and recognized clear routing metadata. Managed services, Group Policy/MDM update configurations, category routing, active deferral or dual-scan state, and unreadable or unfamiliar routing remain blocked for installation. Version 0.6.3 still performs a read-only `ssDefault` search when initial source verification fails: Windows chooses its configured routing, while all returned offers remain informational and cannot create an installation plan. Search completeness is separate from positive source verification. Only matching verified source fingerprints before and after the search can authorize a later individual review; a source change or loss clears every offer's source evidence. **Open Windows Update** provides an explicit handoff to Windows settings. Accepted source-policy evidence is part of the review fingerprint and is re-read at the existing preparation, download, and installation boundaries. No registry values are written, no update service is registered, and automatic update-agent upgrade is disabled on the searcher.

This conservative coverage limit can apply on an apparently unmanaged PC. For example, the development PC currently reports `IsDeferralIsActive` as `REG_DWORD 1` and resolved category values as `0xFFFFFFFF`. ForgeSweeper displays these exact values and their registry location; it does not infer that `0xFFFFFFFF` is a supported default or claim that Windows is damaged. Microsoft's [driver scan-source policy](https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-update#setpolicydrivenupdatesourcefordriverupdates) documents values `0` and `1`. Use Windows Update's optional driver updates or the device manufacturer's workflow when ForgeSweeper cannot establish the effective source; repeated scans do not resolve unchanged policy evidence.

Some system devices legitimately have no associated driver service. [SetupAPI](https://learn.microsoft.com/en-us/windows/win32/api/setupapi/nf-setupapi-setupdigetdeviceregistrypropertyw) uses `ERROR_INVALID_DATA` for either an absent or invalid property, so that result alone is not a diagnosis of corruption. ForgeSweeper emits one neutral notice when the service name is unavailable, skips the dependent startup lookup, and groups identical device notices with a count. Every device remains in the inventory. Unknown service/startup metadata still prevents installation and rollback through ForgeSweeper.

Installation currently requires exactly one complete WUA applicability entry matching exactly one present device's hardware or compatible IDs, a supported peripheral class, a started device, a recoverable `oem*.inf` package, and known non-boot, demand-start, unfiltered driver-service metadata. Supported classes are Printer, Image, Media, Bluetooth, Ports, and USBDevice; these conditions can exclude many devices even within those classes. Network, display, storage, input, firmware, security, system, extension, software-component, boot-critical, bundled, interactive, and uncertain cases require Windows or manufacturer-managed installation. The offered date and localized title are not treated as a verified driver version. WUA's [full applicability entries](https://learn.microsoft.com/en-us/windows/win32/api/wuapi/nf-wuapi-iwindowsdriverupdate4-get_windowsdriverupdateentries) are used instead of its single default match.

Device identity and eligibility are rechecked before installation, but these are snapshots. WUA installs an update package and offers no device-instance lock that atomically confines installation to the selected row. Avoid connecting or disconnecting devices during preparation and installation. Windows or other installers can change device state independently. The app's maintenance mutex coordinates ForgeSweeper instances, not all Windows activity. Devices and dependent applications may be interrupted.

Driver changes require native x64 Windows, elevation, a known clear pending-restart state, and at least **2 GiB** of known Windows-drive free space under ForgeSweeper's policy. Evidence expires after **15 minutes**, plans are single-use, and refreshed evidence or a started change invalidates older plans. Exact update GUID, revision, terms, source, applicability, and installed-device identity are checked again. Both the operation result and the package result must report success with non-failing HRESULTs. An unreadable or unchanged final driver binding requires review; a successful API result does not prove that every device function works.

Recovery exports are stored in `Data\DriverBackups` before either installation or rollback. Windows' built-in [PnPUtil export command](https://learn.microsoft.com/en-us/windows-hardware/drivers/devtest/pnputil-command-syntax) supplies the current OEM package; ForgeSweeper verifies the resulting file set and SHA-256 hashes before proceeding. These files are recovery material, not a complete system backup or a guaranteed automatic restore. The app does not automatically install an exported INF, force a lower-ranked package, remove a driver package, or create a restore point.

Rollback uses [DiRollbackDriver](https://learn.microsoft.com/en-us/windows/win32/api/newdev/nf-newdev-dirollbackdriver), which selects Windows' one retained previous driver for that device. It does not select the portable export and can report that no previous driver is available. A known stopped or problem device can be reviewed for rollback when its identity, peripheral class, OEM package, service, and filter checks still pass. A successful rollback assessment requires a changed driver binding on the same device and class, with complete metadata and a started state afterward. Windows may remove the replaced unused package during rollback. Update uninstallability metadata is not treated as proof that this device rollback is available. Each rollback requires separate app review and Windows' own confirmation.

**Stop when safe** stops preparation at the next boundary. An active synchronous Windows search, download, export, installation, or rollback is allowed to finish; completed changes and license acceptance are not undone. Closing the window normally waits for the active operation. ForgeSweeper never force-kills Windows Update or requests an automatic restart. Windows' independent update orchestrator and restart policy remain active. Microsoft's [WUA overview](https://learn.microsoft.com/en-us/windows/win32/wua_sdk/portal-client) documents that API operations may not appear in Settings' update progress or history and can overlap with the orchestrator; consult ForgeSweeper's `Data\Reports` results and Windows' update events when investigating. Driver changes are manual only and never scheduled.

Validation uses generated fixtures, a fake update backend, and numeric WUA-result cases. A native read-only check on the development PC completed in 12.4 seconds: 165 devices inventoried, a complete Windows-configured source search, and zero driver offers returned. The PC's installation source remained unverified, with zero eligible updates. Before/after snapshots of the inspected Windows Update policy keys matched. **No real driver-package download, installation, export, or rollback was requested.** A WUA search can update Windows' own metadata caches; this does not establish successful installation or recovery on real hardware. Broader installation validation belongs in disposable Windows environments with recoverable test devices.

## Software update workflow

1. Open **Software updates** in the normal, non-elevated app. Opening the page checks local readiness only. ForgeSweeper uses the already installed and registered Windows Package Manager **1.29 or later** interface; unavailable or incompatible interfaces disable the feature with an explanation. It does not install, repair or register WinGet, add sources, or install a PowerShell module.
2. Select **Check for updates**. This contacts the existing default `winget` community source and can refresh WinGet's own catalog cache, logs and telemetry. It does not download application installers, accept source or package agreements, or update applications. Store, private, managed and changed sources are excluded.
3. Select one eligible app and review its installed and offered version, publisher, source, scope, installer details and agreement text. Save work and close the application. Accept any displayed package agreements explicitly, then review the final confirmation. There is no bulk update or scheduled software installation.
4. Allow the selected vendor installer to finish, including any Windows permission prompt. Review the result and restart yourself if requested. Results are saved beside ForgeSweeper in `Data\Reports` and can be exported.

Eligibility requires a complete check, a unique exact product-code or package-family match against the validated source, known versions, a newer pin-aware applicable update, and a known unchanged user/system scope. Name/publisher guesses, unknown versions, ambiguous identities, archived/portable/Store/font installers and authentication requirements are excluded. Direct MSI, WiX, EXE, Inno, Nullsoft, Burn and MSIX installers are supported when the other checks pass. Conservative product matching excludes some legitimate upgrades, particularly those changing product codes.

Reviews expire after **15 minutes** and are single-use. Before installation, ForgeSweeper re-resolves the current installed identity, source, offered version, pin-aware applicability, selected installer metadata and displayed agreements. It specifies the exact reviewed version, scope, architecture and installer type; preserves WinGet's hash and policy checks; and skips separate dependency packages. Dependencies must already be satisfied or the update can fail. A known clear restart state and at least **2 GiB** of free Windows-drive space are required by ForgeSweeper's policy. The shared maintenance mutex coordinates software, driver and repair operations across ForgeSweeper copies.

WinGet's stable structured API does not expose the actual installer URL/hash or every vendor switch for review. ForgeSweeper relies on WinGet's manifest/hash verification and does not claim that its review binds the downloaded installer bytes. Vendor installers may close applications, uninstall a previous version, change settings or request a restart. There is no guaranteed rollback or application-data backup in this workflow. ForgeSweeper does not request an automatic restart, but cannot promise that every vendor installer will avoid one. See Microsoft's [WinGet API contract](https://github.com/microsoft/winget-cli/blob/master/src/Microsoft.Management.Deployment/PackageManager.idl) and [installer workflow](https://github.com/microsoft/winget-cli/blob/master/src/AppInstallerCLICore/Workflows/InstallFlow.cpp).

**Stop when safe** prevents installation at the next preparation boundary. Once the update API has been invoked, ForgeSweeper waits for it to finish and never kills an active installer; closing the window normally also waits. A nominal API success is only reported as verified success after the exact installed version and product identity can be read back. Uncertain final state requires review. WinGet's caches, logs, installer files and installed application changes remain outside the portable folder under their normal Windows locations. ForgeSweeper itself still needs no installation or background service. `--software-updates` opens a focused copy with its monitoring and scheduling timer disabled.

Validation uses a fake software backend, generated metadata fixtures, and an authorized native update check on this PC. Version 0.6.0 omitted the deployment WinMD required by Windows' unpackaged COM marshaler, causing **0x80073D54** despite working installed WinGet. Restoring the matching app-local metadata fixes activation without modifying Windows or reinstalling WinGet. Version 0.6.1 also reads native collection views by index because their additional iterator interface was unavailable in this unpackaged process. A real check completed successfully and found an eligible offer; unsupported type/scope matches remained excluded. **No application installer download, installation, source-agreement acceptance or system registration change was performed.** Successful native installations and vendor-specific behavior still need disposable Windows testing.

## Monitoring and schedules

In **Preferences**, choose a cache review threshold of **256 MiB**, **1 GiB**, or **5 GiB** and save. The threshold defaults to **Off**. Enabling it uses the 15-minute scan while the app is open. One in-app reminder offers **Review files** for a fresh scan of default caches using current exclusions and age limits, or **Snooze 1 hour** for this session. The prompt itself never authorizes cleanup.

Monitoring and daily scheduling are off by default and can be enabled in **Preferences**. Monitoring runs a scan every 15 minutes. Daily jobs use the configured local time and either show a scan summary or clean default cache categories. Scheduled cleanup respects exclusions and the age limit and always excludes privacy categories. Scheduled scans and monitoring show a size summary; run a manual scan in Cleaner to review individual files.

The app must remain open. Closing ForgeSweeper stops these jobs; this release does not install a Windows task or service. Jobs run when the app is available and a busy operation can delay them. Reopening the app schedules the next future daily run; it does not replay jobs missed while closed. In-app monitoring is not browser-close detection or a system-wide background optimizer. The focused repair, driver and software workspaces never start this timer or schedule maintenance; an already-open normal copy retains its own preferences and schedule.

## Pause and resume apps

Open **App monitor** and wait for the second sample to see CPU usage. Select an eligible process, choose **5, 15 or 30 minutes**, then select **Pause selected** and review the confirmation. **Resume selected** releases that process; **Resume all** releases every pause owned by this ForgeSweeper instance. A repeated pause request does not stack another suspension or extend its original deadline.

Pausing stops the selected process from executing. It does not terminate the process, save its work, guarantee that RAM is freed, or pause its child processes. Its windows may become unresponsive, and network connections or operations involving other apps may time out. Choose apps that can tolerate an interruption. App groups and automatic decisions about what to freeze are not included.

Every pause has a time limit. A dedicated recovery thread checks expiry independently of the desktop interface; the core API permits at most one hour. Closing ForgeSweeper releases its pauses, as do session-lock, session-disconnect, logoff and system-sleep notifications. The pause state is owned by a Windows kernel object: Windows releases ForgeSweeper's suspension if ForgeSweeper crashes or is forcibly terminated. A separate pause held by another program remains that program's responsibility. No recovery service or helper process is installed or launched.

Process eligibility is checked when listing apps and again before pausing. The selected process's creation time and executable path are verified against the same held native process handle used for the operation, so a reused PID cannot redirect a pause. The policy requires the current user's interactive desktop session and blocks elevated, protected, critical, service, batch-logon (including many scheduled-task), UI-access and AppContainer processes. It also blocks Windows paths, ForgeSweeper and its ancestors, and known security and remote-access names or paths. Missing safety metadata blocks pausing. These conservative checks can exclude ordinary applications; the known-name/path rules are not a complete identification system for every security product or application dependency.

Recoverable pausing requires Windows 11 or newer and uses the native `NtCreateProcessStateChange` and `NtChangeProcessState` interfaces, rather than a public Win32 pause contract. ForgeSweeper checks the OS version and exported API availability and disables pausing when the capability is absent; it does not fall back to an untracked suspension method. The declarations come from the [System Informer phnt headers](https://github.com/winsiderss/phnt/blob/master/ntpsapi.h), and object-lifetime behavior is explained in the original [Thread and Process State Change research](https://windows-internals.com/thread-and-process-state-change/). Native pause/resume and forced-termination recovery have been tested on Windows build **26300**. This does not establish compatibility with every Windows 11 build or every third-party app.

CPU percentage is normalized across all logical processors: one fully busy processor on a four-processor system contributes about 25%. A process's first sample has no estimate. Each sample selects the top 50 readable processes by CPU and then memory, plus the selected process and processes currently paused by ForgeSweeper. Existing rows keep their position while readings update; use column headings to sort. Paused processes stay in the list. Memory values are working sets and do not promise an amount of reclaimable RAM.

## Inspection limits

- The storage explorer is read-only. It never removes large files or duplicates.
- Folder traversal stops after 250,000 directory entries, reporting partial results. Duplicate discovery considers at most 100,000 nonempty files and hashes at most 20 GiB per run. Junctions and symbolic links are skipped, including linked ancestors.
- Duplicate detection compares SHA-256 hashes only among files with matching lengths. Hard links may appear as duplicates even though they share disk storage. Results are a point-in-time inspection, not a deletion recommendation.
- Installed applications come from Win32 uninstall registry entries; Store apps are not comprehensively inventoried. Startup inspection covers Run/RunOnce registry keys and startup folders, not every scheduled task or service.
- Process memory is working-set memory. Shared pages can occur in more than one process; summed values are not the PC's total physical-memory consumption. Monitoring does not change process state; pausing requires an explicit selection and confirmation. ForgeSweeper does not terminate apps.
- Browser support covers standard Chrome/Edge/Brave and Firefox profile locations. Custom profile paths and other browsers need future catalog coverage.

## Roadmap and boundaries

Next work should expand the toolkit with independently testable modules: whole-application grouping and automatic optimization, tracking-cookie classification and date ranges, broader browser-schema and profile compatibility, disposable-VM validation of Windows diagnostics and repairs, broader driver coverage validated on recoverable test hardware, and broader software installer coverage. Browser privacy cleaning now uses transactions and preservation checks; broader validation against disposable profiles created by released browser versions is still needed.

Ordinary deletion is not secure erasure. A future erasure module must distinguish files, free space, and whole devices, and account for SSD wear leveling, snapshots, backups, and storage-controller behavior. It must not promise unrecoverability from simple file overwrites. Microsoft's [SDelete documentation](https://learn.microsoft.com/en-us/sysinternals/downloads/sdelete) describes how ordinary deletion and overwriting differ; CCleaner's own [SSD guidance](https://www.ccleaner.com/knowledge/answered-31-popular-online-questions-about-ccleaner) advises against its secure-overwrite tools on SSDs. ForgeSweeper currently provides neither secure erasure nor drive wiping.

## Build and test

Use Windows and a serviced [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) to develop or build. Portable release builds require .NET and Windows Desktop runtime packs 10.0.15 or later in the 10.0 series. From the repository root in PowerShell:

```powershell
.\scripts\test.ps1
.\scripts\build.ps1
```

### Publishing downloads on a website

`scripts\New-WebsiteRelease.ps1` creates a ready-to-upload `dist\site\` folder with a self-contained download page, the versioned ZIP and single executable, checksums, an unblock helper and `release.json`. `scripts\Publish-GitHubPages.ps1` publishes that folder to a repository's `gh-pages` branch. See [docs/WEBSITE.md](docs/WEBSITE.md) for hosting, signing and SmartScreen guidance. A website download always carries the Mark of the Web; signing and publisher reputation reduce warnings, and a Microsoft Store MSIX package is the only guaranteed zero-warning public path.

The build script publishes into a clean staging folder and copies only `ForgeSweeper.exe` and the small WinGet metadata file into `dist\win-x64`; it never copies the portable `Data` folder. The executable embeds that metadata so it can restore a missing copy beside itself. The script verifies the published metadata against the pinned NuGet package, prints the executable's SHA-256 hash, and warns if the release folder still contains a live `Data` folder. Use `scripts\package.ps1` to create `dist\ForgeSweeper-<version>-win-x64.zip` containing the portable files, a short `README.txt`, `Unblock-Portable.ps1`, and `SHA256SUMS.txt`, and `scripts\New-Sbom.ps1` to write a CycloneDX SBOM. Close a running copy before rebuilding it.

Signing is optional but recommended for distribution. Set `OSCLEANER_SIGN_CERT_SHA1` to a code-signing certificate thumbprint in the current-user or local-machine store, or set `OSCLEANER_SIGN_PFX_PATH`/`OSCLEANER_SIGN_PFX_PASSWORD`. `build.ps1` signs with `Set-AuthenticodeSignature`, timestamps the signature, and requires a trusted chain unless `-AllowUntrustedSignature` is passed for local testing. `scripts\New-DevSigningCertificate.ps1` creates a temporary self-signed certificate; it is not trusted by other machines. The app verifies the running executable's hash and its Authenticode chain before a UAC elevation and warns whenever the trust result is not valid.

Restore points are attempted before Windows component-store/file repairs and before driver installation or rollback. They depend on administrator access and System Restore being enabled; a failure is recorded in the operation output rather than silently ignored. Cleanup deletion uses one session-wide cross-process lease, so a second portable copy reports every selected file as skipped instead of racing the first.

For development:

```powershell
dotnet run --project .\src\OSCleaner.App\OSCleaner.App.csproj
```

Tests are executable harnesses with no third-party test packages. Their filesystem mutations are confined to generated fixtures. Coverage includes exclusions, path containment, junction handling, age and metadata checks, file replacement with copied timestamps, missing or forged file identity, hard links, personal-folder root rejection, cancellation, locked files, duplicate detection, largest-file ordering, and daily schedule boundaries. They do not clean the user's temp files or browser profiles. The runner derives its harness list from `OSCleaner.slnx` and treats a harness exit code of 2 as a platform skip instead of counting it as a pass.

The browser-path harness checks fixed database targets, exclusions, link rejection, held-file and directory protection, running-browser rejection, and SQLite rollback-journal and WAL compatibility. The browser-privacy harness exercises generated Chromium and Firefox databases, including preview validation, history and cookie removal, preservation of protected data, and rejection of unsupported schemas. These are fixture tests, not end-to-end tests against personal browser profiles. SQLite dependencies are pinned in `OSCleaner.Core.csproj` and bundled into the portable executable.

The system-repair harness uses a fake Windows host. It checks the fixed command catalog, diagnostic/repair pairing, explicit plan creation, readiness and expiry rules, forged and mutated evidence, single-use and concurrent plans, and stopping between commands without abandoning an active command. Output interpretation and decoding are tested with synthetic English, localized, conflicting, failed, incomplete, and encoded results. These tests do not launch servicing executables, change Windows, or establish repair success on a live machine.

The driver-update harness uses fake device inventories and a fake update backend to exercise eligibility, reviewed identity and source changes, explicit license acceptance, readiness, plan expiry, tampered and reused plans, verified-export prerequisites, cancellation boundaries, and post-operation verification. Source-policy fixtures cover driver routing changes while the default service stays the same, unknown or unreadable policy, managed configurations, and supported unmanaged defaults. Numeric cases exercise the production WUA result interpreter without activating COM update operations. Backup checks use generated files. These tests never request real driver downloads, installations, or rollback.

The v0.2 process-pause harness contains **42 checks**, including identity rejection, duplicate pause requests, explicit resume, expiry without UI polling, resume-all, target exit, independent pause ownership and forced owner termination. It starts dedicated `PauseTestWorker` children; all suspension and termination in these tests are confined to those owned fixtures. The resource-monitor harness has **13 checks** covering normalized CPU samples, missing/reset sample data, pinned rows, identity and blocked self-control. Native pause tests report a platform skip (runner exit code 2) on unsupported systems instead of attempting a weaker fallback.

## Source layout

```text
src/OSCleaner.App/                     WPF interface and portable preferences
src/OSCleaner.Core/                    Cleanup, privacy, repair, driver updates, inspection, and process control
src/OSCleaner.Windows/                 Existing WinGet COM adapter; no provider bootstrap
tests/OSCleaner.Core.Tests/            Cleanup safety harness
tests/OSCleaner.BrowserPaths.Tests/    Browser path and SQLite file-guard harness
tests/OSCleaner.BrowserPrivacy.Tests/  Browser database cleaning and preservation harness
tests/OSCleaner.SystemTools.Tests/     Read-only tool harness
tests/OSCleaner.SystemRepair.Tests/    Repair workflow and output fixtures; no Windows commands
tests/OSCleaner.DriverUpdates.Tests/   Driver workflow, policy, backup, and WUA-result fixtures
tests/OSCleaner.SoftwareUpdates.Tests/ Software review, identity, cancellation and result fixtures; no real installers
tests/OSCleaner.Windows.Tests/        Portable WinGet metadata preparation and indexed native-view fixtures
tests/OSCleaner.Scheduling.Tests/      Daily schedule calculation harness
tests/OSCleaner.ProcessPause.Tests/    Native pause, controller and recovery harness
tests/OSCleaner.ProcessFixture/        Disposable PauseTestWorker child executable
tests/OSCleaner.ResourceMonitor.Tests/ CPU and process-monitor harness
scripts/build.ps1                     Staged portable win-x64 publishing and optional signing
scripts/Unblock-Portable.ps1        Removes Mark-of-the-Web from an extracted release
scripts/package.ps1                   Clean release archive with SHA-256 manifest
scripts/New-Sbom.ps1                  CycloneDX SBOM from the resolved package graph
scripts/New-WebsiteRelease.ps1        Download page and upload bundle generator
scripts/Publish-GitHubPages.ps1       Publish dist\site to a gh-pages branch
scripts/New-DevSigningCertificate.ps1 Local self-signed certificate for signing tests
scripts/Test-InWindowsSandbox.ps1     Non-interactive `--self-test` inside Windows Sandbox
tests/INTEGRATION.md                  Disposable-VM/hardware test matrix
docs/WEBSITE.md                       Website distribution, signing and hosting guide
PRIVACY.md                            Privacy policy for the app and download page
.github/workflows/ci.yml              Locked restore, tests, publish, package, SBOM
scripts/test.ps1                      Run available harnesses
scripts/New-AppIcon.ps1               Regenerate the FS multi-resolution icon
scripts/New-DesktopShortcut.ps1       Create a ForgeSweeper desktop shortcut to the portable executable
```

ForgeSweeper is an independent project and is not affiliated with CCleaner. It is released under the MIT License; see `LICENSE`.

### Cookie keep lists (v0.7.0)

In Browser privacy, enter one site domain per line under each profile, then select
**Save keep list** to persist it in `Data/cookie-keep-lists.json` beside ForgeSweeper.
Enter domains such as `example.com`, without URLs, paths, ports, or wildcards.
A domain includes its subdomains: `login.example.com` is kept, while
`notexample.com` and `example.com.evil.invalid` are not. Internationalized names
are normalized. Empty lists preserve the existing clear-all-cookies behavior.

Preview uses the current list and displays separate remove/keep counts. Editing
any list invalidates the preview. A cleanup uses the privately frozen list from
that preview. All cookie rows for matched hosts are preserved, including
container and partition variants; kept rows are verified unchanged in the same
transaction. Unrecognized host formats are conservatively kept when filtering.
Lists apply to cookies only: selected history is still cleared. Password stores
remain unopened, and bookmark/download preservation checks remain active.

Sign-ins can depend on several domains (including an identity provider), session
expiry, server state, or browser storage beyond cookies. Add each needed domain;
a keep list cannot guarantee that a site will remain signed in. Broad domains
also keep their subdomain cookies. Settings contain the domains you entered;
cleanup reports contain counts and outcomes, never cookie values or site lists.
Unreadable keep settings block profile loading rather than reverting to clearing
all cookies. This feature is manual only and requires closed browsers and review.

### Portable activity history (v0.8.0)

Open **Activity history** for manual scans, scheduled scans/cleanups, browser
previews/cleanups, inventories, diagnostics, and reviewed driver/software changes.
Each operation writes a started record and then its final outcome in
`Data/Activity` beside the app. Scheduled jobs still run only while ForgeSweeper is
open. No service or Windows scheduled task is installed.

Results distinguish completion, skipped items, cancellation/partial work,
incomplete checks, blocked installation, failure, and review-required outcomes.
A started entry without a final timestamp means its outcome was not recorded;
it may still be running or have been interrupted. It is never inferred successful
on restart. History records summaries/counts, not cookie values, kept-domain lists,
or browsing URLs. Logging failure is shown on the operation page and never changes
installation authorization, forces a retry, or claims a completed action was undone.

**Export displayed history** and **Export selected activity** create JSON summary
reports. **Export detailed report** exports the associated existing operation
report when one was saved. Detailed reports can contain local paths, Windows
output, device details, and package information. Missing/deleted reports are
reported as unavailable; history entries remain readable. Previews/scans without
a separate detailed report can still be exported as activity summaries.

The default view shows up to 1,000 entries, scanning up to 100,000 files and keeping
the newest entries regardless of directory order. A limited snapshot or unreadable
records are explicitly reported, and exports carry these flags. Very large folders
can therefore show a bounded subset rather than every recent entry. Records are not
automatically deleted. Refresh to include work from another portable instance.
History begins with v0.8.0; older reports are not silently imported as newly
performed operations. Existing Data and Reports remain.

### Recycle Bin cleaning (v0.9.0)

Open **Recycle Bin** and select **Preview Recycle Bin**. Windows reports the current
user's item count and logical size for each supported ready local fixed/removable
drive. Unavailable bins stay blocked. Run normally rather than elevated; this
feature never requests administrator access. No deleted filenames or original
paths are enumerated or recorded. **Inspect in Windows** opens the Recycle Bin so
you can restore anything you need before deletion.

Select exactly one drive, acknowledge permanent whole-bin deletion, and select
**Review permanent deletionâ€¦**. The app's final confirmation names that drive,
count and size. Private preview evidence expires after five minutes, is single-use,
and is revoked by another preview (including a failed refresh). Volume GUID,
current-user SID, count and size are rechecked at preparation and immediately
before Windows entry. Cancellation/expiry before entry blocks the request. Once
Windows begins, it is allowed to finish; closing ForgeSweeper waits for it.

Windows' [SHEmptyRecycleBinW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shemptyrecyclebinw)
operation empties the **entire selected drive's bin**, not an exact snapshot of
individual items. Requests always specify that drive; all-drive/null requests are
forbidden. Confirmation/progress flags remain enabled. Other apps can recycle or
restore items concurrently, and unchanged counts/sizes do not prove unchanged
contents. These are snapshot checks, not atomic locks on drive routing or contents; avoid connecting or disconnecting drives during review and deletion. The confirmation explicitly authorizes whole-bin scope. Cleaner age
limits and exclusions do not apply; use Windows to restore or manage individual
items first. Deletion has no undo and is not secure erasure. Sizes do not guarantee
recovered space. The app never deletes `$Recycle.Bin` contents directly or changes
Recycle Bin settings.

After Windows returns, the selected volume and bin are queried again. Only native
success plus a verified empty bin is labeled **Confirmed empty**. Other outcomes
remain cancelled/review-required as appropriate; completed deletions are never
claimed rolled back. Result reports are saved beside the app in `Data/Reports`,
can be exported, and are linked from Activity history. Reports contain aggregate
counts, HRESULT, volume/user scope identifiers and outcomes. This is a manual-only
feature and is never included in scheduled cleanup.

### Security and reliability fixes (v0.10.0)

- Elevation verifies the running executable's SHA-256 and resolved path, holds a
  deny-write/deny-delete handle across the UAC launch, and warns before elevating an
  unsigned portable copy. Sign releases with `OSCLEANER_SIGN_CERT_SHA1` when a
  code-signing certificate is available.
- The ambient `%TEMP%` directory is used only when it is a safe cleanup root; roots
  inside Documents, Desktop, Pictures, Music, Videos, OneDrive and Downloads are
  rejected, and `IsValidCleanupRoot` refuses them at scan and at delete time.
- A scheduled cleanup is postponed while a reviewed plan is open instead of deleting
  files the user has not approved and discarding the review.
- Cookie keep lists are keyed by browser and profile directory name, with automatic
  migration from the old path-derived key. IPv4, IPv6 and single-label hosts can be
  kept exactly; a malformed entry names the offending profile.
- Cleanup reports and the detailed-report reader share a 64 MiB limit. Activity
  history keeps the newest records regardless of directory order and tolerates a
  concurrent final write.
- The publisher offered by the software catalog is compared with the installed
  publisher (ignoring punctuation and legal suffixes) before an update is eligible.
- Driver review preparation runs off the UI thread, and a review that expires during
  a slow download or export can no longer start an installation or rollback.
- Repair evidence treats an SFC `Error:` line as a failed check, not as repairable
  evidence, and the maintenance preflight names the competing Windows tool.
- Hard-linked cleanup files are skipped instead of being reported as deleted; a
  vanished directory no longer abandons the rest of a scan; exclusion paths must
  exist and are resolved to their long form before they are saved.
- Data-folder writes in the WPF layer reject junction/symlink redirection, matching
  the Core writers. The test runner derives its harness list from the solution and
  reports platform skips separately.
- One cross-process lease serializes cleanup deletion across portable copies.
- Windows component-store and driver changes attempt a System Restore checkpoint;
  the result is recorded in the operation output.
- Settings can be exported and imported as a validated JSON bundle (preferences and
  cookie keep lists). The settings page shows the new controls.
- Repair readiness also checks the CBS `SessionsPending` state and running
  TrustedInstaller/TiWorker servicing processes.
- Added NuGet lock files, a CycloneDX SBOM script, a GitHub Actions CI workflow, and
  an MIT `LICENSE`; the release build supports thumbprint/PFX signing and verifies
  the Authenticode chain before elevation.
- Added a non-interactive `--self-test <report.json>` mode and a Windows Sandbox
  harness, plus a disposable-VM matrix (`tests/INTEGRATION.md`) for real servicing,
  driver, WinGet, and browser-profile validation.

## Rename compatibility

ForgeSweeper 0.11.0 was formerly OSCleaner. Keep the existing `Data` folder beside `ForgeSweeper.exe` to retain settings, cookie keep lists, history and driver recovery exports. Internal `OSCleaner.*` project/namespace names, maintenance mutexes and the legacy driver backup manifest name are intentionally retained for compatibility and coordination with older copies. Both product names remain protected from process pausing. Historical audit documents describe the version they audited. The optional signing environment variables retain their `OSCLEANER_SIGN_*` names for existing build setups.
