# Integration test matrix

The automated harnesses deliberately never run DISM/SFC, install drivers, invoke a
real WinGet installer, or open a personal browser profile. This matrix covers those
paths on disposable Windows environments. Do not run it on a daily-driver PC.

## Environments

- Windows 11 x64, current build, snapshot/VM you can discard.
- Windows Sandbox for the non-destructive smoke test (`scripts\Test-InWindowsSandbox.ps1`).
- A VM with a recoverable test device (USB or virtual) for the driver cases.
- A second VM with an older Windows build for compatibility/negative cases.

## Cases

| # | Area | Procedure | Pass criteria |
| --- | --- | --- | --- |
| 1 | Startup | Run `ForgeSweeper.exe --self-test report.json` in Windows Sandbox. | Exit code 0; report `ok: true`; no window. |
| 2 | Cleanup safety | Create old personal files in a disposable `Documents` subfolder; point `TEMP` at it; scan. | The user-temp category is unavailable or falls back; no personal file is offered for deletion. |
| 3 | Cleanup coordination | Start two portable copies; clean from both at once. | One copy deletes; the other reports every path as skipped; no double-delete error. |
| 4 | Cleanup identity | Replace a scanned file (same name, new contents/timestamps) before cleaning. | The changed file is skipped; nothing outside the reviewed snapshot is deleted. |
| 5 | Repair readiness | Boot with a pending restart; open System repair. | Diagnostics and repairs are blocked with the restart explanation; no command runs. |
| 6 | Restore point | As administrator, review a component-store repair. | A System Restore checkpoint is attempted; the result is recorded in the output. If System Restore is disabled, the output says so and the repair still requires explicit confirmation. |
| 7 | DISM | Run CheckHealth, ScanHealth, then RestoreHealth on a disposable VM. | Commands are the fixed catalog; output is captured/truncated honestly; a restart requirement is surfaced; a repair cannot run without fresh full diagnostics. |
| 8 | SFC | Run `sfc /verifyonly`, then `/scannow` only after a reviewed plan. | A zero exit with an `Error:` line is Failed; repair plans expire after 30 minutes and are single-use. |
| 9 | Driver export | On the test device, export the current OEM package, then verify it. | The exact reviewed INF is present; hashes match; a changed file fails verification. |
| 10 | Driver install/rollback | Install one reviewed peripheral update; roll back once. | Exact offer/device/source rechecked; restore point attempted; post-state read-back; backup retained; rollback uses Windows' retained driver only. |
| 11 | WinGet update | Update one disposable app through Software updates. | Publisher/version/scope/installer rechecked; agreements explicit; post-install version verified; an unverifiable result is NeedsReview. |
| 12 | Browser privacy | Preview/clean generated fixtures and one real profile per browser (Chrome, Edge, Brave, Firefox). | Unknown schemas are skipped with a named object; passwords/bookmarks/downloads preserved; WAL included; kept cookies unchanged. |
| 13 | Recycle Bin | Preview one drive, empty it, inspect results. | Whole-drive scope confirmed; only that drive's bin is affected; a non-empty result is NeedsReview. |
| 14 | Signing | Sign a release with a trusted certificate; open the administrator workspace. | No unsigned warning; a tampered or unsigned copy warns and refuses post-start replacement. |
| 15 | Shutdown | Close during a repair/driver install; kill the process during a pause. | Close waits for the Windows child; a killed ForgeSweeper releases its pauses automatically. |

## Recording results

For each case record: build hash, Windows build, exact steps, observed output,
whether any real system change occurred, and the report path under `Data\Reports`.
Attach the SBOM and the self-test JSON to the release record.
