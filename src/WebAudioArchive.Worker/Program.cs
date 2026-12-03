using WebAudioArchive.Core.Config;
using WebAudioArchive.Core.Recording;
using WebAudioArchive.Worker;
using WebAudioArchive.Worker.Consolidation;

static string Setting(IConfiguration c, string name, string fallback) => c[name] ?? Environment.GetEnvironmentVariable(name) ?? fallback;

// --pull: copies a remote recorder's closed segments into this PC's data folder once (see PullCommand), then exits.
if (PullCommand.Requested(args)) return PullCommand.Run(args);

// --push: copies this PC's merged hours to the peer host once (see PushCommand), then exits.
if (PushCommand.Requested(args)) return PushCommand.Run(args);

// --repair-sidecars: rebuilds sidecars that were never written in an idle recorder folder (see RepairSidecarsCommand), then exits.
if (RepairSidecarsCommand.Requested(args)) return RepairSidecarsCommand.Run(args);

if (args.Contains("--healthcheck"))
{
    var port = Environment.GetEnvironmentVariable("WAA_PORT") ?? "8080";
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var response = await http.GetAsync($"http://127.0.0.1:{port}/healthz");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);

// The consolidator (issue #104) is this image started with --consolidate: it never builds the recorder.
if (ConsolidatorHost.Requested(args)) return await ConsolidatorHost.RunAsync(builder);

var configPath = Setting(builder.Configuration, "WAA_CONFIG", "/config/stations.json");
var dataRoot = Setting(builder.Configuration, "WAA_DATA", "/data");
var instanceId = Setting(builder.Configuration, "WAA_INSTANCE_ID", Environment.MachineName);

IReadOnlyList<StationConfig> stations;
try
{
    stations = StationConfigLoader.Load(configPath);
}
catch (ConfigException ex)
{
    foreach (var e in ex.Errors) Console.Error.WriteLine("config error: " + e);
    return 2;
}

var probeErrors = DataRootProbe.Check(dataRoot, stations.Where(s => s.Enabled).Select(s => s.Id));
if (probeErrors.Count > 0)
{
    foreach (var e in probeErrors) Console.Error.WriteLine("data error: " + e);
    return 3;
}

if (builder.Configuration["urls"] is null && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
    builder.WebHost.UseUrls($"http://+:{Setting(builder.Configuration, "WAA_PORT", "8080")}");

var clock = new SystemClock();
var runtimes = stations.Select(s => new StationRuntime(
    s,
    new StationHealth(),
    new MasterRecorder(dataRoot, s.Id, instanceId, clock, LoggerFactory.Create(l => l.AddConsole()).CreateLogger<MasterRecorder>()))).ToList();

builder.Services.AddSingleton<IClock>(clock);
builder.Services.AddSingleton(new StationRegistry(instanceId, runtimes));
builder.Services.AddHostedService<StationRecorderService>();
builder.Services.AddHostedService<CoverageRefreshService>();

var app = builder.Build();

app.MapGet("/healthz", (StationRegistry registry) =>
{
    var now = DateTimeOffset.UtcNow;
    var uptime = now - registry.StartedUtc;
    var unhealthy = false;
    var stationReports = registry.Stations.Select(s =>
    {
        var lastByte = s.Health.LastByteUtc;
        var lastFrame = s.Health.LastFrameWrittenUtc;
        var silent = HealthRules.IsUnhealthy(s.Config.Enabled, uptime, lastFrame, now);
        if (silent) unhealthy = true;
        var coverage = s.Coverage.Latest;
        return new
        {
            id = s.Config.Id,
            enabled = s.Config.Enabled,
            connected = s.Health.Connected,
            lastByteUtc = lastByte,
            secondsSinceLastByte = lastByte is null ? (double?)null : Math.Round((now - lastByte.Value).TotalSeconds, 1),
            lastFrameWrittenUtc = lastFrame,
            secondsSinceLastFrameWritten = lastFrame is null ? (double?)null : Math.Round((now - lastFrame.Value).TotalSeconds, 1),
            lastError = s.Health.LastError?.Message,
            lastErrorUtc = s.Health.LastError?.Utc,
            reconnects = s.Health.Reconnects,
            currentSegmentStartUtc = s.Recorder.CurrentSegmentStartUtc,
            coverage24h = coverage?.Fraction24h,
            coverage30d = coverage?.Fraction30d,
            coverageComputedUtc = coverage?.ComputedUtc,
        };
    }).ToList();

    var body = new { instance = registry.InstanceId, uptimeSeconds = Math.Round(uptime.TotalSeconds), stations = stationReports };
    return Results.Json(body, statusCode: unhealthy ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status200OK);
});

app.Run();
return 0;

public partial class Program;
