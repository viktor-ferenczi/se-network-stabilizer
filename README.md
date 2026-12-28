# Network Stabilizer

Space Engineers 1 plugins for players whose connection has enough bandwidth but
an unsteady latency, lost packets or packets arriving out of order.

- The **client plugin** (Pulsar) is installed by the player who has the bad
  connection.
- The **server plugin** (Magnetar) is installed on the dedicated server. It
  does nothing until a client with the plugin asks for a stabilized link, so
  players without the plugin play as before.

On a server without the server plugin the client plugin does nothing either.

The client plugin also works in multiplayer games hosted by a player. The host
needs the client plugin too: while hosting, it takes the server plugin's role
for the friends who join with the plugin.

## What it does

The game sends its state updates (positions, physics, inputs) as unreliable
packets: a lost or late packet is not sent again, and the packets can arrive in
any order. On a bad link this shows up as rubber banding and stutter. The
plugins work on these packets, in both directions, for each player separately:

- Duplicate packets are dropped and reordered packets are put back in order.
  A missing packet holds back the later ones for at most 20 ms, then the game
  gets them without it, and the missing one is dropped if it comes later. The
  game would apply such a late state packet out of order, which made the
  character jump in tests.
- An optional jitter buffer measures the P99 of the packet delay and holds
  every packet until it is that old, so the game receives them at a steady
  pace. It is off by default: the game copes with jitter itself, and in game
  tests the buffer only added lag.
- Lost packets are rebuilt from Reed-Solomon parity packets. Packets sent
  within a short window (30 ms by default) form a group, and the parity is sized
  from the loss the other end reports, so that at most 0.5% of the packets stay
  lost. Any `n` of a group's `n` data and `m` parity packets rebuild it.
- Above 50% loss, error correction stops paying off: every packet is sent 2 to
  4 times instead, the copies about 10% of the P99 delay apart.

Reliable packets (chat, block changes, world download, acknowledgements) are
resent and ordered by the transport, but on a lossy link its resend timer
backs off: at 20% loss a reliable packet can arrive seconds late, and every
packet behind it waits. Reliable racing shortens that wait:

- Both ends number their reliable packets and still send them through the
  transport.
- Each packet also travels as a copy in the unreliable stream, protected by
  the same parity or copies as the game's own unreliable packets. Packets
  larger than a datagram, up to 64 KB, are copied in fragments.
- The receiver delivers each reliable packet once and in order, from
  whichever arrives first. When a packet is still missing a FEC window after
  a later one arrived, it asks the sender for the copy again, every 60 ms; the
  fragments of a larger packet go again at most every 250 ms.

Racing is on while the measured loss is above the FEC min loss. Below that the
packets are still numbered, and a numbered packet that never arrives is sent
again, so it can't hold back the ones after it.

### Handshake

After joining a dedicated server or a friend's game, the client sends a Hello to
the host carrying its settings. Its first byte is never the first byte of a game
packet, so a host without the plugin discards it as a malformed packet. A host
with the plugin answers, and both ends start wrapping their unreliable packets.
The client never wraps anything before that answer. Reliable packets are
numbered only when both plugins support it: a 1.0.0 plugin on either end leaves
them as they are.

### Network profiles

The client remembers what it measured on each server in
`Storage/NetworkStabilizer/Profiles/<server address>.xml` and starts from that
on the next connection. A new server starts from a perfect network: no delay,
no loss, and no server plugin until the server answers.

## Configuration

Client: open the plugin's settings in Pulsar. The last section, "Hosting a
game for friends", applies only while you host a multiplayer game: it turns
stabilizing the friends who join on or off and limits what they may ask for,
like the server's config file below. It has no effect when you join a
dedicated server or a friend's game.

The other sections apply when you join. Every feature has an Auto, On and Off
setting; Auto decides from the measured network.

| Option | Default | Meaning |
|---|---|---|
| Reorder | Auto (on) | Put reordered packets back in order |
| Max hold | 20 ms | How long a missing packet holds back the later ones |
| Jitter | Off | Jitter buffer, Auto turns it on above the jitter threshold |
| Error correction | Auto | Parity packets, on above the minimum loss |
| Duplicate | Auto | Copies instead of parity, on above the duplicate loss |
| Jitter threshold | 10 ms | P99 delay variation that turns the jitter buffer on |
| Max delay | 400 ms | Upper limit of the jitter buffer's delay |
| Late margin | 10% | How much later than the P99 a packet may arrive |
| FEC min loss | 0.5% | Loss that turns error correction on |
| Target loss | 0.5% | Loss left after error correction |
| FEC window | 30 ms | Grouping time of the parity; longer saves bandwidth, adds latency |
| Max FEC overhead | 100% | Parity sent at most, relative to the game traffic |
| Duplicate loss | 50% | Loss that switches to copies |
| Max copies | 3 | Copies of each packet, the original included |
| Kalman ratio | 7.07 | Measurement to process noise ratio of the delay filter |
| Reliable racing | Auto | Unreliable copies of reliable packets up to 64 KB, on above the FEC min loss |

Changed settings apply from the next connection.

Server: `Storage/NetworkStabilizer.cfg` in the server's data folder limits what
clients may ask for: `AllowJitter`, `AllowFec`, `AllowDuplicate`,
`AllowReliable`, `MaxDelayMs`
(1000), `MaxFecOverheadPercent` (200) and `MaxCopies` (4). `Enabled` false
turns the plugin off for new links, `LogSessions` (false) logs each link's
start, mode changes and statistics.

## Queue limits

The plugin drops unreliable state after 500 ms of local waiting. It limits
playout holds to 450 ms and keeps at most 4,096 scheduled copies per peer.
Each game channel can hold up to 4,096 unread packets or 16 MiB. The same
limits apply to each peer and channel waiting for a missing reliable packet.
Originals and redundant copies share this budget. If a reliable packet the
transport delivered cannot fit, the plugin closes that peer and reports a connection failure. The 10-second
deadline on unread reliable packets applies only after both peers confirm
stabilization. A missing reliable packet may hold back later ones for up to
60 seconds. While the transport still delivers earlier packets, the wait goes on,
since the missing packet is still to come. Copies over the capacity limits are
then dropped without closing the peer, and the client stops asking for the
missing packet again after 2 seconds. The 10-second deadline starts when a held packet is released, so time spent
behind a gap doesn't count. A vanilla peer can wait through a long load or save within the
same capacity limits. Closing a peer clears its unread packets.

## Limitations

- A game hosted by a player is stabilized only if the host runs the client
  plugin too.
- The jitter buffer, when turned on, adds latency by design: up to the P99 of
  the delay plus the FEC window while parity is in use.
- A packet rebuilt from parity reaches the game only if that happens within
  the max hold, later it is dropped. In a game test at 20% loss 1174 packets
  were rebuilt in time and 904 stayed lost.
- Direct Transport sends unreliable packets over 500 bytes reliably. The
  plugin leaves those alone and stabilizes only the smaller ones, such as the
  client's input packets.
- Error correction covers random loss well. Long loss bursts need more parity
  than the default overhead allows, so only part of them can be rebuilt.
- The bandwidth needed grows with the loss: about +55% at 5% loss, +135% at
  20%, and 3x in duplicate mode. At low packet rates a FEC group holds only a
  few packets, so the parity costs more: in the game's own downlink (about 38
  state packets a second) 5% loss took about 85% extra packets.

## Tests

`dotnet run -c Release --project Tests/StabilizerTests` runs the unit tests of
the error correction, the policy and the settings, then plays 60 seconds of
game-like traffic (60 Hz uplink, 3 packets per tick downlink) over a simulated
link in several conditions, with and without the plugins, and prints PASS or
FAIL per scenario. `-- kalman` sweeps the Kalman ratio and `-- trace` prints the
delay estimates over time.

`Tests/netem/run-netem.sh [seconds]` sends the same traffic over real UDP
sockets shaped by the kernel's netem. It needs no root: it creates a private
user and network namespace and shapes its loopback interface.

Two environment variables help diagnose a link, on the client and the server
alike: `NETWORK_STABILIZER_TRACE=1` logs the loss and delay estimates of each
link's first minute, and `NETWORK_STABILIZER_PROBE_MS=100` sends a reliable
and an unreliable probe every 100 ms and logs how much later the reliable ones
arrive.

`Tests/game/game_rig.py run` starts a dedicated server and a headless client
with Direct Transport inside such a namespace, with netem on the game's UDP
traffic, and checks the handshake, the statistics, the profile and the cases
where only one side has the plugin. See `Tests/game/README.md`.

## Development

The project was made from CometWorks' server plugin template; see its
[README](https://github.com/CometWorks/server-plugin-template) for the build
setup (`Directory.Build.props.user`, deployment, development folders).

- `Shared/Stabilizer`: the protocol, free of game types, so the tests run
  without the game.
- `Shared/Network`: the `IMyPeer2Peer` wrapper and the hook that installs it.
  The hook puts the wrapper into the networking service's own `Peer2Peer`
  field (Steam, Direct Transport) or replaces the service `MyGameService`
  caches (EOS), and installs it again on every service change. It patches no
  game method.
- `ClientPlugin`, `ServerPlugin`: configuration, profiles and logging.

Report bugs as GitHub issues of this repository.
