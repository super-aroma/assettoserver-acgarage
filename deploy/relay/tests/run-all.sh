#!/usr/bin/env bash
# Runs every test of deploy/relay. Exit code 0 = nothing failed (skips are allowed).
#
#   tests/run-all.sh            # everything
#   RELAY_TEST_NO_INSTALL=1 tests/run-all.sh   # never download pwsh / PowerShell modules
#
# Suites:
#   lint         shellcheck on all bash scripts (needs shellcheck)
#   dry-run      setup-relay.sh --dry-run: generated files, keys, idempotency, validation
#   netns-e2e    real iptables rules in network namespaces (needs root / CAP_NET_ADMIN)
#   powershell   parser, 5.1 compatibility (PSScriptAnalyzer), Pester (needs pwsh)
set -uo pipefail
HERE=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
RELAY=$(cd "$HERE/.." && pwd)

declare -a NAMES=() RESULTS=()
record() { NAMES+=("$1"); RESULTS+=("$2"); }

run_suite() {  # run_suite NAME command...
    local name=$1 rc
    shift
    echo
    echo "################ $name"
    "$@"
    rc=$?
    case $rc in
        0) record "$name" PASS ;;
        77) record "$name" SKIP ;;
        *) record "$name" "FAIL (exit $rc)" ;;
    esac
}

# shellcheck disable=SC2317  # called indirectly via run_suite
shellcheck_all() {
    command -v shellcheck >/dev/null || { echo "SKIP: shellcheck not installed (apt-get install shellcheck)"; return 77; }
    local f rc=0
    for f in "$RELAY"/vps/*.sh "$RELAY"/tests/*.sh; do
        if shellcheck -x "$f"; then echo "  ok   - $f"; else echo "  FAIL - $f"; rc=1; fi
    done
    return "$rc"
}

run_suite lint shellcheck_all
run_suite dry-run bash "$HERE/test-setup-dryrun.sh"
run_suite netns-e2e bash "$HERE/test-netns-e2e.sh"
run_suite powershell bash "$HERE/test-powershell.sh"

echo
echo "################ summary"
fail=0
for i in "${!NAMES[@]}"; do
    printf '  %-12s %s\n' "${NAMES[$i]}" "${RESULTS[$i]}"
    [[ ${RESULTS[$i]} == FAIL* ]] && fail=1
done
exit $fail
