# Privacy policy

OSCleaner is a local, portable Windows application. It does not create accounts,
collect telemetry, run analytics or advertising, or send usage data to the project.

## Data stored on your PC

OSCleaner writes only to the `Data` folder beside the executable:

- cleaning preferences and exclusions;
- activity history (operation names, timestamps, counts and outcomes);
- operation reports (which can include local file paths, device names, software
  names and captured Windows tool output);
- per-profile cookie keep lists (site domains you enter);
- driver recovery exports.

These files stay on the PC unless you choose to export or share them. OSCleaner does
not upload them.

## Network access

OSCleaner makes no background network connections. Driver update checks use the
Windows Update Agent and its configured source; software update checks use the
installed Windows Package Manager (WinGet) and its configured source. Both are
started explicitly by you and are subject to Microsoft's and the package source's
own privacy terms. OSCleaner adds no separate telemetry or update service.

The portable executable self-extracts bundled .NET/native libraries under the
Windows temporary directory. This is standard .NET single-file behavior.

## Reports and exports

Reports can contain local paths, device details and Windows command output. They
are written beside the application and are only shared if you export them or send
them to support. Reports never contain cookie values or browsing URLs.

## Website

The download page is a static page. It uses no cookies, analytics, third-party
scripts or remote fonts. Your web host may keep standard access logs under its own
policy.

## Contact

Open an issue in the project repository for privacy questions or deletion requests.
