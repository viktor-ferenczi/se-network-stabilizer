using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Sandbox.Engine.Networking;
using Shared.Logging;
using VRage;
using VRage.GameServices;

namespace Shared.Network;

// Puts StabilizingPeer2Peer between the game and its networking service.
//
// Every MyGameService.Peer2Peer access reads the Peer2Peer of the IMyNetworking
// service that MyGameService caches. Steam and Direct Transport keep theirs in a
// field, which gets the wrapper, so the game finds it however it reaches the
// service. EOS computes its Peer2Peer, so there the cached service is replaced
// with a wrapper service instead.
//
// MyGameService clears its cache on every service change, also while a world
// loads. The game thread then doesn't call Update() for seconds, and a network
// thread reading the bare transport meanwhile would drop our packets as
// tampered ones. So a service change installs the wrapper at once, still under
// the service manager's lock that GetService waits for.
public static class NetworkHook
{
    private static readonly AccessTools.FieldRef<IMyNetworking> Cache =
        AccessTools.StaticFieldRefAccess<IMyNetworking>(
            AccessTools.Field(typeof(MyGameService), "m_networkingCache")
        );

    private static readonly object sync = new object();
    private static bool isServer;
    private static IPluginLogger log;

    public static StabilizingPeer2Peer Current { get; private set; }

    public static event Action<StabilizingPeer2Peer> Installed;

    public static void Init(bool server, IPluginLogger logger)
    {
        isServer = server;
        log = logger;

        // MyGameService clears its cache in its own OnChanged handler, ours has to run after it
        RuntimeHelpers.RunClassConstructor(typeof(MyGameService).TypeHandle);
        MyServiceManager.Instance.OnChanged += OnServiceChanged;
    }

    private static void OnServiceChanged(object service)
    {
        try
        {
            Install(MyServiceManager.Instance.GetService<IMyNetworking>());
        }
        catch (Exception e)
        {
            log?.Error(e, "Could not install the stabilizer after a service change");
        }
    }

    public static void Update() => Install(Cache());

    private static void Install(IMyNetworking networking)
    {
        lock (sync)
        {
            if (networking == null || networking is Networking)
                return;

            var inner = networking.Peer2Peer;
            if (inner == null || inner is StabilizingPeer2Peer)
                return;

            // The same transport behind a new service entry keeps its sessions
            if (Current == null || Current.Inner != inner)
            {
                Current = new StabilizingPeer2Peer(inner, isServer);
                log?.Info(
                    $"Stabilizing the {networking.ServiceName} peer-to-peer transport ({inner.GetType().Name})"
                );
                Installed?.Invoke(Current);
            }

            if (!ReplaceField(networking, inner, Current))
                Cache() = new Networking(networking, Current);
        }
    }

    // Puts the wrapper into the service's own field that holds the transport
    private static bool ReplaceField(object networking, IMyPeer2Peer inner, IMyPeer2Peer wrapper)
    {
        for (var type = networking.GetType(); type != null; type = type.BaseType)
        {
            foreach (
                var field in type.GetFields(
                    BindingFlags.Instance
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
            )
            {
                if (field.FieldType != typeof(IMyPeer2Peer))
                    continue;
                if (!ReferenceEquals(field.GetValue(networking), inner))
                    continue;
                field.SetValue(networking, wrapper);
                return ReferenceEquals(((IMyNetworking)networking).Peer2Peer, wrapper);
            }
        }
        return false;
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
