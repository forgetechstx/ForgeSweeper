# Privacy policy

ForgeSweeper is a local, portable Windows application. It does not create accounts,
collect telemetry, run analytics or advertising, or send usage data to the project.

## Data stored on your PC

ForgeSweeper's own persistent settings and records are kept in the `Data` folder beside the executable:

- cleaning preferences and exclusions;
- activity history (operation names, timestamps, counts and outcomes);
- operation reports (which can include local file paths, device names, software
  names and captured Windows tool output);
- per-profile cookie keep lists (site domains you enter);
- driver recovery exports.

These files stay on the PC unless you choose to export or share them. ForgeSweeper does
not upload them. Requested cleaning and maintenance also modify selected browser,
filesystem or Windows data in their normal locations. Windows components and vendor
installers can write their own caches and logs.

## Network access

ForgeSweeper adds no project telemetry service. Driver update checks use the
Windows Update Agent and its configured source; software update checks use the
installed Windows Package Manager (WinGet) and its configured source. Both are
started explicitly by you and are subject to Microsoft's and the package source's
own privacy terms. ForgeSweeper adds no separate telemetry or update service.
See the [Microsoft Privacy Statement](https://www.microsoft.com/en-us/privacy/privacystatement).

The portable executable self-extracts bundled .NET/native libraries under the
Windows temporary directory. This is standard .NET single-file behavior.

## Reports and exports

Reports can contain local paths, device details and Windows command output. They
are written beside the application and are only shared if you export them or send
them to support. Reports never contain cookie values or browsing URLs.

## Website

The download page is a static page. It uses no cookies, analytics, third-party
scripts or remote fonts. Your web host may keep standard access logs under its own
policy. GitHub hosts this project's source, issue tracker and download website; see the
[GitHub Privacy Statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).

## Contact

Open an issue in the project repository for privacy questions or deletion requests.
