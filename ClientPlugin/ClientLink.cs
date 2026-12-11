using System;
using HarmonyLib;
using Sandbox.Engine.Multiplayer;
using Shared.Logging;
using Shared.Network;
using Shared.Stabilizer;
using VRage.GameServices;

namespace ClientPlugin;

// Follows the server the game is connected to and keeps its network profile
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

    public static void Init(IPluginLogger log)
    {
        NetworkHook.Init(false, log);
        NetworkHook.Installed += p2p =>
        {
            p2p.Engine.SessionStarted += s =>
                log.Info($"Offering a stabilized link to the server {s.Peer}");
            p2p.Engine.SessionConfirmed += s =>
                log.Info($"The server runs the Network Stabilizer, link stabilized: {Describe(s)}");
            p2p.Engine.ModeChanged += s =>
                log.Info($"Link to the server {s.Peer} changed: {Modes(s)}");
            p2p.Engine.SessionClosed += s =>
            {
                log.Info($"Link to the server {s.Peer} closed: {Describe(s)}");
                if (p2p.Engine.ProbeIntervalMs > 0)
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

        // Only dedicated servers run the server plugin, so lobby games are left alone
        var client = MyMultiplayer.Static;
        var dedicated = client != null && client.GetType() == DedicatedClientType;
        var peer = config.Enabled && dedicated ? client.ServerId : 0;
        var now = StabilizingPeer2Peer.Now;

        if (peer != server)
        {
            SaveProfile(p2p);

            server = peer;
            serverKey = null;
            NetworkProfile profile = null;
            if (peer != 0)
            {
                var address = GetServerItem(client)?.ConnectionString;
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
