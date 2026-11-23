ForgeSweeper 0.12.1 - Windows x64 portable build

Recommended download:
  ForgeSweeper-0.12.1-win-x64.zip
  Contains ForgeSweeper.exe, Microsoft.Management.Deployment.winmd, README.txt,
  Unblock-Portable.ps1, LICENSE, THIRD-PARTY-NOTICES.md and SHA256SUMS.txt.

Single executable:
  ForgeSweeper-0.12.1.exe
  ForgeSweeper restores the small WinGet metadata file beside itself.

Verify:
  Get-FileHash .\ForgeSweeper-0.12.1-win-x64.zip -Algorithm SHA256
  E8EE9D40DAF1A89332D2EA4F8AEE9CE01BF187D93B9CCDCF8A6E78F33313FF06

If Windows shows "Windows protected your PC" or an "Open File - Security
Warning", the file carries the Mark of the Web. Either:
  1. Right-click ForgeSweeper.exe -> Properties -> Unblock, then run it again.
  2. Run: powershell -NoProfile -ExecutionPolicy Bypass -File Unblock-Portable.ps1
  3. Choose More info -> Run anyway in the SmartScreen dialog.

This build is not signed with a trusted certificate; SmartScreen may warn until reputation is established.