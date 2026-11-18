# Publishing ForgeSweeper on a website

A website download is the least forgiving distribution channel: every file gets
the Mark of the Web, browsers and SmartScreen evaluate the publisher, and a new
unsigned release will warn. This document is the practical checklist.

## What the download experience looks like

| Build | Browser download | First run |
| --- | --- | --- |
| Unsigned | Edge/Chrome may warn that the file is not commonly downloaded | SmartScreen "Windows protected your PC" and a UAC "Unknown publisher" prompt |
| Signed, trusted publisher, new file | Usually downloads normally | SmartScreen may still warn until reputation builds; UAC shows the publisher |
| Signed, established reputation | Normal | Generally no warning |
| Microsoft Store MSIX | Store install | No SmartScreen warning; Store signs the package |

A certificate installed on the *user's* machine does not remove SmartScreen on
other machines. A self-signed certificate is worse for public distribution: users
who have not installed the root get a strong block.

## Signing options

1. **SignPath Foundation — free for qualifying open source** (recommended first
   try). ForgeSweeper is MIT-licensed. SignPath verifies that the binary was built
   from the repository, signs it with an OV-level certificate in their HSM, and
   integrates with CI. Apply at <https://signpath.org/apply>. Their terms require
   an OSI-approved license without commercial dual-licensing, no proprietary
   components (system libraries excepted), an actively maintained and documented
   project, and an existing release.
2. **Azure Artifact Signing (formerly Trusted Signing)** — about $9.99/month, no
   USB token, CI-friendly. Organizations in the USA, Canada, EU or UK need a
   verifiable tax history of three or more years; individual developers are
   currently limited to the USA and Canada. See
   <https://learn.microsoft.com/en-us/azure/trusted-signing/>.
3. **OV certificate** — typically $150–300/year from DigiCert, Sectigo,
   GlobalSign, Certum or similar. The CA validates your legal identity; the
   private key must live in a FIPS 140-2 Level 2 / Common Criteria EAL4+ hardware
   token or cloud HSM. Signing in CI is easiest with a cloud-HSM option.
4. **Microsoft Store MSIX** — Microsoft re-signs the package, so users see no
   SmartScreen warning. This is the only guaranteed zero-warning path for public
   users, but it changes ForgeSweeper from a portable executable into an installed
   MSIX package.
5. **EV certificate** — no longer worth buying for SmartScreen. Since 2024,
   EV-signed files go through the same reputation-building process as OV.

Microsoft's comparison: <https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options>.

## Signing with this repository

`scripts\build.ps1` signs the staged executable when one of these is set:

```powershell
# Certificate in CurrentUser\My or LocalMachine\My (Code Signing EKU + private key)
$env:OSCLEANER_SIGN_CERT_SHA1 = 'THUMBPRINT'
.\scripts\build.ps1

# Or a PFX (cloud-HSM exports may not allow this; prefer the certificate store)
$env:OSCLEANER_SIGN_PFX_PATH = 'C:\path\release.pfx'
$env:OSCLEANER_SIGN_PFX_PASSWORD = '...'
.\scripts\build.ps1
```

The script timestamps the signature and refuses a non-trusted chain unless
`-AllowUntrustedSignature` is passed for local testing. For SignPath or Azure,
signing happens in the CI step before `scripts\package.ps1`; see the provider's
GitHub Action.

Keep the certificate and password out of the repository and CI logs. Use a
secret store, and never commit a PFX or private key.

## Build the upload bundle

```powershell
.\scripts\test.ps1
.\scripts\build.ps1
.\scripts\package.ps1
.\scripts\New-Sbom.ps1
.\scripts\New-WebsiteRelease.ps1 -BaseUrl https://example.com/downloads/
```

`dist\site\` then contains:

- `index.html` — a self-contained download page with version, size, hashes,
  verification steps and SmartScreen guidance.
- `ForgeSweeper-<version>-win-x64.zip` — the portable archive.
- `ForgeSweeper-<version>.exe` — the single executable.
- `README.txt`, `Unblock-Portable.ps1`, `SHA256SUMS.txt`.
- `release.json` — machine-readable version, size, SHA-256, signature status and
  publisher.

Upload the **contents** of `dist\site\`, not `dist\win-x64\Data`. The release
folder must never contain the maintainer's `Data` folder.

## Hosting checklist

- Serve everything over HTTPS, with HSTS. Do not offer an HTTP mirror.
- Send `Content-Type: application/octet-stream` and
  `Content-Disposition: attachment; filename="..."` for `.exe`; use
  `application/zip` for the archive. Example nginx:

  ```nginx
  location ~* \.(exe|zip)$ {
      add_header Content-Disposition "attachment";
      add_header X-Content-Type-Options "nosniff";
      types { application/octet-stream exe; application/zip zip; }
  }
  ```

- Keep versioned filenames and old releases; do not overwrite a published file
  with a different build. Browsers and security products cache reputation and
  hashes by file.
- Publish `SHA256SUMS.txt` and `release.json` next to the binaries, and show the
  hash on the page. Users should verify before running.
- Avoid third-party scripts/trackers on the download page; keep it static.
- Cache `index.html` briefly and versioned binaries for a long time.
- If you use a CDN or mirror, verify the hash after upload from a clean client.
- Do not tell users to disable SmartScreen. Give the `Unblock` / **More info →
  Run anyway** instructions and the checksum.
- Consider GitHub Releases as a second channel, and submit a WinGet manifest once
  the installer is signed and stable.

## Release checklist

1. Run `scripts\test.ps1` and confirm all harnesses pass.
2. Build and sign (`scripts\build.ps1`).
3. Verify `Get-AuthenticodeSignature` reports `Valid` and the expected publisher.
4. Package (`scripts\package.ps1`), generate the SBOM, then generate the website
   bundle.
5. Upload `dist\site\*`; confirm the hashes on the live page match the local
   files.
6. Download the published ZIP from a clean machine, verify SHA-256, run
   `--self-test report.json`, and confirm `ok: true`.
7. Add release notes to `CHANGELOG.md` and link them from the page.
8. Submit the signed binary to Microsoft's feedback channels if you want to help
   SmartScreen reputation; it is earned over downloads and time, not granted on
   request.

## Reputation

SmartScreen reputation is per publisher/file and grows with downloads and clean
usage. Consistent signing identity across releases is what lets later versions
inherit trust. A brand-new signed file can still warn; that is expected and is
not a defect in the signature. Microsoft Store MSIX remains the only way to
guarantee no warning from the first download.
