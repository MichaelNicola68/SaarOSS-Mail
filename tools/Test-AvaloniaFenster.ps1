# Copyright (C) 2026 Michael Nicola
# SPDX-License-Identifier: GPL-3.0-only

param(
    [Parameter(Mandatory)][string]$Programm,
    [Parameter(Mandatory)][string]$Pruefverzeichnis,
    [switch]$NurFenster,
    [switch]$Einrichtung,
    [ValidateSet('Hell','Dunkel','Systemautomatik','Hoher-Kontrast')][string]$Design = 'Hell',
    [guid]$Profil = [guid]::Empty,
    [switch]$NurDesign
)

$ErrorActionPreference = 'Stop'
$executable = (Resolve-Path -LiteralPath $Programm).Path
$version = (Get-Item -LiteralPath $executable).VersionInfo.ProductVersion -replace '\+.*$',''
$root = (Resolve-Path -LiteralPath $Pruefverzeichnis).Path
$archive = Join-Path $root 'Isolierte-Pruefdaten\Synthetische-Avalonia-Pruefung.saaroffline'
if (-not ($Einrichtung -or $NurFenster) -and -not (Test-Path -LiteralPath $archive -PathType Leaf)) { throw 'Der synthetische Prüfsatz fehlt.' }
$run = Join-Path $root ('Avalonia-Fensterpruefung-' + (Get-Date -Format 'HHmmssfff'))
New-Item -ItemType Directory -Path $run | Out-Null
$log = Join-Path $run 'Avalonia-Oberflaeche.log'
$runtime = Get-ChildItem (Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App') -Directory |
    Where-Object Name -Match '^10\.' | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
foreach ($lib in 'UIAutomationTypes.dll','UIAutomationClient.dll','WindowsBase.dll') {
    Add-Type -LiteralPath (Join-Path $runtime.FullName $lib)
}
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class SaarossPruefEingabe {
    public delegate bool EnumCallback(IntPtr window, IntPtr context);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, IntPtr context);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    public static IntPtr FindVisible(uint pid, string title) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((handle, _) => {
            GetWindowThreadProcessId(handle, out uint owner);
            if (owner != pid || !IsWindowVisible(handle)) return true;
            var text = new StringBuilder(240);
            GetWindowText(handle, text, text.Capacity);
            if (text.ToString() != title) return true;
            found = handle;
            return false;
        }, IntPtr.Zero);
        return found;
    }
}
'@

$profileId = if ($Profil -eq [guid]::Empty) { [guid]::NewGuid().ToString('N') } else { $Profil.ToString('N') }
if ($Einrichtung) {
    $configuration = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "SaarOSS-Mail-Avalonia\pruefprofile\$profileId\konfiguration"
    if (Test-Path -LiteralPath $configuration) { throw 'Die Profilkennung wird bereits verwendet. Die Prüfung erwartet ein neues Testprofil.' }
    New-Item -ItemType Directory -Path $configuration | Out-Null
    $mode = [array]::IndexOf(@('Hell','Dunkel','Systemautomatik','Hoher-Kontrast'),$Design)
    @{Appearance=@{Mode=$mode};WindowWidth=1320;WindowHeight=780} |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $configuration 'ansicht.json') -Encoding utf8
    $profileId | Set-Content -LiteralPath (Join-Path $run 'Profilkennung.txt')
}
$script:process = Start-Process -FilePath $executable -ArgumentList '--pruefprofil',$profileId -PassThru
$zero = [UIntPtr]::Zero
$scope = [Windows.Automation.TreeScope]::Descendants
$name = [Windows.Automation.AutomationElement]::NameProperty
$driver = New-Object -ComObject WScript.Shell
function Record([string]$Message) { "BESTANDEN · $Message" | Tee-Object -FilePath $log -Append }
function Wait-Until([scriptblock]$Read,[string]$Label) {
    $until = [DateTime]::UtcNow.AddSeconds(12)
    do {
        $result = & $Read
        if ($result) { return $result }
        Start-Sleep -Milliseconds 140
    } while ([DateTime]::UtcNow -lt $until -and -not $process.HasExited)
    throw "Fensterprüfung: $Label"
}
function Main-Window {
    $process.Refresh()
    if ($process.MainWindowHandle -ne 0) { [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle) }
}
function Find-Name($Element,[string]$Label) {
    $item = $Element.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($name,$Label))
    if ($item) { return $item }
    if ($Label.EndsWith('…')) { return $Element.FindFirst($scope, [Windows.Automation.PropertyCondition]::new($name,$Label.Replace('…','...'))) }
}
function Window-ByTitle([string]$Title) {
    $handle = [SaarossPruefEingabe]::FindVisible([uint32]$process.Id,$Title)
    if ($handle -ne 0) { return [Windows.Automation.AutomationElement]::FromHandle($handle) }
}
function Test-TargetFocus {
    [uint32]$owner = 0
    [void][SaarossPruefEingabe]::GetWindowThreadProcessId([SaarossPruefEingabe]::GetForegroundWindow(), [ref]$owner)
    return $owner -eq $process.Id
}
function Focus-Target {
    if (Test-TargetFocus) { return }
    [void]$driver.AppActivate($process.Id)
    foreach ($attempt in 1..8) {
        Start-Sleep -Milliseconds 100
        if (Test-TargetFocus) { return }
    }
    throw 'Das Testfenster konnte nicht in den Vordergrund geholt werden. Eingabe wurde verhindert.'
}
function Keys([string]$Pattern) {
    Focus-Target
    $driver.SendKeys($Pattern)
    Start-Sleep -Milliseconds 160
}
function Click-Element($Element,[int]$Modifier=0,[switch]$Right,[double]$X=.5,[double]$Y=.5) {
    Focus-Target
    $bounds = $Element.Current.BoundingRectangle
    $point = [SaarossPruefEingabe+Point]@{ X=[int]($bounds.Left + $X*$bounds.Width); Y=[int]($bounds.Top + $Y*$bounds.Height) }
    if ($bounds.IsEmpty -or $bounds.Width -lt 2 -or $bounds.Height -lt 2) { throw 'Das Zielelement ist momentan nicht sichtbar.' }
    $ownerWindow = [SaarossPruefEingabe]::GetAncestor([SaarossPruefEingabe]::WindowFromPoint($point),2)
    [uint32]$owner=0
    [void][SaarossPruefEingabe]::GetWindowThreadProcessId($ownerWindow, [ref]$owner)
    if ($owner -ne $process.Id -or -not [SaarossPruefEingabe]::SetCursorPos($point.X,$point.Y)) { throw 'Das Zielelement gehört nicht zum sichtbaren Testfenster.' }
    Start-Sleep -Milliseconds 75
    Focus-Target
    if ($Modifier) { [SaarossPruefEingabe]::keybd_event([byte]$Modifier,0,0,$zero) }
    try {
        if ($Right) { [SaarossPruefEingabe]::mouse_event(8,0,0,0,$zero); Start-Sleep -Milliseconds 55; [SaarossPruefEingabe]::mouse_event(16,0,0,0,$zero) }
        else { [SaarossPruefEingabe]::mouse_event(2,0,0,0,$zero); Start-Sleep -Milliseconds 55; [SaarossPruefEingabe]::mouse_event(4,0,0,0,$zero) }
    } finally { if ($Modifier) { [SaarossPruefEingabe]::keybd_event([byte]$Modifier,0,2,$zero) } }
    Start-Sleep -Milliseconds 150
}
function Control-ByName($Container,[string]$Label) {
    Wait-Until { Find-Name $Container $Label } "Element fehlt: $Label"
}
function Snapshot($Window,[string]$Filename) {
    Focus-Target
    $rect=$Window.Current.BoundingRectangle
    $image=[Drawing.Bitmap]::new([int]$rect.Width,[int]$rect.Height)
    $graphics=[Drawing.Graphics]::FromImage($image)
    try {
        $graphics.CopyFromScreen([int]$rect.Left,[int]$rect.Top,0,0,$image.Size)
        $image.Save((Join-Path $run $Filename),[Drawing.Imaging.ImageFormat]::Png)
    } finally { $graphics.Dispose(); $image.Dispose() }
}

try {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $window = Wait-Until { Main-Window } 'Hauptfenster fehlt.'
    [void][SaarossPruefEingabe]::SetForegroundWindow($process.MainWindowHandle)
    if ($window.Current.Name -notlike 'SaarOSS Mail · Avalonia *' -or
        (-not $Einrichtung -and $window.Current.Name -ne "SaarOSS Mail · Avalonia $version")) { throw 'Avalonia-Profil oder Hauptfenster nicht verfügbar.' }
    Record "Windows-Anwendung öffnete ihr Hauptfenster im isolierten Profil ($($clock.ElapsedMilliseconds) ms ab Prüfbeginn)."
    if ($Einrichtung) {
        function Enabled($Container,[string]$Label,[bool]$Expected) {
            [void](Wait-Until {
                $element = Find-Name $Container $Label
                if ($element -and $element.Current.IsEnabled -eq $Expected) { $element }
            } "Aktivierung: $Label erwartet $Expected.")
        }
        function Enter-Value($Container,[string]$Label,[string]$Value) {
            Click-Element (Control-ByName $Container $Label)
            Keys ('^a' + $Value)
        }
        $accounts = Wait-Until { $control=Find-Name $window 'Konten …'; if ($control -and $control.Current.IsEnabled) { $control } } 'Kontenverwaltung wurde nicht aktiv.'
        Click-Element $accounts
        $accountWindow = Wait-Until { Window-ByTitle 'SaarOSS Mail · Konten' } 'Kontenverwaltung fehlt.'
        Click-Element (Control-ByName $accountWindow 'Konto hinzufügen …')
        $setup = Wait-Until { Window-ByTitle 'SaarOSS Mail · Konto einrichten' } 'Kontoeinrichtung fehlt.'
        $mainAction = 'IMAP und SMTP prüfen'
        $checkButtons = @($mainAction,'Nur IMAP prüfen','Nur SMTP prüfen')
        foreach ($label in $checkButtons + @('Konto speichern','Prüfung abbrechen')) { Enabled $setup $label $false }
        Enabled $setup 'Online gehen und Verbindung prüfen' $true
        if ($null -ne (Find-Name $setup 'IMAP-Server')) { throw 'Erweiterte Servereinstellungen sind beim Öffnen nicht eingeklappt.' }
        Snapshot $setup "Konto-Offline-$Design.png"
        Record "Offline-Einrichtung, eingeklappte Servereinstellungen und richtige Schaltflächenzustände in $Design."
        if ($NurDesign) {
            Keys '{ESC}'
            Keys '{ESC}'
            Keys '%{F4}'
            if (-not $process.WaitForExit(9000) -or $process.ExitCode -ne 0) { throw 'Programm wurde nicht regulär beendet.' }
            Record 'Einrichtungsfenster per Maus geöffnet, Dialoge per Tastatur geschlossen und Anwendung regulär beendet.'
            return
        }

        Enter-Value $setup 'Name' 'SaarOSS-Pruefkonto'
        Enter-Value $setup 'E-Mail-Adresse' 'avalonia-pruef@gmx.de'
        [void](Control-ByName $setup 'Erkannter Anbieter: GMX')
        Enter-Value $setup 'Kennwort oder App-Kennwort' 'Nur-Synthetisch-Alpha21'
        Click-Element (Control-ByName $setup 'Kennwort anzeigen')
        [void](Control-ByName $setup 'Kennwort verbergen')
        Keys ' '
        [void](Control-ByName $setup 'Kennwort anzeigen')
        Record 'GMX vor dem Verlassen des E-Mail-Feldes erkannt. Kennwort per Maus eingeblendet und per Tastatur wieder verborgen.'

        Click-Element (Control-ByName $setup 'Online gehen und Verbindung prüfen')
        $confirm = Wait-Until { Window-ByTitle 'SaarOSS Mail · Online-Wechsel bestätigen' } 'Zustimmungsdialog fehlt.'
        Snapshot $confirm 'Online-Zustimmung.png'
        Keys '{ESC}'
        [void](Control-ByName $setup 'Online-Wechsel abgelehnt. Alle Eingaben bleiben erhalten.')
        foreach ($label in $checkButtons + @('Konto speichern')) { Enabled $setup $label $false }
        [void](Control-ByName $setup 'Erkannter Anbieter: GMX')
        Record 'Zustimmung per Escape verweigert. Offline-Sperre und automatische Providerwahl blieben erhalten.'

        Click-Element (Control-ByName $setup 'Online gehen und Verbindung prüfen')
        $confirm = Wait-Until { Window-ByTitle 'SaarOSS Mail · Online-Wechsel bestätigen' } 'Erneuter Zustimmungsdialog fehlt.'
        Click-Element (Control-ByName $confirm 'Online gehen und prüfen')
        [void](Control-ByName $setup '✓ IMAP · Anmeldung bestätigt')
        [void](Control-ByName $setup '✓ SMTP (optional) · Anmeldung bestätigt')
        foreach ($label in $checkButtons + @('Konto speichern')) { Enabled $setup $label $true }
        Snapshot $setup 'Konto-Online.png'
        Record 'Zustimmung erteilt. Eingaben einschließlich Kennwort blieben erhalten. Beide simulierten Anmeldungen bestätigten getrennte Ergebnisse und aktivierten sämtliche Serverprüfungen und das Speichern.'

        Enter-Value $setup 'Kennwort oder App-Kennwort' 'Falsch-Synthetisch'
        Enabled $setup 'Konto speichern' $false
        Click-Element (Control-ByName $setup 'Nur IMAP prüfen')
        [void](Control-ByName $setup '! IMAP · Anmeldung fehlgeschlagen')
        Enabled $setup 'Konto speichern' $false
        Record 'Eine Änderung der Zugangsdaten entwertete die alte Prüfung. Simulierte Anmeldeablehnung sperrte das Speichern.'

        Enter-Value $setup 'Name' 'Zertifikat'
        Click-Element (Control-ByName $setup $mainAction)
        [void](Control-ByName $setup '! IMAP · Zertifikat abgelehnt, Anmeldung ungeprüft')
        [void](Control-ByName $setup '! SMTP (optional) · Zertifikat abgelehnt, Anmeldung ungeprüft')
        Enabled $setup 'Konto speichern' $false
        Click-Element (Control-ByName $setup 'Technische Verbindungsdetails')
        Click-Element (Control-ByName $setup 'Vollständige Diagnose öffnen …')
        $diagnosis = Wait-Until { Window-ByTitle 'SaarOSS Mail · Verbindungsdiagnose' } 'Diagnosefenster fehlt.'
        [void](Wait-Until {
            $diagnosis.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) |
                Where-Object { $_.Current.Name -like '*Sperrstatus: ungeprüft*' } | Select-Object -First 1
        } 'Technische Verbindungsdetails sind nicht sichtbar.')
        Snapshot $diagnosis 'Konto-Zertifikat.png'
        Keys '{ESC}'
        Click-Element (Control-ByName $setup 'Technische Verbindungsdetails')
        Enter-Value $setup 'Name' 'Sperrstatus'
        Enter-Value $setup 'Kennwort oder App-Kennwort' 'Nur-Synthetisch-Alpha21'
        Click-Element (Control-ByName $setup 'Nur IMAP prüfen')
        Click-Element (Control-ByName $setup 'IMAP-Sitzungsausnahme …')
        $confirm = Wait-Until { Window-ByTitle 'SaarOSS Mail · Zertifikatsausnahme bestätigen' } 'Ausnahmedialog fehlt.'
        Keys '{ESC}'
        [void](Control-ByName $setup 'Zertifikatsausnahme abgelehnt. Alle Eingaben bleiben erhalten.')
        Enabled $setup 'Konto speichern' $false
        Click-Element (Control-ByName $setup 'IMAP-Sitzungsausnahme …')
        $confirm = Wait-Until { Window-ByTitle 'SaarOSS Mail · Zertifikatsausnahme bestätigen' } 'Ausnahmedialog fehlt.'
        Click-Element (Control-ByName $confirm 'Für diese Sitzung zulassen und prüfen')
        [void](Control-ByName $setup '! IMAP · Anmeldung bestätigt · Sitzungsausnahme, Sperrstatus ungeklärt')
        Enabled $setup 'Konto speichern' $true
        Record 'Sitzungsausnahme per Tastatur abgelehnt und bei erneuter Abfrage per Maus für die synthetische Prüfung bestätigt.'
        Record 'Simulierter Zertifikatsfehler: IMAP und SMTP meldeten Anmeldung ungeprüft. Details ließen sich öffnen und schließen.'

        Enter-Value $setup 'Name' 'SMTP wartet'
        Enter-Value $setup 'Kennwort oder App-Kennwort' 'Nur-Synthetisch-Alpha21'
        Click-Element (Control-ByName $setup $mainAction)
        [void](Control-ByName $setup '! IMAP · Anmeldung bestätigt · Sitzungsausnahme, Sperrstatus ungeklärt')
        Enabled $setup 'Konto speichern' $false
        Click-Element (Control-ByName $setup 'Prüfung abbrechen')
        [void](Control-ByName $setup '○ SMTP (optional) · Abgebrochen')
        Enabled $setup 'Konto speichern' $true
        Click-Element (Control-ByName $setup 'Konto speichern')
        $accountLabel = 'SMTP wartet · avalonia-pruef@gmx.de'
        Click-Element (Control-ByName $accountWindow $accountLabel)
        Record 'SMTP-Abbruch nach erfolgreicher IMAP-Anmeldung erhielt die Speicherfreigabe. Das synthetische Konto erschien nach dem Speichern in der Kontenliste.'

        Click-Element (Control-ByName $accountWindow 'Kontoeigenschaften …')
        $setup = Wait-Until { Window-ByTitle 'SaarOSS Mail · Kontoeigenschaften' } 'Gespeichertes Konto lässt sich nicht erneut öffnen.'
        Click-Element (Control-ByName $setup 'Nur IMAP prüfen')
        [void](Control-ByName $setup '! IMAP · Anmeldung bestätigt · Sitzungsausnahme, Sperrstatus ungeklärt')
        Keys '{ESC}'
        Click-Element (Control-ByName $accountWindow 'Schlüsselspeicher prüfen')
        [void](Control-ByName $accountWindow 'Windows verwendet den getrennten Anmeldeinformationsspeicher beim Speichern.')
        Keys '{ESC}'
        Keys '%{F4}'
        if (-not $process.WaitForExit(9000) -or $process.ExitCode -ne 0) { throw 'Programm wurde nicht regulär beendet.' }
        $verification = Start-Process -FilePath $executable -ArgumentList '--gespeichert',$profileId -Wait -PassThru -WindowStyle Hidden
        try { if ($verification.ExitCode -ne 0) { throw "Geschützter Datenerhalt nach Programmende: Fehlercode $($verification.ExitCode)." } }
        finally { $verification.Dispose() }
        Record 'Konto wieder geöffnet, gespeichertes Testkennwort erfolgreich geprüft und Profil nach Programmende kontrolliert. Kein Kennwort in der Kontendatei. Anwendung regulär beendet.'
        return
    }

    if ($version -eq '0.3.0-alpha2') {
        $accounts = Wait-Until { $control=Find-Name $window 'Konten …'; if ($control -and $control.Current.IsEnabled) { $control } } 'Kontenverwaltung wurde nicht aktiv.'
        Click-Element $accounts
        $accountWindow = Wait-Until { Window-ByTitle 'SaarOSS Mail · Konten' } 'Kontenverwaltung fehlt.'
        Snapshot $accountWindow 'Avalonia-Konten.png'
        $addAccount = Find-Name $accountWindow 'Konto hinzufügen …'
        if ($addAccount) { Click-Element $addAccount } else { Click-Element $accountWindow -X .115 -Y .79 }
        $setup = Wait-Until { Window-ByTitle 'SaarOSS Mail · Konto einrichten' } 'Kontoeinrichtung fehlt.'
        $probe = Find-Name $setup 'IMAP und SMTP prüfen'
        $save = Find-Name $setup 'Konto speichern'
        if ($probe -and $save) {
            if ($probe.Current.IsEnabled -or $save.Current.IsEnabled) { throw 'Eine Offline-Prüfung oder ungeprüftes Speichern war aktiv.' }
            Record 'Offline-Prüfung und ungeprüftes Speichern blieben gesperrt.'
        }
        Snapshot $setup 'Avalonia-Kontoeinrichtung.png'
        Keys '{ESC}'
        Keys '{ESC}'
        Record 'Kontenverwaltung und Einrichtung per Maus geöffnet. Beide Dialoge per Tastatur geschlossen.'
    }
    if ($NurFenster) {
        $design = Find-Name $window 'Design'
        foreach ($index in 0..3) {
            if ($design) { Click-Element $design } else { Click-Element $window -X .685 -Y .136 }
            Keys '{HOME}'
            if ($index -gt 0) { Keys ("{{DOWN {0}}}" -f $index) }
            Keys '{ENTER}'
            $file = @('Hell','Dunkel','Automatik','Hoher-Kontrast')[$index]
            Snapshot $window "Avalonia-$file.png"
        }
        Record 'Vier Darstellungen per Maus und Tastatur aufgerufen und fotografiert.'
        Keys '%{F4}'
        if (-not $process.WaitForExit(9000) -or $process.ExitCode -ne 0) { throw 'Programm wurde nicht regulär beendet.' }
        Record 'Gepackte Anwendung regulär beendet.'
        return
    }
    Click-Element (Control-ByName $window 'Offline-Sicherung öffnen …')
    $picker = Wait-Until {
        $dialog=Window-ByTitle 'Verschlüsselte Offline-Sicherung auswählen'
        if ($dialog) { $dialog }
    } 'Nativer Windows-Dateidialog wurde nicht angezeigt.'
    Keys '%n'
    Keys ($archive.Replace('(','{(}').Replace(')','{)}'))
    Keys '{ENTER}'
    $password = Wait-Until { Window-ByTitle 'Sicherungskennwort' } 'Kennwortdialog fehlt.'
    Keys 'Nur-synthetisches-Avalonia-Kennwort-030'
    Click-Element (Control-ByName $password 'Vorschau prüfen')
    $approval = Wait-Until { Window-ByTitle 'Offline-Sicherung · Importvorschau' } 'Vorschau fehlt.'
    Snapshot $approval 'Offline-Vorschau.png'
    $read = [Diagnostics.Stopwatch]::StartNew()
    Click-Element (Control-ByName $approval 'Für diese Sitzung öffnen')
    $subject = Control-ByName $window 'Prüfnachricht 121'
    Record "Dateidialog, Kennwort, Vorschau und erste Nachrichtenseite bestanden ($($read.ElapsedMilliseconds) ms ab Bestätigung)."
    Click-Element $subject
    if ($version -eq '0.3.0-alpha1') {
        [void](Control-ByName $window 'Schutzakte · Abweichende Antwortadresse · Nurtext aus lokaler Kopie')
    } else {
        $currentName = [Windows.Automation.AutomationElement]::NameProperty
        [void](Wait-Until { $window.FindAll($scope,[Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.Name -like 'Schutzakte · *Abweichende Antwortadresse*' } | Select-Object -First 1 } 'Gespeicherte Antwortadresse wurde nicht angezeigt.')
    }
    Record 'Nachrichtenklick öffnet den Nurtext und zeigt die tatsächlich gespeicherte abweichende Antwortadresse.'
    $checks = $window.FindAll($scope,[Windows.Automation.PropertyCondition]::new($name,'Nachricht markieren'))
    if ($checks.Count -lt 3 -or $checks.Count -ge 100) { throw "Unerwartete Zahl erzeugter Zeilen: $($checks.Count)" }
    Click-Element $checks.Item(0)
    Click-Element $checks.Item(2)
    [void](Control-ByName $window '2 ausgewählt · 100 auf dieser Seite')
    Click-Element $checks.Item(0)
    [void](Control-ByName $window '1 ausgewählt · 100 auf dieser Seite')
    Record "Zwei nicht zusammenhängende Kontrollkästchen und Abwahl geprüft. $($checks.Count) erzeugte Zeilen bei 100 geladenen Einträgen."
    Click-Element (Control-ByName $window 'Alle geladenen Nachrichten markieren')
    [void](Control-ByName $window '100 ausgewählt · 100 auf dieser Seite')
    Click-Element (Control-ByName $window 'Alle geladenen Nachrichten markieren')
    [void](Control-ByName $window '0 ausgewählt · 100 auf dieser Seite')
    Click-Element $subject
    Keys '^a'
    [void](Control-ByName $window '100 ausgewählt · 100 auf dieser Seite')
    Click-Element $subject -Right
    [void](Control-ByName $window 'Nachricht lesen')
    Keys '{ESC}'
    [void](Control-ByName $window '100 ausgewählt · 100 auf dieser Seite')
    Record 'Tabellenkopf, Strg+A und Rechtsklick ohne Verlust der getrennten Markierung.'
    Click-Element (Control-ByName $window 'Weitere laden')
    [void](Control-ByName $window '0 ausgewählt · 100 auf dieser Seite')
    Click-Element (Control-ByName $window 'Erste Seite')
    [void](Control-ByName $window 'Prüfnachricht 121')
    $search = Control-ByName $window 'Nachrichten durchsuchen'
    Click-Element $search
    Keys 'Prüfnachricht 121'
    Keys '{ENTER}'
    [void](Control-ByName $window '0 ausgewählt · 1 auf dieser Seite')
    Record 'Seitenwechsel, Suchfeld und Suchbegrenzung auf passende Nachrichten geprüft.'
    Click-Element $search
    Keys '^a{BACKSPACE}{ENTER}'
    [void](Control-ByName $window '0 ausgewählt · 100 auf dieser Seite')
    $design = Control-ByName $window 'Design'
    for ($index=0; $index -lt 4; $index++) {
        Click-Element $design
        Keys '{HOME}'
        if ($index -gt 0) { Keys ("{{DOWN {0}}}" -f $index) }
        Keys '{ENTER}'
        $file = @('Hell','Dunkel','Automatik','Hoher-Kontrast')[$index]
        Snapshot $window "Avalonia-$file.png"
    }
    Record 'Vier Darstellungen per Maus und Tastatur aufgerufen und fotografiert.'
    Click-Element (Control-ByName $window 'Sicherung schließen')
    [void](Control-ByName $window 'Öffne eine verschlüsselte Offline-Sicherung.')
    Focus-Target
    Keys '%{F4}'
    if (-not $process.WaitForExit(9000) -or $process.ExitCode -ne 0) { throw 'Programm wurde nicht regulär beendet.' }
    Record 'Sitzung geschlossen und gepackte Anwendung regulär beendet.'
} catch {
    "FEHLER · $($_.Exception.Message)" | Tee-Object -FilePath $log -Append
    if (-not $process.HasExited) {
        $visible=[Windows.Automation.AutomationElement]::RootElement.FindAll([Windows.Automation.TreeScope]::Children,[Windows.Automation.Condition]::TrueCondition) |
            Where-Object { $_.Current.ProcessId -eq $process.Id }
        "Fenster des Prüfprozesses · $(($visible | ForEach-Object { $_.Current.Name }) -join ', ')" | Add-Content -LiteralPath $log
        try { if ($window) { Snapshot $window 'Abbruchzustand.png' } } catch { }
    }
    throw
} finally {
    if (-not $process.HasExited) { [void]$process.CloseMainWindow(); if (-not $process.WaitForExit(4000)) { $process.Kill(); $process.WaitForExit() } }
    $process.Dispose()
}
