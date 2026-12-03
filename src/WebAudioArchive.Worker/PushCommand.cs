using WebAudioArchive.Core.Sync;

namespace WebAudioArchive.Worker;

/// <summary>
/// <c>--push &lt;push-config.json&gt;</c>: copies this PC's merged hours to the peer host once, then exits (0 when no
/// problems were recorded, 1 otherwise, 2 for a usage or config error). A Windows scheduled task runs it, like
/// <c>--pull</c>, using the PC's own ssh and scp, so it runs on the host, not in a container.
/// </summary>
public static class PushCommand
{
    public static bool Requested(string[] args) => args.Length > 0 && args[0] == "--push";

    public static int Run(string[] args)
    {
        using var loggers = LoggerFactory.Create(b => b.AddSimpleConsole(o => { o.SingleLine = true; o.UseUtcTimestamp = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss 'UTC' "; }));
        var log = loggers.CreateLogger("Push");
        if (args.Length != 2)
        {
            log.LogError("Usage: --push <push-config.json>");
            return 2;
        }

        PushConfig config;
        SshRemoteStore store;
        try
        {
            config = PushConfig.Load(args[1]);
            store = new SshRemoteStore(config.Host, config.RemoteMergedMaster);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or UnauthorizedAccessException or ArgumentException)
        {
            log.LogError("Cannot use {Config}: {Error}", args[1], ex.Message);
            return 2;
        }

        var result = new MergedPush(store, config.Peer, config.MergedStationDir, TimeProvider.System, log).Run(CancellationToken.None);
        log.LogInformation("Pushed {Pushed} hours to {Peer}", result.Pushed, config.Peer);
        foreach (var p in result.Problems) log.LogWarning("{Problem}", p);
        return result.Problems.Count == 0 ? 0 : 1;
    }
}
