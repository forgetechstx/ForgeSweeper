# SignPath Foundation application - preparation

Maintainer: Forge Technologies / `forgetechstx`.

The maintainer has authorized making source and releases public for this application.
SignPath has not approved the project and no SignPath certificate/signature is claimed.
The current release is unsigned. The Foundation's publisher identity would be
**SignPath Foundation**, rather than the GitHub handle or Forge Technologies.

## Fields to use after public URLs and CI are verified

| Field | Answer |
| --- | --- |
| Project Name | ForgeSweeper |
| Repository URL | https://github.com/forgetechstx/ForgeSweeper |
| Homepage URL | https://forgetechstx.github.io/ForgeSweeper/ |
| Download URL | https://forgetechstx.github.io/ForgeSweeper/ |
| Privacy Policy URL | https://forgetechstx.github.io/ForgeSweeper/privacy.html |
| Wikipedia URL | Leave blank. |
| Tagline | Portable Windows cleanup and maintenance with review before manual changes. |
| Category | Other (System Utilities if offered). |
| Maintainer Type | Individual, unless the applicant confirms a different legal arrangement. |
| Build System | GitHub Actions. Windows runner with .NET 10 SDK, locked restore, tests, portable publish, self-test, package, SBOM and website artifacts. |
| Primary Discovery Channel | Microsoft Learn, if this accurately reflects how the applicant discovered the program. |
| Exact source | https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options |
| First / Last Name | Applicant must supply the name for the SignPath account. |
| Email | Applicant must supply a monitored address and authorize sharing it with SignPath. |
| Company Name | Only if applicable; the Forge Technologies brand alone does not establish a legal organization. |

## Description

ForgeSweeper is a portable Windows maintenance tool maintained by Forge Technologies
under the GitHub account forgetechstx. It helps users inspect cleanup candidates
and review manual maintenance actions before applying changes. Browser privacy
cleaning preserves supported password and bookmark data; Recycle Bin emptying
explicitly reviews a whole drive's bin. The application installs no service or
startup task and stores preferences and reports beside its executable. Windows
and Microsoft package services remain responsible for their own update activity.

## Reputation

ForgeSweeper (formerly OSCleaner) is new and does not yet have established widespread adoption. Evidence
available for review includes its MIT-licensed source, public CI results, fixture
test harnesses, release checksums/SBOM, and published audit/remediation records.
These demonstrate engineering work, not independent endorsements or download
numbers. Report actual CI passes/skips; do not call platform skips passes.

- CI: https://github.com/forgetechstx/ForgeSweeper/actions
- Audit: https://github.com/forgetechstx/ForgeSweeper/blob/main/AUDIT.md
- Remediation: https://github.com/forgetechstx/ForgeSweeper/blob/main/REMEDIATION-0.10.0.md
- Release: https://github.com/forgetechstx/ForgeSweeper/releases/tag/v0.11.0
- Signing policy: https://github.com/forgetechstx/ForgeSweeper/blob/main/CODE-SIGNING.md

## Required before submission

- Verify public source, download, homepage and privacy URLs without authentication.
- Verify CI completed successfully; record any skipped environment-dependent tests.
- Publish the actual portable artifact and checksums with an honest unsigned status.
- Ensure MFA is enabled for every GitHub and SignPath team member; do not assert
  this has been verified merely because a policy document exists.
- Applicant reviews the SignPath Code of Conduct and personal-data processing
  consent. Marketing remains optional and unchecked by default.
- Applicant provides required contact details and approves the final submission.
- SignPath decides eligibility/reputation; application does not guarantee approval.

The homepage includes a Code signing policy naming forgetechstx as author,
reviewer and signing approver. It describes SignPath as a proposed arrangement
pending acceptance, avoiding an unearned claim that signing is already provided.
Once accepted, update the policy with the approved arrangement and integrate
manual signing approval into CI. Do not create/export/commit release private keys.

## Current guidance

SignPath requirements: https://signpath.org/terms
Application: https://signpath.org/apply
Microsoft comparison: https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options

EV signing does not provide an automatic SmartScreen bypass. A signed portable
EXE remains portable; new signed builds may still need publisher/file reputation.

## Rename note

Version 0.11.0 introduces the ForgeSweeper product name. The audit and remediation records retain the OSCleaner name and 0.10.0 version they reviewed. ForgeSweeper retains those safeguards; no SignPath approval or signature has yet been obtained. Use the new ForgeSweeper URLs throughout the application.
