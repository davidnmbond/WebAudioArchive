using WebAudioArchive.Core.Recording;

namespace WebAudioArchive.Worker;

/// <summary>
/// <c>--repair-sidecars &lt;recorderRoot&gt; &lt;station&gt; &lt;instanceId&gt;</c>: rebuilds the sidecar of every .mp3 in the
/// station's master folder that has none, once, then exits (0 when it finished, 1 when it could not run). For a folder
/// no recorder is starting on, where start-up recovery will not run.
/// </summary>
public static class RepairSidecarsCommand
{
    public static bool Requested(string[] args) => args.Length > 0 && args[0] == "--repair-sidecars";

    public static int Run(string[] args)
    {
        using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss 'UTC' "; }));
        var log = loggers.CreateLogger("RepairSidecars");
        if (args.Length != 4)
        {
            log.LogError("Usage: --repair-sidecars <recorderRoot> <station> <instanceId>");
            return 1;
        }

        var master = Path.Combine(args[1], args[2], "master");
        if (!Directory.Exists(master))
        {
            log.LogError("No such folder: {Master}", master);
            return 1;
        }

        var repaired = SidecarRepair.Repair(master, args[3], args[2], log);
        log.LogInformation("Rebuilt {Count} sidecars under {Master}", repaired, master);
        return 0;
    }
}
