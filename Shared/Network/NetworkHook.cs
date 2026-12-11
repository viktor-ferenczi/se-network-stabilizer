using System;
using HarmonyLib;
using Sandbox.Engine.Networking;
using Shared.Logging;
using VRage.GameServices;

namespace Shared.Network;

// Puts StabilizingPeer2Peer between the game and its networking service.
//
// MyGameService caches the IMyNetworking service in a static field and every
// MyGameService.Peer2Peer access goes through that cache, so replacing the cached
// service with a wrapper redirects all game traffic without patching any method.
// The cache is cleared when the service changes (for example when Direct
// Transport registers its own), so Update() checks it on every frame.
public static class NetworkHook
{
    private static readonly AccessTools.FieldRef<IMyNetworking> Cache =
        AccessTools.StaticFieldRefAccess<IMyNetworking>(
            AccessTools.Field(typeof(MyGameService), "m_networkingCache")
        );

    private static bool isServer;
    private static IPluginLogger log;

    public static StabilizingPeer2Peer Current { get; private set; }

    public static event Action<StabilizingPeer2Peer> Installed;

    public static void Init(bool server, IPluginLogger logger)
    {
        isServer = server;
        log = logger;
    }

    public static void Update()
    {
        var networking = Cache();
        if (networking == null || networking is Networking)
            return;

        var inner = networking.Peer2Peer;
        if (inner == null)
            return;

        // The same transport behind a new cache entry keeps its sessions
        if (Current == null || Current.Inner != inner)
        {
            Current = new StabilizingPeer2Peer(inner, isServer);
            log?.Info(
                $"Stabilizing the {networking.ServiceName} peer-to-peer transport ({inner.GetType().Name})"
            );
            Installed?.Invoke(Current);
        }

        Cache() = new Networking(networking, Current);
    }

    private class Networking : IMyNetworking
    {
        private readonly IMyNetworking inner;

        public Networking(IMyNetworking inner, IMyPeer2Peer peer2Peer)
        {
            this.inner = inner;
            Peer2Peer = peer2Peer;
        }

        public IMyPeer2Peer Peer2Peer { get; }
        public string ServiceName => inner.ServiceName;
        public IMyNetworkingChat Chat => inner.Chat;
        public IMyNetworkingInvite Invite => inner.Invite;
        public string ProductName => inner.ProductName;
    }
}
