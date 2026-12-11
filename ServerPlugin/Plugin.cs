using System;
using System.IO;
using System.Threading;
using HarmonyLib;
using Shared.Config;
using Shared.Logging;
using Shared.Network;
using Shared.Patches;
using Shared.Plugin;
using VRage.FileSystem;
using VRage.Game;
using VRage.Plugins;
// Define assembly version when compiled by Magnetar
#if !LOCAL_BUILD
using System.Reflection;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

#endif

namespace ServerPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin, ICommonPlugin
{
    public const string Name = "NetworkStabilizer";
    public static Plugin Instance { get; private set; }

    public long Tick { get; private set; }
    private static bool failed;

    public IPluginLogger Log => Logger;
    private static readonly IPluginLogger Logger = new PluginLogger(Name);

    public IPluginConfig Config => config?.Data;
    private PersistentConfig<ServerConfig> config;
    private static readonly string ConfigFileName = $"{Name}.cfg";

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining
    )]
    public void Init(object gameInstance)
    {
#if DEBUG
        // Allow the debugger some time to connect once the plugin assembly is loaded
        Thread.Sleep(100);
#endif

        Instance = this;

        Log.Info("Loading");

        var configPath = Path.Combine(MyFileSystem.UserDataPath, "Storage", ConfigFileName);
        config = PersistentConfig<ServerConfig>.Load(Log, configPath);

        var gameVersion = MyFinalBuildConstants.APP_VERSION_STRING.ToString();
        Common.SetPlugin(this, gameVersion, MyFileSystem.UserDataPath);

        if (!PatchHelpers.HarmonyPatchAll(Log, new Harmony(Name)))
        {
            failed = true;
            return;
        }

        NetworkHook.Init(true, Log);
        NetworkHook.Installed += OnInstalled;

        Log.Debug("Successfully loaded");
    }

    public void Dispose()
    {
        try
        {
            NetworkHook.Installed -= OnInstalled;
        }
        catch (Exception ex)
        {
            Log.Critical(ex, "Dispose failed");
        }

        Instance = null;
    }

    public void Update()
    {
        if (failed)
            return;

#if DEBUG
        CustomUpdate();
        Tick++;
#else
        try
        {
            CustomUpdate();
            Tick++;
        }
        catch (Exception e)
        {
            Log.Critical(e, "Update failed");
            failed = true;
        }
#endif
    }

    private void CustomUpdate()
    {
        NetworkHook.Update();

        // Config changes apply to the sessions started after them
        var data = config.Data;
        NetworkHook.Current?.Access(engine =>
        {
            engine.Enabled = data.Enabled;
            engine.Limits = data.ToLimits();
        });
    }

    private void OnInstalled(StabilizingPeer2Peer p2p)
    {
        var engine = p2p.Engine;
        engine.SessionStarted += s =>
        {
            if (config.Data.LogSessions)
                Log.Info(
                    $"Stabilizing the link of {s.Peer}: jitter {s.Settings.Jitter}, error correction {s.Settings.Fec}, duplicates {s.Settings.Duplicate}, reliable racing {s.Settings.Reliable}"
                );
        };
        engine.ModeChanged += s =>
        {
            if (config.Data.LogSessions)
                Log.Info(
                    $"Link of {s.Peer} changed: jitter buffer {(s.JitterOn ? $"{s.PlayoutDelay:F0} ms" : "off")} (p99 {s.Delay.P99:F0} ms), "
                        + $"sending {(s.DuplicateOn ? "duplicates" : s.FecOn ? "error correction" : "plain")} (reported loss {s.RemoteLoss * 100:F1}%), "
                        + $"reliable {(s.RacingOn ? "raced" : s.ReliableWrap ? "numbered" : "plain")}"
                );
        };
        engine.SessionClosed += s =>
        {
            if (!config.Data.LogSessions)
                return;
            if (engine.ProbeIntervalMs > 0)
                Log.Info(
                    $"Probes from {s.Peer}: {s.Probes.Describe()}. Server sends: {engine.DescribeSends(StabilizingPeer2Peer.Now)}"
                );
            var t = s.Stats;
            Log.Info(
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
