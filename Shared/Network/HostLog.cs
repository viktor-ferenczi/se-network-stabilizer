using System;
using Shared.Logging;
using Shared.Stabilizer;

namespace Shared.Network;

// The session lines of the side that accepts the links: a dedicated server, or a
// player hosting a game for friends
public static class HostLog
{
    public static void Attach(StabilizerEngine engine, IPluginLogger log, Func<bool> enabled)
    {
        engine.SessionStarted += s =>
        {
            if (engine.IsServer && enabled())
                log.Info(
                    $"Stabilizing the link of {s.Peer}: jitter {s.Settings.Jitter}, error correction {s.Settings.Fec}, duplicates {s.Settings.Duplicate}, reliable racing {s.Settings.Reliable}"
                );
        };
        engine.ModeChanged += s =>
        {
            if (engine.IsServer && enabled())
                log.Info(
                    $"Link of {s.Peer} changed: jitter buffer {(s.JitterOn ? $"{s.PlayoutDelay:F0} ms" : "off")} (p99 {s.Delay.P99:F0} ms), "
                        + $"sending {(s.DuplicateOn ? "duplicates" : s.FecOn ? "error correction" : "plain")} (reported loss {s.RemoteLoss * 100:F1}%), "
                        + $"reliable {(s.RacingOn ? "raced" : s.ReliableWrap ? "numbered" : "plain")}"
                );
        };
        engine.SessionClosed += s =>
        {
            if (!engine.IsServer || !enabled())
                return;
            if (engine.ProbeIntervalMs > 0)
                log.Info(
                    $"Probes from {s.Peer}: {s.Probes.Describe()}. Server sends: {engine.DescribeSends(StabilizingPeer2Peer.Now)}"
                );
            var t = s.Stats;
            log.Info(
                $"Link of {s.Peer} closed. From the client: p99 {s.Delay.P99:F0} ms, loss {s.Loss.Loss * 100:F1}%, delivered {t.Delivered}, "
                    + $"rebuilt {t.Recovered}, lost {t.Lost}, late {t.Late}, duplicates {t.Duplicates}, reordered {t.OutOfOrder}. "
                    + $"To the client: loss {s.RemoteLoss * 100:F1}%, sent {t.DataSent}, parity {t.ParitySent}, copies {t.CopiesSent}. "
                    + (
                        s.ReliableWrap
                            ? $"Reliable: sent {t.ReliableSent}, raced {t.ReliableCopies}, resent {t.ResendsSent}; received {t.ReliableDelivered}, first from the race {t.ReliableRaced}, resends asked {t.ResendsAsked}{s.ReliableState()}"
                            : "Reliable: not raced"
                    )
            );
        };
    }
}
