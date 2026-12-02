using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using WebAudioArchive.Core.Recording;
using WebAudioArchive.Tests.Support;

namespace WebAudioArchive.Tests;

public sealed class SidecarRepairTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waa-tests-" + Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset _start = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    string MasterDir => Path.Combine(_root, "burst", "master");

    static string Json(WrittenSegment s) => Path.ChangeExtension(s.AudioPath, ".json");

    [Fact]
    public void An_mp3_with_an_empty_json_tmp_gets_a_sidecar_and_the_tmp_is_removed()
    {
        var seg = SegmentFiles.Closed(_root, "burst", _start, 60, 0);
        File.Delete(Json(seg));
        File.WriteAllBytes(Json(seg) + ".tmp", []);
        var before = SHA256.HashData(File.ReadAllBytes(seg.AudioPath));

        var repaired = SidecarRepair.Repair(MasterDir, "inst-1", "burst", NullLogger.Instance);

        Assert.Equal(1, repaired);
        var meta = SegmentMetaStore.Read(Json(seg))!;
        Assert.Equal(seg.Frames, meta.Frames);
        Assert.Equal(new FileInfo(seg.AudioPath).Length, meta.Bytes);
        Assert.Equal("crash", meta.EndedBy);
        Assert.Equal("inst-1", meta.Instance);
        Assert.False(File.Exists(Json(seg) + ".tmp"));
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(seg.AudioPath)));
    }

    [Fact]
    public void An_mp3_with_a_sidecar_is_left_alone()
    {
        var seg = SegmentFiles.Closed(_root, "burst", _start, 60, 0);
        var before = File.ReadAllBytes(Json(seg));

        var repaired = SidecarRepair.Repair(MasterDir, "inst-1", "burst", NullLogger.Instance);

        Assert.Equal(0, repaired);
        Assert.Equal(before, File.ReadAllBytes(Json(seg)));
    }

    [Fact]
    public void A_restart_name_keeps_its_start_time()
    {
        var seg = SegmentFiles.Closed(_root, "burst", new DateTimeOffset(2026, 12, 2, 12, 0, 17, TimeSpan.Zero), 60, 0, name: "120017-1");
        File.Delete(Json(seg));

        SidecarRepair.Repair(MasterDir, "inst-1", "burst", NullLogger.Instance);

        Assert.Equal(new DateTimeOffset(2026, 12, 2, 12, 0, 17, TimeSpan.Zero), SegmentMetaStore.Read(Json(seg))!.StartUtc);
    }

    [Fact]
    public void Recovery_on_start_repairs_a_missing_sidecar()
    {
        var seg = SegmentFiles.Closed(_root, "burst", _start, 60, 0);
        File.Delete(Json(seg));
        File.WriteAllBytes(Json(seg) + ".tmp", []);

        var r = new MasterRecorder(_root, "burst", "inst-2", new ManualClock(_start), NullLogger<MasterRecorder>.Instance);
        r.RecoverCrashedSegments();
        r.Dispose();

        var meta = SegmentMetaStore.Read(Json(seg))!;
        Assert.Equal("crash", meta.EndedBy);
        Assert.Equal("inst-2", meta.Instance);
        Assert.False(File.Exists(Json(seg) + ".tmp"));
    }
}
