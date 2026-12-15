using MelonLoader;

namespace SpotifyRadio.Game;

internal static class Log
{
    private static MelonLogger.Instance? _logger;

    public static void Init(MelonLogger.Instance logger) => _logger = logger;

    public static void Info(string msg) => _logger?.Msg(msg);
    public static void Warn(string msg) => _logger?.Warning(msg);
    public static void Error(string msg) => _logger?.Error(msg);

    public static void Debug(string msg)
    {
        if (Verbose) _logger?.Msg("[verbose] " + msg);
    }

    public static bool Verbose => Config.VerboseLog?.Value == true;

    /// <summary>Info normally, but only the first time; repeats go to the verbose log.</summary>
    private static readonly HashSet<string> _once = new();
    public static void InfoOnce(string key, string msg)
    {
        if (_once.Add(key)) Info(msg);
        else Debug(msg);
    }

    /// <summary>A warning only the first time this run (for a path that can run every frame); repeats are dropped.</summary>
    public static void WarnOnce(string key, string msg)
    {
        if (_once.Add(key)) Warn(msg);
    }
}
