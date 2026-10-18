using WebAudioArchive.Web.Clips;

namespace WebAudioArchive.Web;

/// <summary>A public type in this assembly, for WebApplicationFactory in the tests.</summary>
public sealed class WebEntryPoint;

/// <summary>
/// Reads the segment catalog once at start-up, in the background, so the first page does not wait for it. On a slow share
/// (Docker Desktop on Windows) reading every sidecar takes seconds; after that the catalog only reads new ones.
/// </summary>
public sealed class CatalogWarmup(SegmentCatalog catalog, ILogger<CatalogWarmup> log) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.Run(() =>
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var count = catalog.All().Sum(r => r.Segments.Count);
            log.LogInformation("Read {Count} segments at start-up in {Ms} ms", count, started.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not read the segments at start-up: {Error}", ex.Message);
        }
    }, stoppingToken);
}

/// <summary>Cache housekeeping at start-up and then once a day.</summary>
public sealed class CacheHousekeeper(WebSettings settings, TimeProvider time, ILogger<CacheHousekeeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
        do
        {
            try
            {
                ClipCache.Housekeep(settings.CacheDir, time.GetUtcNow(), settings.CacheMaxAge, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogError(ex, "Cache housekeeping failed in {Cache}", settings.CacheDir);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>The JSON returned by GET /api/clip. All times are UTC.</summary>
public static class ClipJson
{
    public static object From(PreparedClip c)
    {
        var clock = c.Clock();
        return new
        {
        id = c.File.Id,
        url = c.Url,
        downloadUrl = c.DownloadUrl,
        downloadName = c.File.DownloadName,
        station = c.Station,
        recorder = c.Plan.Recorder,
        requestedFrom = c.Plan.RequestedFrom.UtcDateTime,
        requestedTo = c.Plan.RequestedTo.UtcDateTime,
        windowFrom = c.Plan.WindowFrom.UtcDateTime,
        windowTo = c.Plan.WindowTo.UtcDateTime,
        from = c.Plan.StartUtc.UtcDateTime,
        to = c.Plan.EndUtc.UtcDateTime,
        seconds = Math.Round(c.File.Seconds, 3),
        bytes = c.File.Bytes,
        warnings = c.Plan.Warnings,
        notes = c.Plan.Notes,
        coverageSeconds = c.Plan.CoverageSeconds.ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 1)),
        pieces = c.Plan.Pieces.Select(p => new
        {
            segmentStartUtc = p.Segment.StartUtc.UtcDateTime,
            open = p.Segment.IsOpen,
            startByte = p.StartByte,
            endByte = p.EndByte,
            fromUtc = p.StartUtc.UtcDateTime,
            toUtc = p.EndUtc.UtcDateTime,
        }),

        // Added for the player's markers: each gap and restart inside the window, with where it falls in the clip.
        gaps = c.Gaps().Select(g => new
        {
            fromUtc = g.StartUtc.UtcDateTime,
            toUtc = g.EndUtc.UtcDateTime,
            seconds = Math.Round(g.Seconds, 3),
            reason = g.Reason,
            clipSeconds = Math.Round(clock.ToClip(g.StartUtc).TotalSeconds, 3),
        }),
        restarts = c.Restarts().Select(r => new
        {
            atUtc = r.AtUtc.UtcDateTime,
            endedBy = r.EndedBy,
            clipSeconds = Math.Round(clock.ToClip(r.AtUtc).TotalSeconds, 3),
        }),
        };
    }
}
