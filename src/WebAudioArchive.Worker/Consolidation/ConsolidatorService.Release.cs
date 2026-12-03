using System.Text.Json;
using WebAudioArchive.Core.Consolidation;
using WebAudioArchive.Core.Recording;
using WebAudioArchive.Core.Sync;

namespace WebAudioArchive.Worker.Consolidation;

/// <summary>
/// Release mode (plan 6 phase 1, spec 4.4.2): a held original is deleted without a manager only once every merged hour
/// holding its frames is verified on another host, that is, has a push receipt whose sha256 equals the hour's current
/// merge.sha256. Anything missing, unreadable or blank counts as not verified, so nothing is released on doubt.
/// </summary>
public sealed partial class ConsolidatorService
{
    /// <summary>The merged hours among <paramref name="hours"/> not verified on another host.</summary>
    int UnpushedHours(IEnumerable<DateTimeOffset> hours) => hours.Count(h => VerifiedPush(MergedPath(h)) is null);

    /// <summary>
    /// The receipt that verifies a merged file on another host, or null: the file's path must name its hour, its sidecar
    /// must have a merge checksum, and the hour's receipt must be for that hour, name its peer, and carry the same
    /// checksum (case aside). Never throws.
    /// </summary>
    PushReceipt? VerifiedPush(string mergedMp3)
    {
        if (MergedFileHour(mergedMp3) is not { } hour) return null;
        try
        {
            var sha = SegmentMetaStore.Read(Path.ChangeExtension(mergedMp3, ".json"))?.Merge?.Sha256;
            if (string.IsNullOrWhiteSpace(sha)) return null;
            var receipt = PushReceipts.Read(settings.MergedStationDir, hour);
            if (receipt is null || receipt.HourUtc != hour || string.IsNullOrWhiteSpace(receipt.Peer) || string.IsNullOrWhiteSpace(receipt.Sha256)) return null;
            return string.Equals(receipt.Sha256, sha, StringComparison.OrdinalIgnoreCase) ? receipt : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            logger.LogWarning("{File}: push not verified, the sidecar or receipt could not be read: {Reason}", mergedMp3, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// In release mode only, after the recheck: deletes each ready original whose merged files are all verified on
    /// another host, through <see cref="Holding.Delete"/>, which still refuses anything not freshly rechecked or changed.
    /// A refusal is logged and the record left for the next pass.
    /// </summary>
    void Release(DateTimeOffset now, CancellationToken ct)
    {
        if (!settings.Releases) return;
        foreach (var (path, record) in Records().ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (record.Status != Holding.Ready || record.MergedFiles is not { Count: > 0 } files) continue;

            var receipts = files.Select(VerifiedPush).ToList();
            if (receipts.Any(r => r is null)) continue;

            var peers = string.Join(", ", receipts.Select(r => r!.Peer).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            try
            {
                Holding.Delete(path, "auto: merged copy verified on " + peers, now, DeletionsLog);
                logger.LogInformation("Released {Recorder} {File} ({Bytes} bytes): merged copy verified on {Peer}", record.Recorder, record.File, record.Bytes, peers);
            }
            catch (HoldingException ex)
            {
                logger.LogWarning("{Recorder} {File}: not released: {Reason}", record.Recorder, record.File, ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning("{Recorder} {File}: not released: {Reason}", record.Recorder, record.File, ex.Message);
            }
        }
    }
}
