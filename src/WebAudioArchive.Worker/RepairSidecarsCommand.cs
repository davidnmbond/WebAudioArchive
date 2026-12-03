using WebAudioArchive.Core.Recording;

namespace WebAudioArchive.Worker;

/// <summary>
/// <c>--repair-sidecars &lt;recorderRoot&gt; &lt;station&gt; &lt;instanceId&gt;</c>: rebuilds the sidecar of every .mp3 in the
/// station's master folder that has none and was last written at least <see cref="SidecarRepair.MinAge"/> ago (with or
/// without a .json.tmp beside it), once, then exits: 0 when every such file was repaired, 1 when any could not be or the
/// command could not run. The minimum age makes it safe on a folder a recorder or the pull is writing (data/a, data/b):
/// a file too recent is left for a later run and does not count as a failure.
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

        var result = SidecarRepair.Repair(master, args[3], args[2], SidecarRepair.MinAge, SidecarRepair.MinAge, log);
        log.LogInformation("Rebuilt {Count} sidecars under {Master}; {Failed} could not be rebuilt; {TooRecent} left as too recent",
            result.Repaired, master, result.Failed, result.TooRecent);
        return result.Failed > 0 ? 1 : 0;
    }
}
