using Microsoft.Extensions.Logging;
using WebAudioArchive.Core.Mp3;

namespace WebAudioArchive.Core.Recording;

/// <summary>What a repair did: sidecars rebuilt, .mp3 files that could not be repaired, and .mp3 files left because they are too recent.</summary>
public sealed record SidecarRepairResult(int Repaired, int Failed, int TooRecent);

/// <summary>
/// Rebuilds the sidecar of a segment whose .mp3 was finished but whose .json was never written, as when the recorder
/// is killed while writing it (a zero-byte .json.tmp is left behind). Nothing reads such a segment as closed.
/// </summary>
public static class SidecarRepair
{
    /// <summary>
    /// An .mp3 without a sidecar last written at least this long ago is not being written by anyone: the recorder
    /// writes the sidecar straight after renaming its .part, and the pull its .json straight after its .mp3.
    /// </summary>
    public static readonly TimeSpan MinAge = TimeSpan.FromMinutes(10);

    /// <summary>Whole frames in a buffer: the bytes they span, their count, their duration and the first header.</summary>
    internal readonly record struct FrameScan(long GoodBytes, int Frames, double Seconds, Mp3FrameHeader? First);

    internal static FrameScan Scan(byte[] bytes)
    {
        long good = 0;
        var frames = 0;
        double seconds = 0;
        Mp3FrameHeader? first = null;
        var splitter = new Mp3FrameSplitter();
        FrameHandler handler = (ReadOnlySpan<byte> f, in Mp3FrameHeader h) =>
        {
            good += f.Length;
            frames++;
            seconds += h.FrameSeconds;
            first ??= h;
        };
        splitter.Push(bytes, handler);
        splitter.Complete(handler);
        return new FrameScan(good, frames, seconds, first);
    }

    /// <summary>
    /// Writes a sidecar for every .mp3 under <paramref name="masterDir"/> that has none, then removes its .json.tmp.
    /// An .mp3 is repaired only once its last write is at least <paramref name="minAge"/> ago, or, when a .json.tmp sits
    /// beside it (a sidecar write that was cut short), at least <paramref name="minAgeWithJsonTmp"/> ago, so a file
    /// another writer is still finishing is left alone. Recorder start-up, with no write of its own in progress, passes
    /// <see cref="TimeSpan.Zero"/> for the latter; on a folder a recorder may be writing, pass <see cref="MinAge"/> for
    /// both. Ages are measured against the file system's clock. Never modifies an .mp3. One failure is logged and
    /// counted and the rest continue.
    /// </summary>
    public static SidecarRepairResult Repair(string masterDir, string instanceId, string stationId, TimeSpan minAge, TimeSpan minAgeWithJsonTmp, ILogger log)
    {
        if (!Directory.Exists(masterDir)) return new SidecarRepairResult(0, 0, 0);
        var repaired = 0;
        var failed = 0;
        var tooRecent = 0;
        foreach (var mp3 in Directory.EnumerateFiles(masterDir, "*.mp3", SearchOption.AllDirectories).Order().ToList())
        {
            var json = Path.ChangeExtension(mp3, ".json");
            if (File.Exists(json)) continue;
            try
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(mp3);
                var needed = File.Exists(json + ".tmp") ? minAgeWithJsonTmp : minAge;
                if (needed > TimeSpan.Zero && age < needed)
                {
                    tooRecent++;
                    log.LogInformation("Not rebuilding the sidecar of {File} yet: last written {Age} ago, less than {MinAge}", mp3, age, needed);
                    continue;
                }

                var scan = Scan(File.ReadAllBytes(mp3));
                if (scan.First is not { } h0)
                {
                    failed++;
                    log.LogWarning("Not rebuilding the sidecar of {File}: it holds no whole frame", mp3);
                    continue;
                }

                var start = StartFromPath(mp3);
                var end = new DateTimeOffset(File.GetLastWriteTimeUtc(mp3), TimeSpan.Zero);
                if (end < start) end = start;
                SegmentMetaStore.Write(json, new SegmentMeta(
                    1, instanceId, stationId, Path.GetFileName(mp3), start, end, scan.GoodBytes, scan.Frames, scan.Seconds,
                    new SegmentFormat(h0.Codec, h0.BitrateKbps, h0.SampleRateHz, h0.Channels), null, [], [], "crash"));
                File.Delete(json + ".tmp");
                repaired++;
                log.LogWarning("Rebuilt the missing sidecar of {File}: {Frames} frames", mp3, scan.Frames);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failed++;
                log.LogError(ex, "Could not rebuild the sidecar of {File}; continuing", mp3);
            }
        }

        return new SidecarRepairResult(repaired, failed, tooRecent);
    }

    internal static DateTimeOffset StartFromPath(string mp3Path)
    {
        var name = Path.GetFileName(mp3Path); // 103045.mp3 or 103045-1.mp3
        var dayDir = Path.GetFileName(Path.GetDirectoryName(mp3Path))!; // MM-dd
        var yearDir = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(mp3Path)))!;
        return new DateTimeOffset(
            int.Parse(yearDir), int.Parse(dayDir[..2]), int.Parse(dayDir[3..5]),
            int.Parse(name[..2]), int.Parse(name[2..4]), int.Parse(name[4..6]), TimeSpan.Zero);
    }
}
