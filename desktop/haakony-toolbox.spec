# Repackage the Electron build without stripping or modifying its bundled binaries.
%global debug_package %{nil}
%global _binary_payload w6.zstdio
%global source_date_epoch_from_changelog 0
# Bundled libraries are resolved relative to the executable or worker.
%global __requires_exclude ^(libffmpeg|libonnxruntime|libopenvino|libtbb)[.]so.*$
%global __os_install_post %{nil}
%global _build_id_links none
%global __provides_exclude_from ^/opt/haakony-toolbox/.*$
Name: haakony-toolbox
Version: %{toolbox_version}
Release: 1%{?dist}
Summary: Clipboard, snippets, screen capture and local transcription
License: LicenseRef-Haakony-Toolbox AND MIT AND Apache-2.0
URL: https://github.com/haakony-labs/toolbox
Source0: %{name}-%{version}-linux-%{electron_arch}.tar.gz
Source1: %{name}.desktop
Source2: icon.png
Requires: gtk3, nss, libXScrnSaver, alsa-lib, mesa-libgbm, xdg-utils
Recommends: xdg-desktop-portal, pipewire, pulseaudio-utils, python3-gobject-base, gtk4

%description
Haakony Toolbox keeps clipboard history in memory and provides local snippets,
screenshot annotation, screen recording, and optional whisper.cpp transcription.

%install
install -d "%{buildroot}/opt/%{name}" "%{buildroot}%{_bindir}"
tar -xzf "%{SOURCE0}" -C "%{buildroot}/opt/%{name}"
chmod 755 "%{buildroot}/opt/%{name}"
ln -s ../../opt/%{name}/%{name} "%{buildroot}%{_bindir}/%{name}"
install -Dm644 "%{SOURCE1}" "%{buildroot}%{_datadir}/applications/%{name}.desktop"
install -Dm644 "%{SOURCE2}" "%{buildroot}%{_datadir}/icons/hicolor/256x256/apps/%{name}.png"

%files
/opt/%{name}
%{_bindir}/%{name}
%{_datadir}/applications/%{name}.desktop
%{_datadir}/icons/hicolor/256x256/apps/%{name}.png
