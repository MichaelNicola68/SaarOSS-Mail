@echo off
setlocal EnableExtensions DisableDelayedExpansion
set "RESULT=1"
pushd "%~dp0" || goto end
if not exist "tools\Windows-Pruefkandidat.ps1" (
  echo Bitte das gesamte ZIP entpacken und den Starter im Hauptordner starten.
  goto done
)
call :findpwsh
if defined PWSH goto run
echo PowerShell 7 wurde weder in den Standardordnern noch im Suchpfad gefunden.
echo Zum Erstellen der Windows-Ausgabe wird PowerShell 7 benoetigt.
set "WINGET=%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe"
if not exist "%WINGET%" goto manual
echo Microsoft PowerShell 7 mit WinGet installieren? Internetzugriff erforderlich.
echo Ohne Zustimmung wird nichts installiert.
"%SystemRoot%\System32\choice.exe" /C NJ /N /M "N = beenden, J = installieren: "
if not "%ERRORLEVEL%"=="2" goto done
"%WINGET%" install --id Microsoft.PowerShell --exact --source winget
set "INSTALLCODE=%ERRORLEVEL%"
call :findpwsh
if defined PWSH goto run
echo WinGet-Rueckgabecode: %INSTALLCODE%
echo Nach erfolgreicher Installation den Starter erneut oeffnen.
:manual
echo Microsoft-Anleitung fuer die Windows-x64-Installation:
echo https://learn.microsoft.com/de-de/powershell/scripting/install/install-powershell-on-windows
goto done
:run
echo Verwende "%PWSH%"
"%PWSH%" -NoLogo -NoProfile -Command "$ErrorActionPreference='Stop'; $hashes=@{'tools/Windows-Pruefkandidat.ps1'='295149EB78E6C63A0690AFC3E11456AAB1CF2B93B72B4ED18BB94674C827F51F';'tools/LocalAcceptance/Pruefpaket.ps1'='DA31044564458CF982D1EA8FCC5D915793FC0015125F61AE8844F8605C5122D5';'tools/Build-AvaloniaPakete.ps1'='D8FD5974CBC4181AF807A352C1C650FAA92F507FA992534ADBB55296DFB67B52';'tools/LocalAcceptance/Invoke-ReleaseNuGetAudit.ps1'='945D8108D07614007FCB447FDFDF465BB9F8728815BA725F32881DF8ABCD9AB8';'tools/Test-Windows-UpdateMenue.ps1'='8402F6647F1F238D2DA5842C4E85CE9BB049AE9E091C7E73814A00B0D96803C3';'Abnahme/Start.ps1'='E5F603E05859B384EFFECB687AFD1DE888BBFD34C16EECC371B7E04F58B6AC6D';'Abnahme/Isoliert.ps1'='4DB147958FB9829E98025111CEE6C0C5A95CA92E6C1746690AB13BD122310FC5'}; $mark=@(); foreach($name in $hashes.Keys){ $p=Join-Path $PWD.Path $name; $item=Get-Item -LiteralPath $p -Force; while ($null -ne $item){ if($item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)){throw 'Umgeleiteter Pfad.'}; if($item -is [IO.FileInfo]){$item=$item.Directory}else{$item=$item.Parent} }; if((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -cne $hashes[$name]){throw ('SHA-256 stimmt nicht: '+$name)}; if(Get-Item -LiteralPath $p -Stream Zone.Identifier -ErrorAction SilentlyContinue){$mark+=$name} }; $policy=Get-ExecutionPolicy; Write-Host ('BESTANDEN | SHA-256 der 7 Startskripte. PowerShell 7 | '+$policy); if ($policy -in 'Restricted','AllSigned'){throw 'Lokale Richtlinie sperrt unsignierte Skripte. Keine Aenderung vorgenommen.'}; if ($mark.Count -gt 0 -and $policy -eq 'RemoteSigned'){ Write-Host 'Diese Skripte tragen eine Downloadmarkierung und sind nicht digital signiert:'; $mark | ForEach-Object {Write-Host $_}; if((Read-Host 'Nur bei vertrauenswuerdiger Herkunft mit JA die Markierung dieser Dateien entfernen. Enter bricht ab') -cne 'JA'){exit 2}; foreach($name in $mark){$p=Join-Path $PWD.Path $name; if((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -cne $hashes[$name]){throw 'Skript wurde veraendert.'}; Unblock-File -LiteralPath $p} }; exit 0"
set "RESULT=%ERRORLEVEL%"
if not "%RESULT%"=="0" goto done
"%PWSH%" -NoLogo -NoProfile -File "%~dp0tools\Windows-Pruefkandidat.ps1" -Aktion Nachtest
set "RESULT=%ERRORLEVEL%"
:done
popd
:end
echo.
echo SaarOSS-Starter beendet. Rueckgabecode %RESULT%.
pause
exit /b %RESULT%

:findpwsh
set "PWSH="
if defined ProgramW6432 call :check "%ProgramW6432%\PowerShell\7\pwsh.exe"
call :check "%ProgramFiles%\PowerShell\7\pwsh.exe"
call :check "%LOCALAPPDATA%\Programs\PowerShell\7\pwsh.exe"
call :check "%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe"
for %%P in (pwsh.exe) do if not "%%~$PATH:P"=="" call :check "%%~$PATH:P"
exit /b 0

:check
if defined PWSH exit /b 0
if not exist "%~1" exit /b 0
"%~1" -NoLogo -NoProfile -NonInteractive -Command "if ($PSVersionTable.PSVersion.Major -ge 7 -and [Environment]::Is64BitProcess) { exit 0 } else { exit 1 }" >nul 2>nul
if not errorlevel 1 set "PWSH=%~1"
exit /b 0
