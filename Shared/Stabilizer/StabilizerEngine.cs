using System;
using System.Collections.Generic;

namespace Shared.Stabilizer;

internal interface ITimedDelivery
{
    void Deliver(ulong peer, byte[] data, int length, int channel, bool reliable, double arrival);
}

public interface IStabilizerTransport
{
    // Sends a packet to the peer through the real transport
    void Send(ulong peer, byte[] data, int length, bool reliable, int channel);

    // Hands a game packet over to the game, the data is valid only during the call
    void Deliver(ulong peer, byte[] data, int length, int channel);
}

// Stabilizes the unreliable game traffic with the peers that run the plugin.
// Not thread safe, the caller serializes the calls.
//
// The client starts a session with the server it joined by sending a Hello. A
// server running the plugin answers with a HelloAck, then both ends wrap their
// unreliable packets. A server without the plugin drops the Hello, so the client
// never wraps anything and the game works as without the plugin.
public class StabilizerEngine
{
    private readonly Dictionary<ulong, Session> sessions = new Dictionary<ulong, Session>();
    private readonly List<ulong> closing = new List<ulong>();
    private readonly Random random = new Random();

    // The client plugin switches to the server role while the player hosts a game
    public bool IsServer { get; private set; }
    public readonly IStabilizerTransport Transport;

    // Client: the settings sent to the server. Server: unused.
    public StabilizerSettings Settings = new StabilizerSettings();

    // Server: limits applied to the clients' settings
    public ServerLimits Limits = new ServerLimits();

    public bool Enabled = true;

    // Largest game packet that can be wrapped, larger ones go out as they are
    public int MaxPayload = 1200 - Wire.Overhead;

    // Server sessions without any packet for this long are dropped
    public double IdleTimeoutMs = 60_000;

    // False while the caller hands over packets that waited in the transport for
    // an unknown time, they are left out of the delay measurement
    public bool ReceiveTimingValid = true;

    // Diagnostics: receives a line per report interval during the first 30 s of
    // each session when set
    public Action<string> Trace;

    // Diagnostics from the caller: packets read after a pause, and the longest pause
    public long StaleReads;
    public double LongestReadPause;

    // Diagnostics: sends a reliable and an unreliable probe this often when above 0
    public double ProbeIntervalMs;

    // Diagnostics: the game's own sends, counted from SendsSince
    public readonly Dictionary<(bool Reliable, int Channel), SendCounter> Sends =
        new Dictionary<(bool Reliable, int Channel), SendCounter>();
    public double SendsSince = double.NaN;

    private void CountSend(bool reliable, int channel, int length, double now)
    {
        if (double.IsNaN(SendsSince))
            SendsSince = now;
        if (!Sends.TryGetValue((reliable, channel), out var counter))
            Sends[(reliable, channel)] = counter = new SendCounter();
        counter.Packets++;
        counter.Bytes += length;
        counter.Largest = Math.Max(counter.Largest, length);
        if (length > MaxPayload + Wire.Overhead)
            counter.OverMtu++;
    }

    public string DescribeSends(double now) =>
        SendCounter.Describe(Sends, Math.Max(1, (now - SendsSince) / 1000));

    // Client: the server the game is connected to, 0 if none
    public ulong ServerPeer;

    // Client: the profile to start the next session to ServerPeer from
    public NetworkProfile Profile;

    public event Action<Session> SessionStarted;
    public event Action<Session> SessionConfirmed;
    public event Action<Session> SessionClosed;

    // The jitter buffer, error correction or duplicates of a session turned on or off
    public event Action<Session> ModeChanged;

    internal void OnModeChanged(Session session) => ModeChanged?.Invoke(session);

    public StabilizerEngine(bool isServer, IStabilizerTransport transport)
    {
        IsServer = isServer;
        Transport = transport;
    }

    public IEnumerable<Session> Sessions => sessions.Values;

    // Closes the sessions of the other role, they can't carry on in this one
    public void SetRole(bool server)
    {
        if (server == IsServer)
            return;
        IsServer = server;
        closing.AddRange(sessions.Keys);
        foreach (var peer in closing)
            Close(peer);
        closing.Clear();
    }

    public Session GetSession(ulong peer) => sessions.TryGetValue(peer, out var s) ? s : null;

    // The send time on the wire, in milliseconds of the sender's clock
    public static uint WireTime(double now) => unchecked((uint)(long)now);

    // Wraps an unreliable game packet if the peer has an active session.
    // Returns false if the caller has to send the packet as it is.
    public bool TrySend(
        ulong peer,
        byte[] data,
        int length,
        bool unreliable,
        int channel,
        double now
    )
    {
        if (ProbeIntervalMs > 0)
            CountSend(!unreliable, channel, length, now);

        if (!Enabled || length < 1)
            return false;
        if (!sessions.TryGetValue(peer, out var session) || !session.Active)
            return false;

        // Once raced, every reliable packet is numbered, or the copies of later
        // ones could overtake it
        if (!unreliable)
        {
            if (!session.ReliableWrap)
                return false;
            session.SendReliable(data, length, channel, now);
            return true;
        }

        if (length > MaxPayload || data[0] != Wire.GamePacketMagic)
            return false;

        session.SendData(data, length, channel, now);
        return true;
    }

    // A game packet arrived from the peer as it is
    public void OnGamePacket(ulong peer, double now)
    {
        if (sessions.TryGetValue(peer, out var session))
        {
            session.LastHeard = now;
            return;
        }

        if (IsServer || !Enabled || peer == 0 || peer != ServerPeer)
            return;

        // The client is connected: offer the server a session
        var nonce = (uint)random.Next() | 1u;
        var settings = Settings.Clone();
        settings.Clamp(null);
        session = new Session(this, peer, nonce, settings, now);
        session.ApplyProfile(Profile);
        sessions[peer] = session;
        session.StartHello(now);
        SessionStarted?.Invoke(session);
    }

    // A stabilizer packet (starting with Wire.Magic) arrived from the peer
    public void OnPacket(ulong peer, byte[] buffer, int length, int channel, double now)
    {
        if (length < 2)
            return;

        sessions.TryGetValue(peer, out var session);
        switch (buffer[1])
        {
            case Wire.Hello:
                if (IsServer && Enabled && length >= Wire.HelloLength && buffer[2] == Wire.Version)
                    OnHello(peer, buffer, now);
                return;

            case Wire.HelloAck:
                if (
                    session == null
                    || IsServer
                    || length < Wire.HelloAckLength
                    || buffer[2] != Wire.Version
                )
                    return;
                if (new Reader(buffer, 3).UInt() != session.Nonce || session.Confirmed)
                    return;
                session.Active = true;
                session.Confirmed = true;
                session.SetReliableWrap(
                    length > Wire.HelloAckLength
                        && (buffer[Wire.HelloAckLength] & Wire.ReliableFlag) != 0
                );
                SessionConfirmed?.Invoke(session);
                return;

            default:
                session?.OnPacket(buffer, length, channel, now);
                return;
        }
    }

    private void OnHello(ulong peer, byte[] buffer, double now)
    {
        var nonce = new Reader(buffer, 3).UInt();
        if (sessions.TryGetValue(peer, out var session) && session.Nonce == nonce)
        {
            // A repeated Hello of the same session, the HelloAck was lost or late
            session.SendHelloAck();
            return;
        }

        var settings = StabilizerSettings.Read(buffer, 7);
        settings.Clamp(Limits);

        if (session != null)
            SessionClosed?.Invoke(session);

        session = new Session(this, peer, nonce, settings, now) { Active = true, Confirmed = true };
        session.SetReliableWrap(settings.Reliable != FeatureMode.Off);
        sessions[peer] = session;
        session.SendHelloAck();
        SessionStarted?.Invoke(session);
    }

    // Reading stops longer than this only when the process freezes (for example
    // while the game loads the world), not because of the network
    public const double FreezeMs = 250;

    // The caller could not read the transport for pauseMs: whatever went missing
    // meanwhile was lost locally. Losses found in the next second are not counted
    // toward the loss rate.
    // Sends the transport refused, for the logs
    public int RefusedSends;
    public string LastRefused = "";

    public void OnSendRefused(byte[] data, int length, bool reliable)
    {
        RefusedSends++;
        var kind = length >= 2 && data[0] == Wire.Magic ? $"type {data[1]}" : "game";
        var seq =
            length >= Wire.ReliableHeader && data[0] == Wire.Magic && data[1] == Wire.Reliable
                ? $" #{new Reader(data, 2).UInt()}"
                : "";
        LastRefused = $"{(reliable ? "reliable" : "unreliable")} {kind}{seq}, {length} B";
    }

    public void OnReadPause(double pauseMs, double now)
    {
        if (pauseMs < FreezeMs)
            return;
        foreach (var session in sessions.Values)
        {
            session.IgnoreLossUntil = now + 1000;
            // The world load freeze is not the network
            session.Probes.Reset();
        }
    }

    public void Close(ulong peer)
    {
        if (!sessions.TryGetValue(peer, out var session))
            return;
        sessions.Remove(peer);
        SessionClosed?.Invoke(session);
    }

    public void Tick(double now)
    {
        foreach (var session in sessions.Values)
        {
            var stale = IsServer
                ? now - session.LastHeard > IdleTimeoutMs
                : session.Peer != ServerPeer;
            if (stale || !Enabled)
                closing.Add(session.Peer);
            else
                session.Tick(now);
        }

        foreach (var peer in closing)
            Close(peer);
        closing.Clear();
    }
}
