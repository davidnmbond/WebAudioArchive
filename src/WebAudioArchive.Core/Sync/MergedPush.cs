using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WebAudioArchive.Core.Recording;

namespace WebAudioArchive.Core.Sync;

/// <summary>
/// The peer's merged-hour store. Paths are relative: yyyy/MM-dd/HHmmss.mp3 or .json.
/// </summary>
public interface IRemoteStore
{
    /// <summary>The sha256 (lower-case hex) of a remote file, or null when it is not there.</summary>
    string? Sha256(string relativePath);

    /// <summary>
    /// Writes the file under a temporary name, then renames it into place. An existing .mp3 whose bytes differ is first
    /// moved aside to &lt;name&gt;.replaced-&lt;utc&gt;, and older .replaced-* copies of it are removed, so at most one is
    /// kept per file; an identical one is simply replaced. An existing .json is replaced in place, with no copy kept.
    /// </summary>
    void Upload(string localFile, string relativePath);
}

public sealed record PushResult(int Pushed, IReadOnlyList<string> Problems);

/// <summary>What a push left in &lt;mergedStationDir&gt;/push.json.</summary>
public sealed record PushState(DateTimeOffset LastRunUtc, int Pushed, IReadOnlyList<string> Problems);

/// <summary>
/// Copies a station's merged hours to a peer, oldest first, and writes a <see cref="PushReceipt"/> for an hour only when
/// the peer's checksum of the copied .mp3 equals the sidecar's <c>merge.sha256</c>. An hour whose receipt already matches
/// is skipped. The local .mp3 is hashed first and never sent when it does not match its sidecar, and an .mp3 the peer
/// already holds with the right checksum is not sent again. The run stops at the first failure, as the pull does, so a
/// later hour is never receipted past a hole.
/// </summary>
public sealed class MergedPush(IRemoteStore remote, string peer, string mergedStationDir, TimeProvider time, ILogger log)
{
    public const string StateFile = "push.json";

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    string Master => Path.Combine(mergedStationDir, "master");

    public PushResult Run(CancellationToken ct)
    {
        var problems = new List<string>();
        var pushed = 0;
        try
        {
            foreach (var (hour, jsonPath) in MergedHours())
            {
                ct.ThrowIfCancellationRequested();
                var outcome = PushHour(hour, jsonPath, problems);
                if (outcome is null) break;
                if (outcome.Value) pushed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            problems.Add("Stopped: " + ex.Message);
            log.LogWarning("Push stopped: {Error}", ex.Message);
        }

        WriteState(new PushState(time.GetUtcNow(), pushed, problems));
        return new PushResult(pushed, problems);
    }

    /// <summary>True when the hour was pushed, false when its receipt already matched, null (reason in problems) when the run must stop.</summary>
    bool? PushHour(DateTimeOffset hour, string jsonPath, List<string> problems)
    {
        var rel = Relative(hour);
        var sha = SegmentMetaStore.Read(jsonPath)?.Merge?.Sha256;
        if (string.IsNullOrEmpty(sha))
        {
            problems.Add($"{rel}.json has no merge checksum; not pushed.");
            return null;
        }

        if (PushReceipts.Read(mergedStationDir, hour)?.Sha256 == sha) return false;

        var mp3 = Path.ChangeExtension(jsonPath, ".mp3");
        if (!File.Exists(mp3))
        {
            problems.Add($"{rel}.mp3 is missing; not pushed.");
            return null;
        }

        // A local .mp3 that no longer matches its sidecar is never sent: the receipt would vouch for the sidecar's checksum.
        var localSha = LocalSha256(mp3);
        if (!string.Equals(localSha, sha, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"{rel}.mp3 here has checksum {localSha}, but its sidecar's merge.sha256 is {sha}; not pushed.");
            log.LogWarning("{Hour}.mp3 does not match its sidecar; not pushed", rel);
            return null;
        }

        // The peer may already hold this exact .mp3 (a run that failed after sending it): it is not sent again.
        var remoteSha = remote.Sha256(rel + ".mp3");
        if (!string.Equals(remoteSha, sha, StringComparison.OrdinalIgnoreCase))
        {
            remote.Upload(mp3, rel + ".mp3");
            remoteSha = remote.Sha256(rel + ".mp3");
        }

        remote.Upload(jsonPath, rel + ".json");
        if (!string.Equals(remoteSha, sha, StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"{rel}.mp3 checksum on {peer} is {remoteSha ?? "missing"}, expected {sha}; no receipt written.");
            log.LogWarning("Push of {Hour} failed verification on {Peer}", rel, peer);
            return null;
        }

        PushReceipts.Write(mergedStationDir, new PushReceipt(hour, peer, rel + ".mp3", sha, new FileInfo(mp3).Length, time.GetUtcNow()));
        log.LogInformation("Pushed {Hour} to {Peer}", rel, peer);
        return true;
    }

    /// <summary>Merged hours under master/ only (pushed/ sits beside it), oldest first.</summary>
    List<(DateTimeOffset Hour, string JsonPath)> MergedHours()
    {
        if (!Directory.Exists(Master)) return [];
        var hours = new List<(DateTimeOffset Hour, string JsonPath)>();
        foreach (var json in Directory.EnumerateFiles(Master, "??????.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Master, json).Replace('\\', '/');
            if (DateTimeOffset.TryParseExact(rel[..^".json".Length], "yyyy/MM-dd/HHmmss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var hour))
                hours.Add((hour, json));
        }

        return [.. hours.OrderBy(h => h.Hour)];
    }

    static string LocalSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    static string Relative(DateTimeOffset hour) => hour.ToString("yyyy/MM-dd/HHmmss", CultureInfo.InvariantCulture);

    void WriteState(PushState state)
    {
        Directory.CreateDirectory(mergedStationDir);
        var path = Path.Combine(mergedStationDir, StateFile);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
