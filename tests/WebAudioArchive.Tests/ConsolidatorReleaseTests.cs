using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using WebAudioArchive.Core.Consolidation;
using WebAudioArchive.Core.Recording;
using WebAudioArchive.Core.Sync;
using WebAudioArchive.Tests.Support;
using WebAudioArchive.Worker.Consolidation;

namespace WebAudioArchive.Tests;

/// <summary>
/// Plan 6 phase 1: the consolidator merges at most a set number of hours per pass, pauses merging in release mode while
/// too many merged hours have no push receipt, and in release mode deletes a held original only once every merged hour
/// holding its frames has a receipt matching that hour's current checksum.
/// </summary>
public sealed class ConsolidatorReleaseTests : IDisposable
{
    const string Peer = "second-host";
    readonly string _root = Path.Combine(Path.GetTempPath(), "waa-release-" + Guid.NewGuid().ToString("N"));
    static readonly DateTimeOffset Epoch = new(2026, 10, 15, 9, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset T0 = new(2026, 10, 15, 10, 0, 0, TimeSpan.Zero);
    static readonly DateTimeOffset Now = new(2026, 10, 17, 12, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan SegmentLength = TimeSpan.FromMinutes(1);

    /// <summary>A minute at 09:59, 10:00 and 11:00: merged hours 09:00, 10:00 and 11:00, and six originals held against them.</summary>
    static readonly DateTimeOffset[] ThreeHours = [T0 - SegmentLength, T0, T0.AddHours(1)];

    /// <summary>A minute at 10:00, 11:00, 12:00 and 13:00: four eligible hours.</summary>
    static readonly DateTimeOffset[] FourHours = [T0, T0.AddHours(1), T0.AddHours(2), T0.AddHours(3)];

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    string Root(string id) => Path.Combine(_root, id);

    string MergedRoot => Path.Combine(_root, "merged");

    string MergedStationDir => Path.Combine(MergedRoot, "burst");

    string DeletionsLog => Path.Combine(MergedStationDir, "deletions.jsonl");

    string MergedMp3(DateTimeOffset hour) => Path.Combine(MergedStationDir, "master", "2026", "10-15", hour.ToString("HHmmss") + ".mp3");

    string MasterMp3(string id, DateTimeOffset start) => Path.Combine(Root(id), "burst", "master", "2026", "10-15", start.ToString("HHmmss") + ".mp3");

    string HeldMp3(string id, DateTimeOffset start) => Path.Combine(Root(id), "burst", "held", "2026", "10-15", start.ToString("HHmmss") + ".mp3");

    HeldRecord? Record(string id, DateTimeOffset start) => Holding.ReadRecord(Holding.RecordPath(HeldMp3(id, start)));

    static DateTimeOffset Hour(DateTimeOffset t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, TimeSpan.Zero);

    void Recordings(DateTimeOffset[] starts)
    {
        Directory.CreateDirectory(MergedRoot);
        foreach (var id in new[] { "a", "b" })
            foreach (var start in starts)
                SegmentFiles.Live(Root(id), "burst", Epoch, start, start + SegmentLength);
    }

    /// <summary>The merged hour's current merge.sha256, from its sidecar.</summary>
    string MergedSha(DateTimeOffset hour) => SegmentMetaStore.Read(Path.ChangeExtension(MergedMp3(hour), ".json"))!.Merge!.Sha256;

    /// <summary>A receipt for the hour, carrying its real checksum unless <paramref name="sha256"/> says otherwise.</summary>
    void Pushed(DateTimeOffset hour, string? sha256 = null) =>
        PushReceipts.Write(MergedStationDir, new PushReceipt(hour, Peer, "/remote/" + hour.ToString("HHmmss") + ".mp3",
            sha256 ?? MergedSha(hour), new FileInfo(MergedMp3(hour)).Length, Now));

    sealed class TestConsolidator(Dictionary<string, string?> settings, IClock clock) : IAsyncDisposable
    {
        WebApplication? _app;

        public async Task<(HttpClient Client, ConsolidatorService Service)> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Configuration.AddInMemoryCollection(settings);
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(clock);
            var (app, exitCode) = ConsolidatorHost.Build(builder);
            Assert.True(app is not null, $"the consolidator did not build (exit code {exitCode})");
            _app = app;
            await app.StartAsync();
            var service = app.Services.GetRequiredService<ConsolidatorService>();
            await service.FirstRun.WaitAsync(TimeSpan.FromSeconds(60));
            return (app.GetTestClient(), service);
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null) await _app.DisposeAsync();
        }
    }

    /// <summary>The consolidator with no analysis to wait for and a hold period of 0, so a held original is rechecked in the pass that holds it.</summary>
    TestConsolidator Host(string mode, int maxHoursPerPass = 0, int maxUnpushedHours = 12) => new(new()
    {
        ["WAA_STATION"] = "burst",
        ["WAA_SOURCES"] = $"a={Root("a")},b={Root("b")}",
        ["WAA_MERGED"] = MergedRoot,
        ["WAA_ANALYSIS"] = "",
        ["WAA_CONSOLIDATE_MODE"] = mode,
        ["WAA_HOLD_DAYS"] = "0",
        ["WAA_MAX_HOURS_PER_PASS"] = maxHoursPerPass.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["WAA_MAX_UNPUSHED_HOURS"] = maxUnpushedHours.ToString(System.Globalization.CultureInfo.InvariantCulture),
    }, new ManualClock(Now));

    static async Task<JsonElement> Healthz(HttpClient client)
    {
        var response = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    void AssertNothingDeleted(DateTimeOffset[] starts)
    {
        Assert.False(File.Exists(DeletionsLog), "nothing was deleted, so nothing was logged");
        foreach (var id in new[] { "a", "b" })
            foreach (var start in starts)
                Assert.True(File.Exists(HeldMp3(id, start)) || File.Exists(MasterMp3(id, start)), $"{id} {start:HHmm} still exists");
    }

    [Fact]
    public async Task With_a_cap_of_2_a_pass_merges_the_two_oldest_hours_only()
    {
        Recordings(FourHours);
        await using var host = Host("merge", maxHoursPerPass: 2);
        var (_, service) = await host.StartAsync();

        Assert.True(File.Exists(MergedMp3(FourHours[0])));
        Assert.True(File.Exists(MergedMp3(FourHours[1])));
        Assert.False(File.Exists(MergedMp3(FourHours[2])), "the cap stops the pass after two new hours");
        Assert.False(File.Exists(MergedMp3(FourHours[3])));

        await service.RunOnceAsync(CancellationToken.None);
        Assert.True(File.Exists(MergedMp3(FourHours[2])), "the next pass carries on from where the cap stopped");
        Assert.True(File.Exists(MergedMp3(FourHours[3])));
    }

    [Fact]
    public async Task In_release_mode_an_original_is_deleted_in_the_pass_after_its_hours_are_pushed()
    {
        Recordings(ThreeHours);
        await using var host = Host("release");
        var (client, service) = await host.StartAsync();

        // Pass 1 merged, held and (hold period 0) rechecked everything; with no receipt nothing is deleted.
        Assert.Equal("ready", Record("a", T0)!.Status);
        AssertNothingDeleted(ThreeHours);
        Assert.Equal(3, (await Healthz(client)).GetProperty("unpushedHours").GetInt32());

        // The receipts carry the checksum in upper case: the comparison ignores case.
        foreach (var start in ThreeHours) Pushed(Hour(start), MergedSha(Hour(start)).ToUpperInvariant());
        await service.RunOnceAsync(CancellationToken.None);

        foreach (var id in new[] { "a", "b" })
            foreach (var start in ThreeHours)
            {
                Assert.False(File.Exists(HeldMp3(id, start)), $"{id} {start:HHmm} is deleted");
                Assert.Equal(Holding.Deleted, Record(id, start)!.Status);
                Assert.True(File.Exists(Path.ChangeExtension(HeldMp3(id, start), ".json")), "the original's sidecar stays");
            }

        Assert.Equal("auto: merged copy verified on " + Peer, Record("a", T0)!.ConfirmedBy);
        var lines = File.ReadAllLines(DeletionsLog).Where(l => l.Length > 0).ToList();
        Assert.Equal(6, lines.Count);
        Assert.All(lines, l => Assert.Contains("\"auto: merged copy verified on " + Peer + "\"", l));
        foreach (var start in ThreeHours) Assert.True(File.Exists(MergedMp3(Hour(start))), "merged hours are never deleted");
        Assert.Equal(0, (await Healthz(client)).GetProperty("unpushedHours").GetInt32());
    }

    [Fact]
    public async Task A_receipt_for_an_older_sha256_does_not_release()
    {
        Recordings(ThreeHours);
        await using var host = Host("release");
        var (client, service) = await host.StartAsync();

        // The receipts are for an earlier merge of these hours, pushed before they were merged again.
        var older = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("an earlier merge")));
        foreach (var start in ThreeHours) Pushed(Hour(start), older);
        await service.RunOnceAsync(CancellationToken.None);

        AssertNothingDeleted(ThreeHours);
        foreach (var id in new[] { "a", "b" })
            foreach (var start in ThreeHours)
                Assert.Equal("ready", Record(id, start)!.Status);
        Assert.Equal(3, (await Healthz(client)).GetProperty("unpushedHours").GetInt32());

        // Control: once the current checksum is pushed, the same originals are released.
        foreach (var start in ThreeHours) Pushed(Hour(start));
        await service.RunOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(HeldMp3("a", T0)));
        Assert.Equal(Holding.Deleted, Record("a", T0)!.Status);
    }

    [Fact]
    public async Task An_original_is_kept_until_every_merged_hour_holding_its_frames_is_pushed()
    {
        Recordings(ThreeHours);
        await using var host = Host("release");
        var (_, service) = await host.StartAsync();

        // 09:00 is not pushed. The 11:00 originals are held against 10:00 and 11:00 only; the 09:59 and 10:00 ones need 09:00 too.
        Pushed(T0);
        Pushed(T0.AddHours(1));
        await service.RunOnceAsync(CancellationToken.None);

        foreach (var id in new[] { "a", "b" })
        {
            Assert.Equal(Holding.Deleted, Record(id, ThreeHours[2])!.Status);
            Assert.True(File.Exists(HeldMp3(id, ThreeHours[0])), $"{id} 09:59 waits for 09:00");
            Assert.Equal("ready", Record(id, ThreeHours[0])!.Status);
            Assert.True(File.Exists(HeldMp3(id, T0)), $"{id} 10:00 waits for 09:00");
            Assert.Equal("ready", Record(id, T0)!.Status);
        }
    }

    [Fact]
    public async Task Merging_pauses_when_unpushed_hours_reach_the_limit()
    {
        Recordings(FourHours);
        await using var host = Host("release", maxUnpushedHours: 2);
        var (client, service) = await host.StartAsync();

        Assert.True(File.Exists(MergedMp3(FourHours[0])));
        Assert.True(File.Exists(MergedMp3(FourHours[1])));
        Assert.False(File.Exists(MergedMp3(FourHours[2])), "two unpushed hours pause merging");
        Assert.False(File.Exists(MergedMp3(FourHours[3])));
        AssertNothingDeleted(FourHours);
        Assert.Equal(2, (await Healthz(client)).GetProperty("unpushedHours").GetInt32());

        // Still paused on the next pass while the second host is out of reach.
        await service.RunOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(MergedMp3(FourHours[2])));
        AssertNothingDeleted(FourHours);

        // Once both are pushed, merging resumes.
        Pushed(FourHours[0]);
        Pushed(FourHours[1]);
        await service.RunOnceAsync(CancellationToken.None);
        Assert.True(File.Exists(MergedMp3(FourHours[2])));
        Assert.True(File.Exists(MergedMp3(FourHours[3])));
        Assert.Equal(2, (await Healthz(client)).GetProperty("unpushedHours").GetInt32());
    }

    [Fact]
    public async Task Merge_mode_never_deletes()
    {
        Recordings(ThreeHours);
        await using var host = Host("merge");
        var (_, service) = await host.StartAsync();

        foreach (var start in ThreeHours) Pushed(Hour(start));
        await service.RunOnceAsync(CancellationToken.None);

        Assert.False(File.Exists(DeletionsLog));
        foreach (var id in new[] { "a", "b" })
        {
            Assert.False(Directory.Exists(Path.Combine(Root(id), "burst", "held")));
            foreach (var start in ThreeHours) Assert.True(File.Exists(MasterMp3(id, start)));
        }
    }

    [Fact]
    public async Task Hold_mode_never_deletes_without_a_manager()
    {
        Recordings(ThreeHours);
        await using var host = Host("hold");
        var (_, service) = await host.StartAsync();

        foreach (var start in ThreeHours) Pushed(Hour(start));
        await service.RunOnceAsync(CancellationToken.None);

        AssertNothingDeleted(ThreeHours);
        foreach (var id in new[] { "a", "b" })
            foreach (var start in ThreeHours)
            {
                Assert.True(File.Exists(HeldMp3(id, start)));
                Assert.Equal("ready", Record(id, start)!.Status);
            }
    }
}
