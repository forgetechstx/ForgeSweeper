# SignPath Foundation application - draft answers

SignPath issues certificates in **SignPath Foundation's name**, not yours. Users
will see "SignPath Foundation" as the publisher. The download page already states
that signing is provided by the Foundation, which the application requires.

Replace every `<...>` placeholder before submitting. Do not submit until the
repository and download page are publicly reachable.

## Pre-submission checklist

- [ ] Public repository at a stable URL, with `README.md`, `LICENSE` (MIT),
      `PRIVACY.md`, `CHANGELOG.md`, and the audit/remediation documents.
- [ ] Public download page at the URL you enter, matching `dist\site\index.html`
      and mentioning SignPath Foundation for code signing.
- [ ] Public privacy policy URL (the generated `privacy.html` or the repository's
      `PRIVACY.md`).
- [ ] A released build (the ZIP in this repository's release folder) and release
      notes.
- [ ] CI passing on the default branch.
- [ ] A monitored contact address.

## Fields

| Field | Suggested answer |
| --- | --- |
| Project Name | `OSCleaner` |
| Repository URL | `https://github.com/forgetechstx/OSCleaner` |
| Homepage URL | `https://forgetechstx.github.io/OSCleaner/` |
| Download URL | `https://forgetechstx.github.io/OSCleaner/` (must mention SignPath) |
| Privacy Policy URL | `https://forgetechstx.github.io/OSCleaner/privacy.html` |
| Wikipedia URL | *(leave blank)* |
| Tagline | A portable, review-first Windows cleaner that shows every file before it is removed. |
| Category | System Utilities (or End User Applications if that is the closest option) |
| Description | OSCleaner is a portable Windows maintenance application built with C# and WPF. It scans selected cache and temporary locations and presents a reviewable plan before any file is removed, and applies the same review-and-confirm model to browser privacy data, Recycle Bin contents, Windows servicing diagnostics and repairs, driver updates, and application updates. It installs no service, account, startup task, or telemetry, and keeps its preferences and reports in a Data folder beside the executable. The project emphasizes explicit confirmation, conservative eligibility checks, and reproducible builds. |
| Reputation | The project is new and does not yet have broad adoption. Engineering evidence: a public GitHub Actions pipeline, 11 test harnesses with no failures, locked NuGet restore, a CycloneDX SBOM, release checksums, and a published security/correctness audit with a finding-by-finding remediation record (`AUDIT.md`, `REMEDIATION-0.10.0.md`). Add real download counts, stars, blog posts, or community discussions as they become available; do not invent adoption. |
| Maintainer Type | Individual |
| Build System | GitHub Actions (windows-latest) with the .NET 10 SDK; `dotnet restore --locked-mode`, `scripts/test.ps1`, `scripts/build.ps1`, `scripts/package.ps1`. |
| First / Last Name | Your legal name. |
| Email | A monitored project address. |
| Company Name | *(blank unless you have a legal entity)* |
| Primary Discovery Channel | Microsoft Learn - Code signing options for Windows app developers |
| Exact source | `https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options` |
| Code of Conduct | Required: read and agree. |
| Data processing | Required: agree to storage/processing for the application. |
| Marketing | Optional: leave unchecked unless you want it. |

## GitHub Pages

The download page and privacy policy can be hosted from the same repository:

1. Create a public repository named `OSCleaner` at
   <https://github.com/forgetechstx/OSCleaner> (empty, no README).
2. Push the local repository:
   ```powershell
   git remote add origin https://github.com/forgetechstx/OSCleaner.git
   git branch -M main
   git push -u origin main
   ```
3. Generate the site and publish it to the `gh-pages` branch:
   ```powershell
   .\scripts\New-WebsiteRelease.ps1 -BaseUrl https://forgetechstx.github.io/OSCleaner/ -RepositoryUrl https://github.com/forgetechstx/OSCleaner
   .\scripts\Publish-GitHubPages.ps1 -RepositoryUrl https://github.com/forgetechstx/OSCleaner.git
   ```
4. In **Settings > Pages**, choose **Deploy from a branch**, branch `gh-pages`,
   folder `/ (root)`, then confirm the exact URL shown there. If the repository
   name or case differs, use that URL in the application.

The page must mention SignPath Foundation, which `New-WebsiteRelease.ps1` does.
Create a GitHub Release containing the ZIP so the page and the application have a
published download.

## Honest eligibility notes

- **Reputation is the weakest field.** SignPath looks for evidence that a project
  is used or trusted. A brand-new repository with no downloads may be declined;
  publishing the site and collecting real usage first improves the application.
- **No proprietary components.** The source is MIT. Bundled Microsoft runtime,
  WinMD and SQLite are dependencies/system libraries, not proprietary project
  code.
- **Release required.** Sign the artifact users actually download, not a local
  test build.
- **Certificate identity.** The signature will say SignPath Foundation, and the
  Foundation may revoke it if its terms are violated. Keep the download page and
  repository consistent with the application.
