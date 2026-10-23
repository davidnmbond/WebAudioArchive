using WebAudioArchive.Core.Sync;

namespace WebAudioArchive.Worker;

/// <summary>
/// <c>--pull &lt;sync-config.json&gt;</c>: copies a remote recorder's new closed segments into this PC's data folder once,
/// then exits (0 when everything was copied, 1 when anything was refused or the run stopped). A Windows scheduled task
/// runs it every 5 minutes on the PC; it uses the PC's own ssh and scp, so it runs on the host, not in a container.
/// </summary>
public static class PullCommand
{
    public static bool Requested(string[] args) => args.Length > 0 && args[0] == "--pull";

    public static int Run(string[] args)
    {
        using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss 'UTC' "; }));
        var log = loggers.CreateLogger("Pull");
        if (args.Length != 2)
        {
            log.LogError("Usage: --pull <sync-config.json>");
            return 2;
        }

        PullConfig config;
        try
        {
            config = PullConfig.Load(args[1]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            log.LogError("Cannot read {Config}: {Error}", args[1], ex.Message);
            return 2;
        }

        var pull = new SegmentPull(new SshRemoteFiles(config.Host, config.RemoteMaster), config.StationDir, config.CutoverUtc, TimeProvider.System, log);
        var result = pull.Run();
        log.LogInformation("Copied {Copied} segments; caught up to {CaughtUp:u}", result.Copied, result.CaughtUpToUtc);
        foreach (var p in result.Problems) log.LogWarning("{Problem}", p);
        return result.Problems.Count == 0 ? 0 : 1;
    }
}
