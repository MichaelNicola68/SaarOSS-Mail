@echo off
setlocal
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -File "%~dp0NuGet-Pruefung.ps1"
set "SaarOSS_RESULT=%errorlevel%"
echo.
echo SaarOSS NuGet-Pruefung beendet. Rueckgabecode %SaarOSS_RESULT%.
pause
exit /b %SaarOSS_RESULT%
