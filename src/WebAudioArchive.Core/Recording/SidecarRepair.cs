using Microsoft.Extensions.Logging;
using WebAudioArchive.Core.Mp3;

namespace WebAudioArchive.Core.Recording;

/// <summary>
/// Rebuilds the sidecar of a segment whose .mp3 was finished but whose .json was never written, as when the recorder
/// is killed while writing it (a zero-byte .json.tmp is left behind). Nothing reads such a segment as closed.
/// </summary>
public static class SidecarRepair
{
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
    /// Never modifies an .mp3. One failure is logged and the rest continue. Returns the number repaired.
    /// </summary>
    public static int Repair(string masterDir, string instanceId, string stationId, ILogger log)
    {
        if (!Directory.Exists(masterDir)) return 0;
        var repaired = 0;
        foreach (var mp3 in Directory.EnumerateFiles(masterDir, "*.mp3", SearchOption.AllDirectories).Order().ToList())
        {
            var json = Path.ChangeExtension(mp3, ".json");
            if (File.Exists(json)) continue;
            try
            {
                var scan = Scan(File.ReadAllBytes(mp3));
                if (scan.First is not { } h0)
                {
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
                log.LogError(ex, "Could not rebuild the sidecar of {File}; continuing", mp3);
            }
        }

        return repaired;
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
