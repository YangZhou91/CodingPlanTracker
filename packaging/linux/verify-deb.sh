#!/usr/bin/env bash
# Run ONLY inside a fresh disposable Debian container/CI machine.
set -euo pipefail
package="$1"
[[ $# -eq 1 && -f "$package" ]]
if dpkg-query -W -f='${db:Status-Status}' planmeter 2>/dev/null | grep -Fx installed; then
    echo "Refusing to verify with an existing PlanMeter install" >&2; exit 1
fi
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y --no-install-recommends xvfb xauth fonts-dejavu-core "$package"
version="$(dpkg-deb -f "$package" Version)"
dpkg-query -W -f='${Version}\n' planmeter | grep -Fx "$version"
test -x /usr/bin/planmeter
test -f /usr/share/applications/planmeter.desktop

# Do not run the application as root or with any real user configuration.
useradd -m -s /bin/bash pmfixture
home=/home/pmfixture
runuser -u pmfixture -- mkdir -p "$home/config" "$home/cache" "$home/data" "$home/runtime"
chmod 700 "$home/runtime"
runuser -u pmfixture -- sh -c 'printf "preserve me\n" > "$1/config/synthetic-install-test.txt"' sh "$home"
test ! -e "$home/config/autostart/planmeter.desktop"
runuser -u pmfixture -- env HOME="$home" XDG_CONFIG_HOME="$home/config" XDG_CACHE_HOME="$home/cache" XDG_DATA_HOME="$home/data" XDG_RUNTIME_DIR="$home/runtime" xvfb-run -a /usr/bin/planmeter --smoke
test ! -e "$home/config/autostart/planmeter.desktop"
dpkg -r planmeter
test ! -e /usr/bin/planmeter
test ! -e /usr/share/applications/planmeter.desktop
grep -Fx 'preserve me' "$home/config/synthetic-install-test.txt"
echo "PLANMETER_DEB_OK install=ok desktop=ok startup_default_off=ok uninstall=ok userdata=preserved synthetic_only=true"
