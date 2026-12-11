# Game rig

`game_rig.py` runs the two plugins in the real game: a Magnetar dedicated server
and one headless Pulsar client joined over Direct Transport on 127.0.0.1, both
loading the plugins from this working copy as development folders. The whole run
sits in a private user and network namespace (`unshare -rn`), so netem can
shape its loopback without root. By default only UDP is shaped, which is all of
the game traffic; the Remote API the rig drives the client with is TCP and stays
unshaped (`--shape all` shapes everything).

Cases, each under `delay 40ms 20ms distribution normal loss 5%` unless noted:

| Case | Server | Client | Checks |
|---|---|---|---|
| `both` | plugin | plugin | handshake logged on both ends, joined 3 min with a live character, `Link:` lines with delivered and rebuilt > 0, profile XML written, a reconnect logs `Known server` |
| `server_only` | plugin | none | joined 2 min, the server never logs `Stabilizing the link of` |
| `baseline` | plugin | plugin | no netem, joined 2 min: the reference for the health table |
| `client_only` | none | plugin | joined 2 min, `Offering a stabilized link` but never `link stabilized` |
| `reliable` | plugin | plugin | one join per `--probe-levels` netem level, with probes: how much later reliable packets arrive than unreliable ones, both ways |
| `matrix` | plugin | per variant | one join per `--matrix-levels` level and `--matrix-variants` client setup, each from an empty profile: the game's health with and without the client plugin |

`--cases` picks them, the first four run by default.

Every case also checks that no `NetworkStabilizer` error or exception is in the
logs. The summary ends with a table of the client's `/v1/perf/health` samples
(ping, state sync packets per second and gaps, position jumps) per case.

## Running it

It is set up for `factory@sdx3`, the defaults name what that host has (each one
has an `SE2653_*` environment override at the top of the script):

- the sdx bench Pulsar `~/.se-test/se2199-pulsar` and Magnetar
  `~/.se-test/se2199-magnetar2415`, the game and server under `~/.steam`,
- the client's Remote and Direct Transport dev folders under `~/ws/se/se1`
  (registered in that Pulsar). The server loads Direct Transport from the hub,
  since a dev folder build needs a NuGet restore,
- a Magnetar config folder another run left, copied for its hub snapshot and
  the core plugin builds it pins, since the namespace has no internet: the
  newest one under `~/.se-test` or `/var/tmp/*/runs` whose builds are of this
  Magnetar version (`SE2653_MAGNETAR_SEED` names one).

Sync this working copy there and queue the run, so it doesn't overlap other jobs:

```bash
rsync -a --delete --exclude bin/ --exclude obj/ --exclude '*.user' --exclude .git/ \
    ./ factory@sdx3:ws/tmp/se2653-game/se-network-stabilizer/
ssh factory@sdx3 'cat > ~/sdx-queue/jobs/610-se2653-game.sh' <<'EOF'
# ram_gb: 10
# disk_gb: 5
# owner: se2653-game
cd ~/ws/tmp/se2653-game/se-network-stabilizer && python3 Tests/game/game_rig.py run
EOF
```

The output lands in `~/sdx-queue/logs/610-se2653-game.log`, the logs of every
client and server run, the health samples and `summary.json` in
`~/.se-test/se2653-game-results/<UTC time>/`. `--cases`, `--hold`,
`--hold-both` and `--netem` change what runs; `game_rig.py stop` stops a client
and server left behind.

Folders: `~/.se-test/se2653-game-c0` (Pulsar), `-c0-data` (client user data),
`-ds0` (Magnetar config, server data, plugin cache, world). Ports and the client
id come from the slot claimed under the name `se2653-game`, released at the end.
The world is Remote's `RemoteAPITestEarthPlanet`; the client respawns in the
Earth base's medical room.

## Testing a hub entry

`SE2653_HUB=<folder>` loads both plugins through the hub entries in
`<folder>/Plugins/*.xml` (registered as a local hub in both loaders), so the
loaders download the pinned commit from GitHub and compile it the way players
get it. The namespace has no internet, so the first run has to be
`--no-netns`: it runs on the host's network, without netem, and only the
`baseline` case makes sense there. A namespace run after that finds the builds
in the loaders' caches.

```bash
SE2653_HUB=~/ws/tmp/se2653-hub python3 Tests/game/game_rig.py run --no-netns --cases baseline
SE2653_HUB=~/ws/tmp/se2653-hub python3 Tests/game/game_rig.py run --cases both
```

## Comparing with and without the plugin

The `matrix` case joins once per netem level and client setup and prints the
health table with the join time. A setup is `off` (no client plugin, the
server plugin then does nothing), `on`, or `on` with client settings. It sends
no probes, they would add traffic to one side only. A setup listed twice is
run twice, for a second sample.

```bash
python3 Tests/game/game_rig.py run --cases matrix \
    --matrix-levels "|delay 40ms 10ms loss 5%|delay 40ms 10ms loss 20%" \
    --matrix-variants "off|on|on Jitter=Auto MaxHoldMs=50"
```

The game's ping is the round trip of its state packets, so it shows the input
lag the plugin adds or saves.

## Over Steam

Steam can't join through netem inside a namespace, so `steam_pair.sh` runs the
server on this host and the client on another host of the LAN over ssh, and
shapes the UDP between the two with netem on this host's interface (sudo, both
ways through an ifb device). The server query the game sends before joining is
left unshaped: the game sends it only once. `CASES=matrix` compares setups
like above, the default is the `reliable` case:

```bash
CASES=matrix Tests/game/steam_pair.sh "|delay 40ms 10ms loss 5%|delay 40ms 10ms loss 20%"
```

The client host needs the game, Pulsar with the Remote plugin, a Magnetar seed
and a Steam account logged in; the variables at the top of the script name
them.

### A game hosted by a player

`LOBBY=1` tests a friends game instead: `game_rig.py host` starts a Steam client
here with the client plugin, loads the world as a friends lobby and prints the
lobby id, and the other host joins it with `+connect_lobby`. The two Steam
accounts must be friends (`SE2653_HOST_MODE=PUBLIC` lists the lobby publicly
instead). `HOST_SETTINGS` sets the host's plugin options, like
`HOST_SETTINGS="Host=false"`. The host takes the machine's SE1 Steam slot
through `steam-slot.sh`, so it waits while someone plays here.

```bash
LOBBY=1 CASES=matrix Tests/game/steam_pair.sh "delay 40ms 10ms loss 20%"
```

Its log, with the host's link lines, lands in
`~/.se-test/se2653-game-results/<UTC time>-host/host.log`.
