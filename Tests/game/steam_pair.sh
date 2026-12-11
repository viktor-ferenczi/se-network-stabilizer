#!/bin/bash
# Reliable vs unreliable probes over Steam (SE-2653). The server runs here, the
# Steam client on another host of the LAN (Steam can't join through netem in an
# unprivileged namespace). Netem shapes only the UDP between the two hosts, on
# this host's interface, both ways (ingress through ifb0), so it needs sudo.
#
#   Tests/game/steam_pair.sh [level|level|...]
#
# CLIENT (ssh target), CLIENT_IP, CLIENT_REPO (this repo's copy there), IFACE,
# PORT (UDP, open in the firewall) and HOLD can be set in the environment.
# FEATURES_OFF=1 turns off the client's jitter buffer, parity and copies.
# CASES=matrix compares the game's health without and with the client plugin
# instead of probing the reliable delay (CASES=reliable, the default), with the
# client setups in VARIANTS (see --matrix-variants).
# LOBBY=1 hosts a friends game here with the client plugin (`game_rig.py host`,
# options in HOST_SETTINGS) instead of a dedicated server, and the client joins
# that lobby. Both Steam accounts have to be friends.
set -u
cd "$(dirname "$0")/../.."
CLIENT=${CLIENT:-semods@192.168.1.81}
CLIENT_IP=${CLIENT_IP:-192.168.1.81}
CLIENT_REPO=${CLIENT_REPO:-ws/tmp/se2653-steam/se-network-stabilizer}
IFACE=${IFACE:-$(ip route get "$CLIENT_IP" | grep -o 'dev [^ ]*' | cut -d' ' -f2)}
PORT=${PORT:-27050}
HOLD=${HOLD:-120}
CASES=${CASES:-reliable}
VARIANTS=${VARIANTS:-off|on}
LEVELS=${1-"|delay 40ms 10ms loss 5%|delay 40ms 10ms loss 20%|delay 40ms 10ms loss 60%"}
SERVER_IP=$(ip route get "$CLIENT_IP" | grep -o 'src [^ ]*' | cut -d' ' -f2)
DS_ROOT=~/.se-test/se2653-game-ds0
LOBBY=${LOBBY:-0}
HOST_DATA=~/.se-test/se2653-game-c0-data
STOP="$DS_ROOT/stop"
[ "$LOBBY" = 1 ] && STOP="$HOST_DATA/stop"

shape() {
    sudo tc qdisc del dev "$IFACE" root 2>/dev/null
    sudo tc qdisc del dev "$IFACE" ingress 2>/dev/null
    sudo tc qdisc del dev ifb0 root 2>/dev/null
    [ -z "$1" ] && return
    sudo modprobe ifb
    sudo ip link add ifb0 type ifb 2>/dev/null
    sudo ip link set ifb0 up
    # Out: a fourth prio band with netem, only UDP to the client. The server
    # query stays out: the game asks once before joining, doesn't ask again,
    # and the join never starts when that one exchange is lost. Queries and
    # their answers (A2S) start with FF FF FF FF, on the game port.
    sudo tc qdisc add dev "$IFACE" root handle 1: prio bands 4 priomap 1 2 2 2 1 2 0 0 1 1 1 1 1 1 1 1
    sudo tc qdisc add dev "$IFACE" parent 1:4 handle 40: netem limit 100000 $1
    sudo tc filter add dev "$IFACE" parent 1: protocol ip prio 1 u32 \
        match ip protocol 17 0xff match u32 0xffffffff 0xffffffff at 28 flowid 1:2
    sudo tc filter add dev "$IFACE" parent 1: protocol ip prio 2 u32 \
        match ip dst "$CLIENT_IP"/32 match ip protocol 17 0xff flowid 1:4
    # In: UDP from the client through ifb0
    sudo tc qdisc add dev "$IFACE" handle ffff: ingress
    sudo tc filter add dev "$IFACE" parent ffff: protocol ip prio 1 u32 \
        match ip protocol 17 0xff match u32 0xffffffff 0xffffffff at 28 action ok
    sudo tc filter add dev "$IFACE" parent ffff: protocol ip prio 2 u32 \
        match ip src "$CLIENT_IP"/32 match ip protocol 17 0xff action mirred egress redirect dev ifb0
    sudo tc qdisc add dev ifb0 root netem limit 100000 $1
}
trap 'shape ""; touch "$STOP"' EXIT

rsync -a --delete --exclude bin/ --exclude obj/ --exclude '*.user' --exclude .git/ ./ "$CLIENT:$CLIENT_REPO/"
export SE2653_STEAM_MODE=1 SE2653_SERVER_PORT=$PORT SE2653_STEAM_PORT=$((PORT + 1)) SE2653_SERVE_CASES=$CASES
JOIN=SE2653_REMOTE_SERVER=$SERVER_IP:$PORT
if [ "$LOBBY" = 1 ]; then
    [[ "$CASES" == *reliable* ]] && export NETWORK_STABILIZER_PROBE_MS=100
    SE2653_PULSAR_TEMPLATE=${SE2653_PULSAR_TEMPLATE:-$HOME/.config/Pulsar} SE2653_HOST_SETTINGS=${HOST_SETTINGS:-} \
        python3 Tests/game/game_rig.py host > "$HOST_DATA.host.log" 2>&1 &
    until grep -q "Hosting lobby" "$HOST_DATA.host.log"; do
        grep -q "exited\|Missing\|Error\|did not" "$HOST_DATA.host.log" && { cat "$HOST_DATA.host.log"; exit 1; }
        sleep 5
    done
    grep "Hosting lobby" "$HOST_DATA.host.log"
    JOIN=SE2653_JOIN_LOBBY=$(grep -o "Hosting lobby [0-9]*" "$HOST_DATA.host.log" | grep -o "[0-9]*$")
else
    python3 Tests/game/game_rig.py serve > "$DS_ROOT.serve.log" 2>&1 &
    until grep -q "Serving on" "$DS_ROOT.serve.log"; do
        grep -q "exited\|Missing\|Error" "$DS_ROOT.serve.log" && { cat "$DS_ROOT.serve.log"; exit 1; }
        sleep 5
    done
    grep "Serving on" "$DS_ROOT.serve.log"
fi

IFS='|' read -ra levels <<< "$LEVELS"
for level in "${levels[@]}"; do
    echo "==== ${level:-no netem}"
    shape "$level"
    ssh -n "$CLIENT" "cd $CLIENT_REPO && SE2653_STEAM_MODE=1 $JOIN \
        SE2653_FEATURES_OFF=${FEATURES_OFF:-0} \
        SE2653_PULSAR_TEMPLATE=\$HOME/.config/Pulsar SE2653_MAGNETAR_SEED=\$HOME/.se-test/se2653-seed/magnetar \
        python3 Tests/game/game_rig.py run --cases $CASES --hold $HOLD --probe-levels '$level' --matrix-levels '$level' --matrix-variants '$VARIANTS'" 2>&1 |
        grep -E "PASS|FAIL|joined in|down:|ping_ms|^reliable|^(on|off) " | grep -v "^ *up: *$"
    shape ""
    sleep 20 # the server closes the link and logs its probes
done

touch "$STOP"
wait
if [ "$LOBBY" = 1 ]; then
    echo "==== Host side"
    log=$(grep -o "Host log: .*" "$HOST_DATA.host.log" | cut -d' ' -f3)
    grep -h "NetworkStabilizer: \(Hosting\|Stabilizing\|Link of\|Probes from\)" "$log" | sed 's/.*NetworkStabilizer: //'
    exit 0
fi
echo "==== Server side (client to server), one line per level"
grep -h "Probes from " "$DS_ROOT/data/SpaceEngineersDedicated.log" | sed 's/.*NetworkStabilizer: //'
