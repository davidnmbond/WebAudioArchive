using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using WebAudioArchive.Core.Recording;
using WebAudioArchive.Tests.Support;
using WebAudioArchive.Worker;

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

    /// <summary>The file system's own clock: the minimum age is measured against an .mp3's last write time.</summary>
    static void Age(WrittenSegment s, TimeSpan by) => File.SetLastWriteTimeUtc(s.AudioPath, DateTime.UtcNow - by);

    /// <summary>A closed segment whose sidecar was never written, last written <paramref name="age"/> ago.</summary>
    WrittenSegment WithoutSidecar(TimeSpan age, bool jsonTmp)
    {
        var seg = SegmentFiles.Closed(_root, "burst", _start, 60, 0);
        File.Delete(Json(seg));
        if (jsonTmp) File.WriteAllBytes(Json(seg) + ".tmp", []);
        Age(seg, age);
        return seg;
    }

    int Command() => RepairSidecarsCommand.Run(["--repair-sidecars", _root, "burst", "inst-3"]);

    [Fact]
    public void An_mp3_with_an_empty_json_tmp_gets_a_sidecar_and_the_tmp_is_removed()
    {
        var seg = WithoutSidecar(TimeSpan.Zero, jsonTmp: true);
        var before = SHA256.HashData(File.ReadAllBytes(seg.AudioPath));

        var result = SidecarRepair.Repair(MasterDir, "inst-1", "burst", SidecarRepair.MinAge, TimeSpan.Zero, NullLogger.Instance);

        Assert.Equal(new SidecarRepairResult(1, 0, 0), result);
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

        var result = SidecarRepair.Repair(MasterDir, "inst-1", "burst", TimeSpan.Zero, TimeSpan.Zero, NullLogger.Instance);

        Assert.Equal(new SidecarRepairResult(0, 0, 0), result);
        Assert.Equal(before, File.ReadAllBytes(Json(seg)));
    }

    [Fact]
    public void A_restart_name_keeps_its_start_time()
    {
        var seg = SegmentFiles.Closed(_root, "burst", new DateTimeOffset(2026, 12, 2, 12, 0, 17, TimeSpan.Zero), 60, 0, name: "120017-1");
        File.Delete(Json(seg));

        SidecarRepair.Repair(MasterDir, "inst-1", "burst", TimeSpan.Zero, TimeSpan.Zero, NullLogger.Instance);

        Assert.Equal(new DateTimeOffset(2026, 12, 2, 12, 0, 17, TimeSpan.Zero), SegmentMetaStore.Read(Json(seg))!.StartUtc);
    }

    [Fact]
    public void Recovery_on_start_repairs_a_missing_sidecar()
    {
        var seg = WithoutSidecar(TimeSpan.Zero, jsonTmp: true);

        var r = new MasterRecorder(_root, "burst", "inst-2", new ManualClock(_start), NullLogger<MasterRecorder>.Instance);
        r.RecoverCrashedSegments();
        r.Dispose();

        var meta = SegmentMetaStore.Read(Json(seg))!;
        Assert.Equal("crash", meta.EndedBy);
        Assert.Equal("inst-2", meta.Instance);
        Assert.False(File.Exists(Json(seg) + ".tmp"));
    }

    [Fact]
    public void Recovery_on_start_leaves_a_fresh_mp3_with_no_json_tmp_alone()
    {
        // Another writer (the pull, which renames the .mp3 before its .json) may be part way through this segment.
        var seg = WithoutSidecar(TimeSpan.FromMinutes(1), jsonTmp: false);

        var r = new MasterRecorder(_root, "burst", "inst-2", new ManualClock(_start), NullLogger<MasterRecorder>.Instance);
        r.RecoverCrashedSegments();
        r.Dispose();

        Assert.False(File.Exists(Json(seg)));
    }

    [Fact]
    public void Recovery_on_start_repairs_an_old_mp3_with_no_json_tmp()
    {
        var seg = WithoutSidecar(TimeSpan.FromMinutes(11), jsonTmp: false);

        var r = new MasterRecorder(_root, "burst", "inst-2", new ManualClock(_start), NullLogger<MasterRecorder>.Instance);
        r.RecoverCrashedSegments();
        r.Dispose();

        Assert.Equal("crash", SegmentMetaStore.Read(Json(seg))!.EndedBy);
    }

    [Fact]
    public void The_command_does_not_repair_a_fresh_mp3()
    {
        var seg = WithoutSidecar(TimeSpan.FromMinutes(1), jsonTmp: false);

        Assert.Equal(0, Command());

        Assert.False(File.Exists(Json(seg)), "a recorder may still be writing it");
    }

    [Fact]
    public void The_command_does_not_repair_a_fresh_mp3_even_with_a_json_tmp()
    {
        // On a live recorder folder a .json.tmp beside a fresh .mp3 is a sidecar being written right now.
        var seg = WithoutSidecar(TimeSpan.FromMinutes(1), jsonTmp: true);

        Assert.Equal(0, Command());

        Assert.False(File.Exists(Json(seg)));
        Assert.True(File.Exists(Json(seg) + ".tmp"));
    }

    [Fact]
    public void The_command_repairs_an_mp3_older_than_ten_minutes()
    {
        var seg = WithoutSidecar(TimeSpan.FromMinutes(11), jsonTmp: false);

        Assert.Equal(0, Command());

        var meta = SegmentMetaStore.Read(Json(seg))!;
        Assert.Equal("crash", meta.EndedBy);
        Assert.Equal("inst-3", meta.Instance);
    }

    [Fact]
    public void The_command_exits_1_when_a_file_could_not_be_repaired()
    {
        var good = WithoutSidecar(TimeSpan.FromMinutes(11), jsonTmp: false);
        var bad = Path.Combine(Path.GetDirectoryName(good.AudioPath)!, "093000.mp3");
        File.WriteAllBytes(bad, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(bad, DateTime.UtcNow.AddMinutes(-11));

        var result = SidecarRepair.Repair(MasterDir, "inst-3", "burst", SidecarRepair.MinAge, SidecarRepair.MinAge, NullLogger.Instance);
        Assert.Equal(new SidecarRepairResult(1, 1, 0), result);

        File.Delete(Json(good));
        Assert.Equal(1, Command());
        Assert.True(File.Exists(Json(good)), "the other files are still repaired");
    }
}
