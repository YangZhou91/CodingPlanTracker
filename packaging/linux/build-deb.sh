#!/usr/bin/env bash
set -euo pipefail
if [[ $# -ne 3 ]]; then echo "Usage: build-deb.sh VERSION PUBLISH_DIR OUTPUT_DEB" >&2; exit 2; fi
version="$1"; publish_dir="$(realpath "$2")"; output="$(realpath -m "$3")"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ -f "$publish_dir/PlanMeter.Linux" && -f "$publish_dir/planmeter-version.txt" ]]
[[ "$(cat "$publish_dir/planmeter-version.txt")" == "$version" ]]
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
root="$work/root"
mkdir -p "$root/DEBIAN" "$root/opt/planmeter" "$root/usr/bin" "$root/usr/share/applications"
# Archive symlinks are not expected in the self-contained publish output.
if find "$publish_dir" -type l -print -quit | grep -q .; then echo "Unexpected symlink in publish output" >&2; exit 1; fi
cp -a "$publish_dir"/. "$root/opt/planmeter/"
chmod 755 "$root/opt/planmeter/PlanMeter.Linux"
cat > "$root/usr/bin/planmeter" <<'LAUNCHER'
#!/bin/sh
exec /opt/planmeter/PlanMeter.Linux "$@"
LAUNCHER
chmod 755 "$root/usr/bin/planmeter"
cat > "$root/usr/share/applications/planmeter.desktop" <<'DESKTOP'
[Desktop Entry]
Type=Application
Name=PlanMeter
Comment=Monitor AI subscription quotas
Exec=/usr/bin/planmeter
TryExec=/usr/bin/planmeter
Terminal=false
Categories=Utility;
DESKTOP
cat > "$root/DEBIAN/control" <<CONTROL
Package: planmeter
Version: $version
Section: utils
Priority: optional
Architecture: amd64
Maintainer: PlanMeter contributors
Depends: libc6, libgcc-s1, libstdc++6, zlib1g, libicu76 | libicu74 | libicu72, libssl3t64 | libssl3, libfontconfig1, libx11-6, libxext6, libice6, libsm6, libgl1, libxi6, libxrandr2, libxrender1, libsecret-tools
Recommends: gnome-keyring
Description: PlanMeter desktop quota monitor
 Self-contained .NET and Avalonia desktop app with opt-in login startup.
CONTROL
mkdir -p "$(dirname "$output")"
dpkg-deb --root-owner-group --build "$root" "$output"
dpkg-deb --info "$output"
