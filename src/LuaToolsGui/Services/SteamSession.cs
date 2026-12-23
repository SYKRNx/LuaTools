namespace LuaToolsGui.Services;

/// <summary>Track a Steam session using a monotonic clock, independent of UI visibility.</summary>
internal sealed class SteamSession
{
    internal const int GraceSeconds = 30;
    internal bool SeenSteam { get; private set; }
    private long? stoppedAt;

    // A null observation means the process list could not be read. Never count
    // that interval as evidence of an exit. A restart cancels the countdown.
    internal int? Observe(bool? running, long ticks, bool installing = false)
    {
        if (running == true) SeenSteam = true;
        if (!SeenSteam || running != false || installing)
        {
            stoppedAt = null;
            return null;
        }
        stoppedAt ??= ticks;
        long elapsed = Math.Max(0, ticks - stoppedAt.Value);
        return (int)Math.Max(0, GraceSeconds - elapsed / 1000);
    }
}
