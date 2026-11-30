#!/usr/bin/env bash
# Runs tests/ps/Invoke-PSChecks.ps1 with pwsh (PowerShell 7 on Linux).
# If pwsh is missing it tries "dotnet tool install --global PowerShell" (needs a
# .NET SDK and nuget.org); if that is impossible the test is skipped (exit 77).
# Set RELAY_TEST_NO_INSTALL=1 to never install anything.
set -euo pipefail
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)

skip() { echo "SKIP: $*"; exit 77; }

for d in "$HOME/.dotnet" /root/.dotnet; do
    if [[ -x $d/dotnet ]]; then
        export DOTNET_ROOT=${DOTNET_ROOT:-$d}
        export PATH=$d:$d/tools:$PATH
        break
    fi
done

if ! command -v pwsh >/dev/null; then
    [[ ${RELAY_TEST_NO_INSTALL:-0} == 1 ]] && skip "pwsh not installed (RELAY_TEST_NO_INSTALL=1)"
    command -v dotnet >/dev/null || skip "pwsh not installed and no dotnet SDK to install it with"
    echo "installing PowerShell as a dotnet global tool..."
    # 7.4.x runs on .NET 8; newer PowerShell tool packages need a newer SDK
    if ! dotnet tool install --global PowerShell --version 7.4.6 >/dev/null 2>&1 \
        && ! dotnet tool install --global PowerShell >/dev/null 2>&1; then
        skip "could not install pwsh with dotnet tool (network policy?)"
    fi
    command -v pwsh >/dev/null || skip "pwsh still not on PATH after installing"
fi

install_flag=-InstallModules
[[ ${RELAY_TEST_NO_INSTALL:-0} == 1 ]] && install_flag=
# shellcheck disable=SC2086  # empty flag must vanish
pwsh -NoLogo -NoProfile -NonInteractive -File "$HERE/ps/Invoke-PSChecks.ps1" $install_flag
