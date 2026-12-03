using System.Globalization;
using System.Text.Json;

namespace WebAudioArchive.Core.Sync;

/// <summary>
/// Proof that a merged hour is on a peer: the checksum the peer reported for its copy, which matched the merged hour's
/// <c>merge.sha256</c> when this was written. Only a receipt whose <see cref="Sha256"/> equals the hour's current checksum
/// counts.
/// </summary>
public sealed record PushReceipt(DateTimeOffset HourUtc, string Peer, string RemotePath, string Sha256, long Bytes, DateTimeOffset PushedUtc);

/// <summary>Receipts live under &lt;mergedStationDir&gt;/pushed/yyyy/MM-dd/HHmmss.json, beside master/.</summary>
public static class PushReceipts
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static string PathFor(string mergedStationDir, DateTimeOffset hourUtc)
    {
        var utc = hourUtc.ToUniversalTime();
        return Path.Combine(mergedStationDir, "pushed", utc.ToString("yyyy", CultureInfo.InvariantCulture),
            utc.ToString("MM-dd", CultureInfo.InvariantCulture), utc.ToString("HHmmss", CultureInfo.InvariantCulture) + ".json");
    }

    /// <summary>The receipt for an hour; null when there is none or it cannot be read (the hour is then pushed again).</summary>
    public static PushReceipt? Read(string mergedStationDir, DateTimeOffset hourUtc)
    {
        var path = PathFor(mergedStationDir, hourUtc);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<PushReceipt>(File.ReadAllText(path), Json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Written to a temporary file and renamed, so a reader never sees half a receipt.</summary>
    public static void Write(string mergedStationDir, PushReceipt r)
    {
        var path = PathFor(mergedStationDir, r.HourUtc);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(r, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
