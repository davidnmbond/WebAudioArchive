using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using WebAudioArchive.Core.Recording;
using WebAudioArchive.Core.Sync;
using WebAudioArchive.Tests.Support;

namespace WebAudioArchive.Tests;

/// <summary>
/// Merged hours are copied to a peer and receipted only when the peer's checksum of the copy equals the merged hour's
/// merge.sha256, because the consolidator later deletes originals on the strength of that receipt.
/// </summary>
public sealed class MergedPushTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("waa-push-").FullName;
    static readonly DateTimeOffset T = new(2026, 10, 23, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    string Station => Path.Combine(_root, "merged", "burst");
    string RemoteDir => Path.Combine(_root, "peer");

    /// <summary>
    /// A store over a folder, keeping the <see cref="IRemoteStore"/> contract: an existing .mp3 that differs is moved aside
    /// (at most one .replaced-* copy per file), an existing .json is replaced in place. Hooks let a test corrupt the copy or throw.
    /// </summary>
    sealed class FolderStore(string dir) : IRemoteStore
    {
        int _replaced;

        public List<string> Uploads { get; } = [];
        public Func<string, bool>? ThrowOn { get; set; }
        public Func<string, bool>? Corrupt { get; set; }

        public string? Sha256(string relativePath)
        {
            var path = Path.Combine(dir, relativePath);
            return File.Exists(path) ? Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) : null;
        }

        public void Upload(string localFile, string relativePath)
        {
            if (ThrowOn?.Invoke(relativePath) == true) throw new IOException("connection lost");
            Uploads.Add(relativePath);
            var target = Path.Combine(dir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (relativePath.EndsWith(".mp3", StringComparison.Ordinal) && File.Exists(target)
                && !File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(localFile)))
            {
                foreach (var old in Directory.GetFiles(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".replaced-*")) File.Delete(old);
                File.Move(target, target + ".replaced-" + ++_replaced);
            }

            File.Copy(localFile, target, overwrite: true);
            if (Corrupt?.Invoke(relativePath) == true) File.AppendAllText(target, "x");
        }
    }

    /// <summary>A merged hour: any bytes, and a sidecar whose merge.sha256 is their real checksum.</summary>
    string Hour(DateTimeOffset start, string content)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(content);
        var stem = Path.Combine(Station, "master", start.ToString("yyyy"), start.ToString("MM-dd"), start.ToString("HHmmss"));
        Directory.CreateDirectory(Path.GetDirectoryName(stem)!);
        File.WriteAllBytes(stem + ".mp3", bytes);
        var merge = new MergeInfo([], [], Convert.ToHexStringLower(SHA256.HashData(bytes)), 1, 1);
        SegmentMetaStore.Write(stem + ".json", new SegmentMeta(
            1, "merged", "burst", start.ToString("HHmmss") + ".mp3", start, start.AddHours(1), bytes.Length, 1, 1.0,
            null, null, [], [], "hour-boundary", merge));
        return stem;
    }

    MergedPush Push(IRemoteStore store) => new(store, "peer1", Station, new ManualTimeProvider(T.AddHours(9)), NullLogger.Instance);

    PushState State() => JsonSerializer.Deserialize<PushState>(File.ReadAllText(Path.Combine(Station, MergedPush.StateFile)), JsonSerializerOptions.Web)!;

    [Fact]
    public void Each_merged_hour_is_uploaded_verified_and_receipted_oldest_first()
    {
        Hour(T.AddHours(1), "second hour");
        var first = Hour(T, "first hour");
        var store = new FolderStore(RemoteDir);

        var result = Push(store).Run(CancellationToken.None);

        Assert.Equal(2, result.Pushed);
        Assert.Empty(result.Problems);
        Assert.Equal(["2026/10-23/100000.mp3", "2026/10-23/100000.json", "2026/10-23/110000.mp3", "2026/10-23/110000.json"], store.Uploads);
        var receipt = PushReceipts.Read(Station, T)!;
        Assert.Equal(SegmentMetaStore.Read(first + ".json")!.Merge!.Sha256, receipt.Sha256);
        Assert.Equal("peer1", receipt.Peer);
        Assert.Equal("2026/10-23/100000.mp3", receipt.RemotePath);
        Assert.Equal("first hour".Length, receipt.Bytes);
        Assert.Equal(T.AddHours(9), receipt.PushedUtc);
        Assert.NotNull(PushReceipts.Read(Station, T.AddHours(1)));
        Assert.Equal(Path.Combine(Station, "pushed", "2026", "10-23", "100000.json"), PushReceipts.PathFor(Station, T));
        Assert.Equal(2, State().Pushed);
    }

    [Fact]
    public void A_hour_with_a_matching_receipt_is_not_uploaded_again()
    {
        Hour(T, "first hour");
        Push(new FolderStore(RemoteDir)).Run(CancellationToken.None);
        var store = new FolderStore(RemoteDir);

        var result = Push(store).Run(CancellationToken.None);

        Assert.Equal(0, result.Pushed);
        Assert.Empty(result.Problems);
        Assert.Empty(store.Uploads);
    }

    [Fact]
    public void A_remote_checksum_mismatch_writes_no_receipt_and_stops_the_run()
    {
        Hour(T, "first hour");
        Hour(T.AddHours(1), "second hour");
        var store = new FolderStore(RemoteDir) { Corrupt = p => p == "2026/10-23/100000.mp3" };

        var result = Push(store).Run(CancellationToken.None);

        Assert.Equal(0, result.Pushed);
        Assert.Single(result.Problems);
        Assert.Null(PushReceipts.Read(Station, T));
        Assert.Null(PushReceipts.Read(Station, T.AddHours(1)));
        Assert.DoesNotContain(store.Uploads, p => p.Contains("110000"));
        Assert.Single(State().Problems);
    }

    [Fact]
    public void An_upload_that_throws_writes_no_receipt_and_the_next_run_retries()
    {
        Hour(T, "first hour");
        var failing = new FolderStore(RemoteDir) { ThrowOn = p => p.EndsWith(".json", StringComparison.Ordinal) };

        var first = Push(failing).Run(CancellationToken.None);

        Assert.Equal(0, first.Pushed);
        Assert.Single(first.Problems);
        Assert.Null(PushReceipts.Read(Station, T));

        var healthy = new FolderStore(RemoteDir);
        var second = Push(healthy).Run(CancellationToken.None);

        // The .mp3 arrived on the first run and its checksum matches, so only the .json is sent again.
        Assert.Equal(1, second.Pushed);
        Assert.Empty(second.Problems);
        Assert.Equal(["2026/10-23/100000.json"], healthy.Uploads);
        Assert.NotNull(PushReceipts.Read(Station, T));
        Assert.Empty(Directory.GetFiles(RemoteDir, "*.replaced-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_local_mp3_that_does_not_match_its_sidecar_is_not_uploaded()
    {
        var stem = Hour(T, "first hour");
        File.AppendAllText(stem + ".mp3", "changed after the merge");
        Hour(T.AddHours(1), "second hour");
        var store = new FolderStore(RemoteDir);

        var result = Push(store).Run(CancellationToken.None);

        Assert.Equal(0, result.Pushed);
        var problem = Assert.Single(result.Problems);
        Assert.Contains("2026/10-23/100000.mp3", problem);
        Assert.Empty(store.Uploads);
        Assert.Null(PushReceipts.Read(Station, T));
        Assert.Null(PushReceipts.Read(Station, T.AddHours(1)));
    }

    [Fact]
    public void Pushing_the_same_hour_again_keeps_no_replaced_copies()
    {
        Hour(T, "first hour");
        Push(new FolderStore(RemoteDir)).Run(CancellationToken.None);
        Directory.Delete(Path.Combine(Station, "pushed"), recursive: true);
        var store = new FolderStore(RemoteDir);

        var result = Push(store).Run(CancellationToken.None);

        Assert.Equal(1, result.Pushed);
        Assert.Equal(["2026/10-23/100000.json"], store.Uploads);
        Assert.Empty(Directory.GetFiles(RemoteDir, "*.replaced-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_re_merged_hour_is_uploaded_again_and_its_receipt_replaced()
    {
        var stem = Hour(T, "first merge");
        Push(new FolderStore(RemoteDir)).Run(CancellationToken.None);
        var oldSha = PushReceipts.Read(Station, T)!.Sha256;
        Directory.Delete(Path.Combine(Station, "master"), recursive: true);
        Hour(T, "second, longer merge");
        var store = new FolderStore(RemoteDir);

        var result = Push(store).Run(CancellationToken.None);

        Assert.Equal(1, result.Pushed);
        Assert.Equal(2, store.Uploads.Count);
        var receipt = PushReceipts.Read(Station, T)!;
        Assert.NotEqual(oldSha, receipt.Sha256);
        Assert.Equal(SegmentMetaStore.Read(stem + ".json")!.Merge!.Sha256, receipt.Sha256);
        Assert.Equal("second, longer merge".Length, receipt.Bytes);
    }
}
