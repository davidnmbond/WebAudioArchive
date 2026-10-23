using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WebAudioArchive.Core.Sync;
using WebAudioArchive.Tests.Support;

namespace WebAudioArchive.Tests;

/// <summary>
/// Recorder B runs on another host; its closed segments are pulled into this PC's data/b. The rules keep the
/// consolidator safe: one way, never a delete, nothing before the cutover, nothing already in master/ or held/ (a held
/// tombstone included), the .mp3 before the .json, each under a temporary name, and never a .part.
/// </summary>
public sealed class SegmentPullTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("waa-pull-").FullName;
    static readonly DateTimeOffset T = new(2026, 10, 23, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    string RemoteRoot => Path.Combine(_root, "remote");
    string RemoteMaster => Path.Combine(RemoteRoot, "burst", "master");
    string Station => Path.Combine(_root, "local", "burst");
    string Master => Path.Combine(Station, "master");
    string Held => Path.Combine(Station, "held");

    /// <summary>A remote over a local folder, recording what it was asked for and where it wrote.</summary>
    sealed class FolderRemote(string master, Action<string, string>? onDownload = null) : IRemoteFiles
    {
        public List<(string Path, string Local)> Downloads { get; } = [];
        public List<RemoteFile> Extra { get; } = [];

        public IReadOnlyList<RemoteFile> List() =>
        [
            .. Directory.EnumerateFiles(master, "*", SearchOption.AllDirectories)
                .Select(f => new RemoteFile(Path.GetRelativePath(master, f).Replace('\\', '/'), new FileInfo(f).Length)),
            .. Extra,
        ];

        public void Download(string path, string localFile)
        {
            Downloads.Add((path, localFile));
            onDownload?.Invoke(path, localFile);
            File.Copy(Path.Combine(master, path), localFile);
        }
    }

    SegmentPull Pull(IRemoteFiles remote, DateTimeOffset cutover) =>
        new(remote, Station, cutover, new ManualTimeProvider(T.AddHours(5)), NullLogger.Instance);

    string Local(string area, DateTimeOffset start, string ext) =>
        Path.Combine(Station, area, start.ToString("yyyy"), start.ToString("MM-dd"), start.ToString("HHmmss") + ext);

    SyncState State() => JsonSerializer.Deserialize<SyncState>(File.ReadAllText(Path.Combine(Station, SegmentPull.StateFile)), JsonSerializerOptions.Web)!;

    [Fact]
    public void Closed_segments_from_the_cutover_on_are_copied_mp3_first_and_the_open_one_and_earlier_ones_are_not()
    {
        var before = SegmentFiles.Closed(RemoteRoot, "burst", T, 600, firstSeq: 0);
        var s1 = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(10), 600, firstSeq: 0);
        var s2 = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(20), 600, firstSeq: 0);
        SegmentFiles.Open(RemoteRoot, "burst", T.AddMinutes(30), T.AddMinutes(31), firstSeq: 0);

        // When an .mp3 arrives (under a temporary name), its .json is not in master yet.
        var remote = new FolderRemote(RemoteMaster, (path, local) =>
        {
            if (!path.EndsWith(".mp3", StringComparison.Ordinal)) return;
            Assert.EndsWith(".mp3" + SegmentPull.TempSuffix, local);
            Assert.False(File.Exists(Path.ChangeExtension(local[..^SegmentPull.TempSuffix.Length], ".json")));
        });

        var result = Pull(remote, cutover: T.AddMinutes(10)).Run();

        Assert.True(result.Copied == 2, $"copied {result.Copied}: " + string.Join("; ", result.Problems));
        Assert.True(result.Problems.Count == 0, string.Join("; ", result.Problems));
        foreach (var s in new[] { s1, s2 })
        {
            Assert.Equal(s.Bytes, File.ReadAllBytes(Local("master", s.StartUtc, ".mp3")));
            Assert.Equal(File.ReadAllBytes(Path.ChangeExtension(s.AudioPath, ".json")), File.ReadAllBytes(Local("master", s.StartUtc, ".json")));
        }

        Assert.False(File.Exists(Local("master", before.StartUtc, ".mp3")), "a segment from before the cutover stays on the remote");
        Assert.Empty(Directory.EnumerateFiles(Station, "*.part", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(Station, "*" + SegmentPull.TempSuffix, SearchOption.AllDirectories));
        Assert.DoesNotContain(remote.Downloads, d => d.Path.EndsWith(".part", StringComparison.Ordinal));

        var state = State();
        Assert.Equal(T.AddHours(5), state.LastRunUtc);
        Assert.Equal(s2.EndUtc, state.CaughtUpToUtc);
        Assert.Equal(T.AddMinutes(10), state.CutoverUtc);

        // A second run copies nothing and keeps how far it has caught up.
        var again = Pull(new FolderRemote(RemoteMaster), cutover: T.AddMinutes(10)).Run();
        Assert.Equal(0, again.Copied);
        Assert.Equal(s2.EndUtc, State().CaughtUpToUtc);
    }

    [Fact]
    public void A_stem_already_in_master_or_held_is_never_copied_again_and_a_different_size_is_never_overwritten()
    {
        var inMaster = SegmentFiles.Closed(RemoteRoot, "burst", T, 600, firstSeq: 0);
        var sidecarOnly = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(10), 600, firstSeq: 0);
        var held = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(20), 600, firstSeq: 0);
        var tombstone = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(30), 600, firstSeq: 0);
        var fresh = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(40), 600, firstSeq: 0);

        Directory.CreateDirectory(Path.GetDirectoryName(Local("master", T, ".mp3"))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Local("held", T, ".mp3"))!);
        File.WriteAllBytes(Local("master", inMaster.StartUtc, ".mp3"), [1, 2, 3]); // a different size: left as it is
        File.WriteAllText(Local("master", sidecarOnly.StartUtc, ".json"), "{}");
        File.WriteAllBytes(Local("held", held.StartUtc, ".mp3"), held.Bytes);
        // A deleted original: its .json and a .held.json tombstone stay in held/, the .mp3 is gone.
        File.WriteAllText(Local("held", tombstone.StartUtc, ".json"), "{}");
        File.WriteAllText(Local("held", tombstone.StartUtc, ".held.json"), "{\"status\":\"deleted\"}");

        var remote = new FolderRemote(RemoteMaster);
        var result = Pull(remote, cutover: T).Run();

        Assert.Equal(1, result.Copied);
        Assert.True(File.Exists(Local("master", fresh.StartUtc, ".mp3")));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Local("master", inMaster.StartUtc, ".mp3")));
        Assert.Contains(result.Problems, p => p.Contains(inMaster.StartUtc.ToString("HHmmss"), StringComparison.Ordinal) && p.Contains("size", StringComparison.Ordinal));
        Assert.False(File.Exists(Local("master", sidecarOnly.StartUtc, ".mp3")));
        Assert.False(File.Exists(Local("master", held.StartUtc, ".mp3")), "held/ is never copied back into master/");
        Assert.False(File.Exists(Local("master", tombstone.StartUtc, ".mp3")), "a deleted original does not come back");
        Assert.False(File.Exists(Local("held", tombstone.StartUtc, ".mp3")), "held/ is never written");
        Assert.DoesNotContain(remote.Downloads, d => !d.Path.Contains(fresh.StartUtc.ToString("HHmmss"), StringComparison.Ordinal));
    }

    [Fact]
    public void A_failed_copy_stops_the_run_leaves_no_finished_files_and_does_not_claim_to_be_caught_up_past_it()
    {
        var s1 = SegmentFiles.Closed(RemoteRoot, "burst", T, 600, firstSeq: 0);
        var s2 = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(10), 600, firstSeq: 0);
        SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(20), 600, firstSeq: 0);
        var remote = new FolderRemote(RemoteMaster, (path, local) =>
        {
            if (path.EndsWith(s2.StartUtc.ToString("HHmmss") + ".mp3", StringComparison.Ordinal))
            {
                File.WriteAllBytes(local, [1, 2]); // half a file, then the connection drops
                throw new IOException("connection lost");
            }
        });

        var result = Pull(remote, cutover: T).Run();

        Assert.Equal(1, result.Copied);
        Assert.Contains(result.Problems, p => p.Contains("connection lost", StringComparison.Ordinal));
        Assert.False(File.Exists(Local("master", s2.StartUtc, ".mp3")));
        Assert.False(File.Exists(Local("master", s2.StartUtc, ".json")));
        Assert.False(File.Exists(Local("master", T.AddMinutes(20), ".mp3")), "the run stops at the failure, so there is no hole behind a later segment");
        Assert.Empty(Directory.EnumerateFiles(Station, "*" + SegmentPull.TempSuffix, SearchOption.AllDirectories));
        Assert.Equal(s1.EndUtc, State().CaughtUpToUtc);
    }

    [Fact]
    public void Names_that_are_not_segments_and_sidecars_that_do_not_match_their_audio_are_refused()
    {
        var s = SegmentFiles.Closed(RemoteRoot, "burst", T, 600, firstSeq: 0);
        var mismatch = SegmentFiles.Closed(RemoteRoot, "burst", T.AddMinutes(10), 600, firstSeq: 0);
        File.AppendAllText(mismatch.AudioPath, "extra"); // the sidecar's byte count no longer matches: not a closed segment

        var remote = new FolderRemote(RemoteMaster);
        remote.Extra.AddRange([new RemoteFile("../../etc/passwd.json", 10), new RemoteFile("2026/10-23/evil.json", 10), new RemoteFile("2026/10-23/evil.mp3", 10)]);
        var result = Pull(remote, cutover: T).Run();

        Assert.Equal(1, result.Copied);
        Assert.True(File.Exists(Local("master", s.StartUtc, ".mp3")));
        Assert.False(File.Exists(Local("master", mismatch.StartUtc, ".mp3")));
        Assert.Contains(result.Problems, p => p.Contains(mismatch.StartUtc.ToString("HHmmss"), StringComparison.Ordinal));
        Assert.DoesNotContain(remote.Downloads, d => d.Path.Contains("evil", StringComparison.Ordinal) || d.Path.Contains("..", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{ "host": "david_bond@pdl-rune-02", "remoteMaster": "/srv/waa/data/b/burst/master", "stationDir": "C:/data/b/burst", "cutoverUtc": "2026-10-23T12:00:00Z" }""", null)]
    [InlineData("""{ "host": "pdl-rune-02", "remoteMaster": "/srv/b/burst/master", "stationDir": "C:/data/b/burst", "cutoverUtc": "2026-10-23T13:00:00+01:00" }""", "ending in Z")]
    [InlineData("""{ "host": "pdl-rune-02", "remoteMaster": "/srv/b/burst/master", "stationDir": "C:/data/b/burst" }""", "ending in Z")]
    [InlineData("""{ "host": "", "remoteMaster": "/srv/b/burst/master", "stationDir": "C:/data/b/burst", "cutoverUtc": "2026-10-23T12:00:00Z" }""", "needs host")]
    public void The_config_names_the_host_both_folders_and_a_utc_cutover(string json, string? error)
    {
        var path = Path.Combine(_root, "sync-config.json");
        File.WriteAllText(path, json);

        if (error is null)
        {
            var c = PullConfig.Load(path);
            Assert.Equal("david_bond@pdl-rune-02", c.Host);
            Assert.Equal(new DateTimeOffset(2026, 10, 23, 12, 0, 0, TimeSpan.Zero), c.CutoverUtc);
        }
        else
        {
            Assert.Contains(error, Assert.Throws<InvalidDataException>(() => PullConfig.Load(path)).Message);
        }
    }

    [Theory]
    [InlineData("pdl-rune-02; rm -rf /", "/srv/b")]
    [InlineData("pdl-rune-02", "/srv/b'; rm -rf / '")]
    [InlineData("pdl-rune-02", "relative/path")]
    public void The_ssh_remote_refuses_hosts_and_paths_that_are_not_plain(string host, string master) =>
        Assert.Throws<ArgumentException>(() => new SshRemoteFiles(host, master));

    [Fact]
    public void Temporary_files_left_by_a_killed_run_are_cleared_and_nothing_else_is_ever_deleted()
    {
        var dir = Path.GetDirectoryName(Local("master", T, ".mp3"))!;
        Directory.CreateDirectory(dir);
        var stale = Path.Combine(dir, "100000.mp3" + SegmentPull.TempSuffix);
        File.WriteAllBytes(stale, [1]);
        var other = Path.Combine(dir, "095000.mp3");
        File.WriteAllBytes(other, [1]);

        Pull(new FolderRemote(Directory.CreateDirectory(RemoteMaster).FullName), cutover: T).Run();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(other), "the pull never deletes a segment");
    }
}
