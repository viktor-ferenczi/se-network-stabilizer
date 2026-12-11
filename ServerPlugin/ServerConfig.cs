using Shared.Config;
using Shared.Stabilizer;

namespace ServerPlugin;

// The server does nothing on its own: it stabilizes the links of the clients that
// ask for it with the client plugin, within these limits
public class ServerConfig : PluginConfig
{
    private bool allowJitter = true;
    private bool allowFec = true;
    private bool allowDuplicate = true;
    private bool allowReliable = true;
    private int maxDelayMs = 1000;
    private int maxFecOverheadPercent = 200;
    private int maxCopies = 4;
    private bool logSessions = false;

    public bool AllowJitter
    {
        get => allowJitter;
        set => SetValue(ref allowJitter, value);
    }

    public bool AllowFec
    {
        get => allowFec;
        set => SetValue(ref allowFec, value);
    }

    public bool AllowDuplicate
    {
        get => allowDuplicate;
        set => SetValue(ref allowDuplicate, value);
    }

    public bool AllowReliable
    {
        get => allowReliable;
        set => SetValue(ref allowReliable, value);
    }

    public int MaxDelayMs
    {
        get => maxDelayMs;
        set => SetValue(ref maxDelayMs, value);
    }

    public int MaxFecOverheadPercent
    {
        get => maxFecOverheadPercent;
        set => SetValue(ref maxFecOverheadPercent, value);
    }

    public int MaxCopies
    {
        get => maxCopies;
        set => SetValue(ref maxCopies, value);
    }

    public bool LogSessions
    {
        get => logSessions;
        set => SetValue(ref logSessions, value);
    }

    public ServerLimits ToLimits() =>
        new ServerLimits
        {
            AllowJitter = AllowJitter,
            AllowFec = AllowFec,
            AllowDuplicate = AllowDuplicate,
            AllowReliable = AllowReliable,
            MaxDelayMs = MaxDelayMs,
            MaxFecOverheadPercent = MaxFecOverheadPercent,
            MaxCopies = MaxCopies,
        };
}
