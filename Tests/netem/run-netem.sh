#!/usr/bin/env bash
# Runs the stabilizer's UDP harness under netem, with and without the stabilizer,
# and checks the difference. Needs no root: it makes a private user and network
# namespace and shapes its loopback interface.
#
#   Tests/netem/run-netem.sh [seconds per run] [scenario...]
#
# Prints a PASS/FAIL line per scenario, exits with the number of failures.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
seconds=${1:-60}
shift || true

dotnet build -c Release "$root/Tests/StabilizerTests" -nologo -v q >/dev/null
dll="$root/Tests/StabilizerTests/bin/Release/net10.0/StabilizerTests.dll"

declare -A netem=(
    [perfect]="delay 20ms"
    [jitter]="delay 30ms 20ms distribution normal"
    [loss5]="delay 30ms 3ms loss 5%"
    [loss20]="delay 30ms 3ms loss 20%"
    [loss60]="delay 30ms 3ms loss 60%"
    [burst]="delay 30ms 3ms loss gemodel 2% 40% 100% 0%"
    [reorder_dup]="delay 10ms reorder 25% 50% duplicate 5%"
)
order=(perfect jitter loss5 loss20 loss60 burst reorder_dup)
if [ $# -gt 0 ]; then order=("$@"); fi

results=$(mktemp)
for name in "${order[@]}"; do
    echo "== $name: netem ${netem[$name]}"
    for mode in plain stabilized; do
        # A new namespace per run, so nothing carries over between runs
        unshare -rn bash -c "
            ip link set lo up
            /usr/sbin/tc qdisc add dev lo root netem limit 100000 ${netem[$name]}
            dotnet '$dll' udp '$seconds' '$mode' '$name'
        " | tee -a "$results" | sed 's/^/  /'
    done
done

python3 "$here/evaluate.py" "$results"
