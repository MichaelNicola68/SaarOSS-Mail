# Lokale RPM-Bauvorlage für Fedora und openSUSE. Native Abnahme ausstehend.
%global debug_package %{nil}
%global appdir /opt/saaross-mail-avalonia
%global sourcefolder SaarOSS-Mail-0.5.0-alpha1-Avalonia-linux-x64
Name: saaross-mail-avalonia
Version: 0.5.0~alpha1
Release: 1
Summary: SaarOSS Mail Avalonia für persönliche Tests
License: GPL-3.0-only
URL: https://saaross.de
Source0: %{sourcefolder}.tar.gz
ExclusiveArch: x86_64
Requires: libsecret-1.so.0()(64bit)
Requires: libX11.so.6()(64bit)
Requires: libICE.so.6()(64bit)
Requires: libSM.so.6()(64bit)
Requires: libfontconfig.so.1()(64bit)

%description
Deutschsprachiger E-Mail-Client. Für dauerhafte Zugangsdaten wird der entsperrte Secret Service der grafischen Benutzersitzung benötigt.

%prep
%setup -q -n %{sourcefolder}

%build

%install
install -d "%{buildroot}%{appdir}" "%{buildroot}%{_datadir}/applications"
cp -a . "%{buildroot}%{appdir}/"
cat > "%{buildroot}%{_datadir}/applications/de.saaross.MailAvalonia.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=SaarOSS Mail Avalonia (Test)
Exec=/opt/saaross-mail-avalonia/SaarOSS.Mail.Desktop.Avalonia
Terminal=false
Categories=Network;Email;
DESKTOP

%files
%{appdir}
%{_datadir}/applications/de.saaross.MailAvalonia.desktop
