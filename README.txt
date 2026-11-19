ForgeSweeper 0.12.0 - Windows x64 portable build

Recommended download:
  ForgeSweeper-0.12.0-win-x64.zip
  Contains ForgeSweeper.exe, Microsoft.Management.Deployment.winmd, README.txt,
  Unblock-Portable.ps1 and SHA256SUMS.txt.

Single executable:
  ForgeSweeper-0.12.0.exe
  ForgeSweeper restores the small WinGet metadata file beside itself.

Verify:
  Get-FileHash .\ForgeSweeper-0.12.0-win-x64.zip -Algorithm SHA256
  36547DFF2E6980D0B8637ECE7947CEA1708E15EBA8D1337E92B0CEBFA0D6C94B

If Windows shows "Windows protected your PC" or an "Open File - Security
Warning", the file carries the Mark of the Web. Either:
  1. Right-click ForgeSweeper.exe -> Properties -> Unblock, then run it again.
  2. Run: powershell -NoProfile -ExecutionPolicy Bypass -File Unblock-Portable.ps1
  3. Choose More info -> Run anyway in the SmartScreen dialog.

This build is not signed with a trusted certificate; SmartScreen may warn until reputation is established.