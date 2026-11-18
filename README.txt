OSCleaner 0.10.0 - Windows x64 portable build

Recommended download:
  OSCleaner-0.10.0-win-x64.zip
  Contains OSCleaner.exe, Microsoft.Management.Deployment.winmd, README.txt,
  Unblock-Portable.ps1 and SHA256SUMS.txt.

Single executable:
  OSCleaner-0.10.0.exe
  OSCleaner restores the small WinGet metadata file beside itself.

Verify:
  Get-FileHash .\OSCleaner-0.10.0-win-x64.zip -Algorithm SHA256
  F3AA9A0AE6912664B1136D9EE06A0F1F12B3522DE71CDF522EF1B62DC0BBC89C

If Windows shows "Windows protected your PC" or an "Open File - Security
Warning", the file carries the Mark of the Web. Either:
  1. Right-click OSCleaner.exe -> Properties -> Unblock, then run it again.
  2. Run: powershell -NoProfile -ExecutionPolicy Bypass -File Unblock-Portable.ps1
  3. Choose More info -> Run anyway in the SmartScreen dialog.

This build is not signed with a trusted certificate; SmartScreen may warn until reputation is established.