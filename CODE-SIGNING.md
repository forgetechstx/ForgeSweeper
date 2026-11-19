# Code signing policy

ForgeSweeper is maintained by Forge Technologies under the GitHub account
[`forgetechstx`](https://github.com/forgetechstx).

## Current status

A SignPath Foundation application has been submitted. The project has not yet
been accepted and the current release is unsigned. No certificate or existing
SignPath sponsorship is claimed.

The proposed arrangement, if accepted, is free code signing provided by
[SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/). Signatures under that program
identify SignPath Foundation as publisher, not the GitHub account or brand.

## Roles and approval

- Author and maintainer: `forgetechstx`.
- Reviewer: `forgetechstx`.
- Release-signing approver: `forgetechstx`.

Signing requests must be approved manually. Only artifacts built from this
repository's reviewed source and build scripts may be submitted for signing.
Private signing keys must remain in the signing provider's protected key storage;
no release private keys, PFX files or signing credentials belong in Git.

The maintainer must enable MFA on GitHub and SignPath before onboarding. This
policy records that requirement; it does not assert the account's MFA state.

## Privacy and verification

See the [privacy policy](PRIVACY.md). ForgeSweeper does not send app telemetry to the
project. Explicit Windows Update and WinGet operations use Microsoft's services
under their normal policies. Download pages display the actual release signature
status and checksums. A trusted signature establishes publisher/content identity;
it does not guarantee immediate SmartScreen reputation or that software is safe.

Do not label a release SignPath-signed until its actual Authenticode signature
and the provider's approval have been verified. This policy must be updated if
the signing arrangement or team changes.
