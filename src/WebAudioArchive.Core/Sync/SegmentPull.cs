using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WebAudioArchive.Core.Recording;

namespace WebAudioArchive.Core.Sync;

/// <summary>A file in the remote recorder's station master folder: its path relative to it (yyyy/MM-dd/name) and its size.</summary>
public sealed record RemoteFile(string Path, long Size);

/// <summary>The remote recorder's station master folder, listed and read; never written.</summary>
public interface IRemoteFiles
{
    IReadOnlyList<RemoteFile> List();

    /// <summary>Copies one remote file (a path from <see cref="List"/>) to a new local file.</summary>
    void Download(string path, string localFile);
}

/// <summary>
/// What a pull left in &lt;station&gt;/sync.json. <see cref="CaughtUpToUtc"/> is the end of the newest closed segment that is
/// here; the consolidator treats the recorder as not caught up for any hour ending after it.
/// </summary>
public sealed record SyncState(DateTimeOffset LastRunUtc, DateTimeOffset? CaughtUpToUtc, DateTimeOffset CutoverUtc, int Copied, IReadOnlyList<string> Problems);

public sealed record PullResult(int Copied, IReadOnlyList<string> Problems, DateTimeOffset? CaughtUpToUtc);

/// <summary>
/// Copies a recorder's closed segments from another host into this PC's &lt;root&gt;/&lt;station&gt;/master, one way. The rules
/// keep the consolidator safe (issue #104):
/// <list type="bullet">
/// <item>Only segments whose sidecar starts at or after the cutover (the end of the last segment the local recorder of the
/// same id wrote), so two recorders never overlap in one folder.</item>
/// <item>A stem is skipped if master/ holds its .mp3 or .json, or held/ its .mp3, .json or .held.json (a deleted
/// original's tombstone), so nothing the consolidator moved or deleted comes back. A same-named file of another size is
/// never overwritten; it is reported.</item>
/// <item>The .mp3 arrives first, then the .json, each under a temporary name matching neither *.mp3 nor *.json, then
/// renamed: readers take a segment as closed only when its .json is beside a .mp3 of the sidecar's size.</item>
/// <item>Never a .part, never held/ or merged/, never a delete (only this pull's own temporary files are removed).</item>
/// <item>Segments are copied in time order and the run stops at the first failure, so <see cref="SyncState.CaughtUpToUtc"/>
/// never passes a hole.</item>
/// </list>
/// </summary>
public sealed partial class SegmentPull(IRemoteFiles remote, string stationDir, DateTimeOffset cutoverUtc, TimeProvider time, ILogger log)
{
    public const string TempSuffix = ".sync-tmp";
    public const string StateFile = "sync.json";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    string Master => Path.Combine(stationDir, "master");
    string Held => Path.Combine(stationDir, "held");

    public PullResult Run()
    {
        var problems = new List<string>();
        var copied = 0;
        ClearTemporaryFiles();
        var caughtUp = ReadState()?.CaughtUpToUtc;

        try
        {
            var files = remote.List();
            var sizes = files.Where(f => SegmentName().IsMatch(f.Path)).ToDictionary(f => f.Path, f => f.Size, StringComparer.Ordinal);
            var stems = sizes.Keys
                .Where(p => p.EndsWith(".json", StringComparison.Ordinal) && sizes.ContainsKey(p[..^".json".Length] + ".mp3"))
                .Select(p => p[..^".json".Length])
                .Select(stem => (Stem: stem, Start: StartOf(stem)))
                .Where(s => s.Start >= cutoverUtc)
                .OrderBy(s => s.Start)
                .ToList();

            foreach (var (stem, _) in stems)
            {
                var mp3Size = sizes[stem + ".mp3"];
                if (IsHere(stem, mp3Size, problems, out var hereEnd))
                {
                    caughtUp = Later(caughtUp, hereEnd);
                    continue;
                }

                var meta = Copy(stem, mp3Size, problems);
                if (meta is null) continue;
                copied++;
                caughtUp = Later(caughtUp, meta.EndUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The run stops here, so nothing later is copied past the failure.
            problems.Add("Stopped: " + ex.Message);
            log.LogWarning("Pull stopped: {Error}", ex.Message);
        }

        WriteState(new SyncState(time.GetUtcNow(), caughtUp, cutoverUtc, copied, problems));
        return new PullResult(copied, problems, caughtUp);
    }

    static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>
    /// Whether a stem is already here (master or held, a tombstone included), with its end when a sidecar here says so. A
    /// same-named .mp3 of another size is reported and left.
    /// </summary>
    bool IsHere(string stem, long remoteSize, List<string> problems, out DateTimeOffset? end)
    {
        end = null;
        var master = Path.Combine(Master, stem);
        var held = Path.Combine(Held, stem);
        if (!new[] { master + ".mp3", master + ".json", held + ".mp3", held + ".json", held + ".held.json" }.Any(File.Exists)) return false;

        if (File.Exists(master + ".mp3") && new FileInfo(master + ".mp3").Length != remoteSize)
        {
            problems.Add($"{stem}.mp3 is here with a different size ({new FileInfo(master + ".mp3").Length} bytes, the remote has {remoteSize}); left as it is.");
            log.LogWarning("{Stem}.mp3 is here with a different size; not overwritten", stem);
        }

        // Without a readable sidecar here it is still skipped; it just does not move the caught-up point.
        foreach (var json in new[] { master + ".json", held + ".json" })
        {
            try
            {
                if (File.Exists(json) && SegmentMetaStore.Read(json) is { StartUtc: var s } meta && s != default)
                {
                    end = meta.EndUtc;
                    break;
                }
            }
            catch (JsonException)
            {
            }
        }

        return true;
    }

    /// <summary>Copies one segment, .mp3 then .json; null (with the reason in <paramref name="problems"/>) when its sidecar does not describe a closed segment from the cutover on.</summary>
    SegmentMeta? Copy(string stem, long mp3Size, List<string> problems)
    {
        var dir = Path.GetDirectoryName(Path.Combine(Master, stem))!;
        var name = Path.GetFileName(stem);
        var staged = Path.Combine(stationDir, name + ".json" + TempSuffix);
        var mp3Temp = Path.Combine(dir, name + ".mp3" + TempSuffix);
        var jsonTemp = Path.Combine(dir, name + ".json" + TempSuffix);
        try
        {
            Directory.CreateDirectory(stationDir);
            remote.Download(stem + ".json", staged);
            SegmentMeta? meta;
            try
            {
                meta = SegmentMetaStore.Read(staged);
            }
            catch (JsonException ex)
            {
                problems.Add($"{stem}.json could not be read: {ex.Message}");
                return null;
            }

            if (meta is null || meta.File != name + ".mp3" || meta.Bytes != mp3Size || meta.StartUtc < cutoverUtc)
            {
                problems.Add($"{stem}.json does not describe a closed segment of {mp3Size} bytes from the cutover on; not copied.");
                return null;
            }

            Directory.CreateDirectory(dir);
            remote.Download(stem + ".mp3", mp3Temp);
            if (new FileInfo(mp3Temp).Length != mp3Size)
                throw new IOException($"{stem}.mp3 arrived with {new FileInfo(mp3Temp).Length} bytes, not {mp3Size}");
            File.Move(mp3Temp, Path.Combine(dir, name + ".mp3"));
            File.Move(staged, jsonTemp);
            File.Move(jsonTemp, Path.Combine(dir, name + ".json"));
            log.LogInformation("Pulled {Stem} ({Bytes} bytes)", stem, mp3Size);
            return meta;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{stem}: {ex.Message}", ex);
        }
        finally
        {
            foreach (var temp in new[] { staged, mp3Temp, jsonTemp })
                if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Removes this pull's own temporary files left by a run that was killed. Nothing else is ever deleted.</summary>
    void ClearTemporaryFiles()
    {
        if (!Directory.Exists(stationDir)) return;
        foreach (var f in Directory.EnumerateFiles(stationDir, "*" + TempSuffix, SearchOption.TopDirectoryOnly)
                     .Concat(Directory.Exists(Master) ? Directory.EnumerateFiles(Master, "*" + TempSuffix, SearchOption.AllDirectories) : []))
            File.Delete(f);
    }

    SyncState? ReadState()
    {
        var path = Path.Combine(stationDir, StateFile);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<SyncState>(File.ReadAllText(path), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    void WriteState(SyncState state)
    {
        Directory.CreateDirectory(stationDir);
        var path = Path.Combine(stationDir, StateFile);
        var tmp = path + TempSuffix;
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, path, overwrite: true);
    }

    static DateTimeOffset StartOf(string stem) =>
        DateTimeOffset.ParseExact(stem[..4] + stem[5..10] + Path.GetFileName(stem)[..6], "yyyyMM-ddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>The only names a pull will touch: yyyy/MM-dd/HHmmss[-n].mp3 or .json, as the recorder writes them.</summary>
    [GeneratedRegex(@"^\d{4}/\d{2}-\d{2}/\d{6}(-\d+)?\.(mp3|json)$")]
    private static partial Regex SegmentName();
}

/// <summary>
/// The pull's settings, kept beside the data it fills (for example data/b/burst/sync-config.json, outside the
/// repository): the remote host (user@host, key authentication), the remote recorder's station master folder, this PC's
/// station folder, and the cutover, a UTC time that is fixed once and never moved back.
/// </summary>
public sealed record PullConfig(string Host, string RemoteMaster, string StationDir, DateTimeOffset CutoverUtc)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static PullConfig Load(string path)
    {
        var text = File.ReadAllText(path);
        var c = JsonSerializer.Deserialize<PullConfig>(text, Json) ?? throw new InvalidDataException($"{path} is empty.");
        if (string.IsNullOrWhiteSpace(c.Host) || string.IsNullOrWhiteSpace(c.RemoteMaster) || string.IsNullOrWhiteSpace(c.StationDir))
            throw new InvalidDataException($"{path} needs host, remoteMaster and stationDir.");
        if (c.CutoverUtc == default || c.CutoverUtc.Offset != TimeSpan.Zero || !JsonDocument.Parse(text).RootElement.GetProperty("cutoverUtc").GetString()!.EndsWith('Z'))
            throw new InvalidDataException($"{path} needs cutoverUtc as a UTC time ending in Z, such as 2026-10-23T12:00:00Z.");

        return c;
    }
}
