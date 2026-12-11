using System;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Shared.Logging;
using Shared.Network;
using Shared.Stabilizer;
using VRage.GameServices;

namespace ClientPlugin;

// Follows the server the game is connected to and keeps its network profile.
// While the player hosts a game for friends, the plugin takes the server's role.
internal static class ClientLink
{
    private const double SaveIntervalMs = 10_000;
    private const double LogIntervalMs = 30_000;

    // MyMultiplayerClient is internal: the client of a dedicated server
    private static readonly Type DedicatedClientType = AccessTools.TypeByName(
        "Sandbox.Engine.Multiplayer.MyMultiplayerClient"
    );
    private static readonly Func<object, MyGameServerItem> GetServerItem = obj =>
        (MyGameServerItem)AccessTools.Property(DedicatedClientType, "Server").GetValue(obj);

    private static ulong server;
    private static string serverKey;
    private static double nextSave;
    private static double nextLog;
    private static bool hosting;

    public static void Init(IPluginLogger log)
    {
        NetworkHook.Init(false, log);
        NetworkHook.Installed += p2p =>
        {
            var engine = p2p.Engine;
            HostLog.Attach(engine, log, () => Config.Current.LogStatistics);
            engine.SessionStarted += s =>
            {
                if (!engine.IsServer)
                    log.Info($"Offering a stabilized link to the server {s.Peer}");
            };
            engine.SessionConfirmed += s =>
                log.Info($"The server runs the Network Stabilizer, link stabilized: {Describe(s)}");
            engine.ModeChanged += s =>
            {
                if (!engine.IsServer)
                    log.Info($"Link to the server {s.Peer} changed: {Modes(s)}");
            };
            engine.SessionClosed += s =>
            {
                if (engine.IsServer)
                    return;
                log.Info($"Link to the server {s.Peer} closed: {Describe(s)}");
                if (engine.ProbeIntervalMs > 0)
                    log.Info(
                        $"Probes from the server: {s.Probes.Describe()}. Client sends: {p2p.Engine.DescribeSends(StabilizingPeer2Peer.Now)}"
                    );
            };
        };
    }

    public static void Update(IPluginLogger log)
    {
        NetworkHook.Update();
        var p2p = NetworkHook.Current;
        if (p2p == null)
            return;

        var config = Config.Current;
        var game = MyMultiplayer.Static;

        // Hosting a game for friends: stabilize the players who join with the plugin
        if (game is { IsServer: true })
        {
            if (!hosting)
            {
                SaveProfile(p2p);
                server = 0;
                serverKey = null;
                hosting = true;
                log.Info(
                    config.Host
                        ? $"Hosting the game {game.LobbyId}: stabilizing the friends who join with the plugin"
                        : $"Hosting the game {game.LobbyId}: stabilizing joining friends is turned off"
                );
            }
            p2p.Access(engine =>
            {
                engine.SetRole(true);
                engine.ServerPeer = 0;
                engine.Enabled = config.Host;
                engine.Limits = config.ToLimits();
            });
            return;
        }

        // A dedicated server or a friend's game: offer the host a stabilized link
        var peer = config.Enabled && game != null ? game.ServerId : 0;
        var now = StabilizingPeer2Peer.Now;

        if (peer != server || hosting)
        {
            hosting = false;
            SaveProfile(p2p);

            server = peer;
            serverKey = null;
            NetworkProfile profile = null;
            if (peer != 0)
            {
                var address =
                    game.GetType() == DedicatedClientType
                        ? GetServerItem(game)?.ConnectionString
                        : null;
                serverKey = string.IsNullOrEmpty(address) ? peer.ToString() : address;
                profile = ProfileStore.Load(serverKey);
                log.Info(
                    profile == null
                        ? $"New server {serverKey}: starting from a perfect network"
                        : $"Known server {serverKey}: starting from its profile (p99 {profile.ReceiveP99:F0} ms, loss {profile.ReceiveLoss * 100:F1}% down, {profile.SendLoss * 100:F1}% up)"
                );
            }

            // The settings apply from the next connection on: changing them under a
            // live session could leave the two ends disagreeing
            p2p.Access(engine =>
            {
                engine.SetRole(false);
                engine.Enabled = config.Enabled;
                engine.Settings = config.ToSettings();
                engine.Profile = profile;
                engine.ServerPeer = peer;
            });

            nextSave = now + SaveIntervalMs;
            nextLog = now + LogIntervalMs;
            return;
        }

        if (peer == 0)
            return;

        if (now >= nextSave)
        {
            nextSave = now + SaveIntervalMs;
            SaveProfile(p2p);
        }

        if (config.LogStatistics && now >= nextLog)
        {
            nextLog = now + LogIntervalMs;
            string line = null;
            string probes = null;
            p2p.Access(engine =>
            {
                var session = engine.GetSession(peer);
                if (session is not { Confirmed: true })
                    return;
                line = Describe(session);
                // The client is often killed, not closed: log the probes as it goes
                if (engine.ProbeIntervalMs > 0)
                    probes =
                        $"Probes from the server: {session.Probes.Describe()}. Client sends: {engine.DescribeSends(StabilizingPeer2Peer.Now)}";
            });
            if (line != null)
                log.Info($"Link: {line}");
            if (probes != null)
                log.Info(probes);
        }
    }

    public static void Dispose()
    {
        var p2p = NetworkHook.Current;
        if (p2p != null)
            SaveProfile(p2p);
    }

    // Stores what the session learned, only for servers that run the plugin
    private static void SaveProfile(StabilizingPeer2Peer p2p)
    {
        if (server == 0 || serverKey == null)
            return;

        NetworkProfile profile = null;
        p2p.Access(engine =>
        {
            var session = engine.GetSession(server);
            if (session is { Confirmed: true })
                profile = session.ToProfile();
        });

        if (profile != null)
            ProfileStore.Save(serverKey, profile);
    }

    public static string Modes(Session s) =>
        $"jitter buffer {(s.JitterOn ? $"{s.PlayoutDelay:F0} ms" : "off")} (p99 {s.Delay.P99:F0} ms), "
        + $"sending {(s.DuplicateOn ? "duplicates" : s.FecOn ? "error correction" : "plain")} (reported loss {s.RemoteLoss * 100:F1}%), "
        + $"reliable {(s.RacingOn ? "raced" : s.ReliableWrap ? "numbered" : "plain")}";

    public static string Describe(Session s)
    {
        var t = s.Stats;
        return $"down: p99 {s.Delay.P99:F0} ms, loss {s.Loss.Loss * 100:F1}%, jitter buffer {(s.JitterOn ? $"{s.PlayoutDelay:F0} ms" : "off")}, "
            + $"delivered {t.Delivered}, rebuilt {t.Recovered}, lost {t.Lost}, late {t.Late}, duplicates {t.Duplicates}, reordered {t.OutOfOrder}; "
            + $"up: loss {s.RemoteLoss * 100:F1}%, {(s.DuplicateOn ? "duplicates" : s.FecOn ? "error correction" : "plain")}, "
            + $"sent {t.DataSent}, parity {t.ParitySent}, copies {t.CopiesSent}; "
            + Reliable(s);
    }

    public static string Reliable(Session s)
    {
        var t = s.Stats;
        if (!s.ReliableWrap)
            return "reliable: not raced";
        return $"reliable: sent {t.ReliableSent}, raced {t.ReliableCopies}, resent {t.ResendsSent}; "
            + $"received {t.ReliableDelivered}, first from the race {t.ReliableRaced}, resends asked {t.ResendsAsked}{s.ReliableState()}";
    }
}
