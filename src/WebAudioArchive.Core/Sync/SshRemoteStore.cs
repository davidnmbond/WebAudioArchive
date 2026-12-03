using System.Text.Json;
using System.Text.RegularExpressions;

namespace WebAudioArchive.Core.Sync;

/// <summary>
/// The peer's merged master folder over SSH, with the system's own ssh and scp (key authentication only, no prompts).
/// Remote paths are built only from a validated hour file name and the configured folder, never from remote output.
/// Every failure of ssh or scp is an <see cref="IOException"/>.
/// </summary>
public sealed partial class SshRemoteStore : IRemoteStore
{
    static readonly TimeSpan ChecksumTimeout = TimeSpan.FromMinutes(5);
    static readonly TimeSpan UploadTimeout = TimeSpan.FromMinutes(15);
    static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(2);

    const string Missing = "MISSING";

    readonly string _host;
    readonly string _master;

    public SshRemoteStore(string host, string remoteMergedMaster)
    {
        SshTransport.RequireHost(host);
        _host = host;
        _master = SshTransport.RequireAbsolutePath(remoteMergedMaster, nameof(remoteMergedMaster));
    }

    public string? Sha256(string relativePath)
    {
        var remote = RemotePath(relativePath);
        var output = Ssh($"if [ -f '{remote}' ]; then sha256sum '{remote}'; else echo {Missing}; fi", ChecksumTimeout).Trim();
        if (output == Missing) return null;
        var digest = output.Length >= 64 ? output[..64] : "";
        if (!DigestPattern().IsMatch(digest) || (output.Length > 64 && !char.IsWhiteSpace(output[64])))
            throw new IOException("sha256sum gave an unexpected answer.");

        return digest;
    }

    public void Upload(string localFile, string relativePath)
    {
        var remote = RemotePath(relativePath);
        var temporary = remote + ".push-tmp";
        var directory = remote[..remote.LastIndexOf('/')];
        Ssh($"mkdir -p '{directory}'", CommandTimeout);
        SshTransport.Run("scp", ["-q", "-B", "-o", "ConnectTimeout=15", localFile, $"{_host}:{temporary}"], UploadTimeout);
        Ssh(InstallCommand(remote, temporary), CommandTimeout);
    }

    /// <summary>
    /// The shell command that renames an uploaded temporary file into place. A .json replaces the old one in place. An
    /// .mp3 moves an existing copy aside to &lt;name&gt;.replaced-&lt;utc&gt; only when its bytes differ, removing older
    /// .replaced-* copies first, so at most one is kept per file. Both paths are already validated (no quotes).
    /// </summary>
    internal static string InstallCommand(string remote, string temporary)
    {
        var install = $"mv -f '{temporary}' '{remote}'";
        if (!remote.EndsWith(".mp3", StringComparison.Ordinal)) return install;
        return $"if [ -e '{remote}' ] && ! cmp -s '{remote}' '{temporary}'; "
            + $"then rm -f '{remote}'.replaced-* && mv '{remote}' \"{remote}.replaced-$(date -u +%Y%m%dT%H%M%SZ)\"; fi "
            + $"&& {install}";
    }

    string Ssh(string command, TimeSpan timeout) =>
        SshTransport.Run("ssh", [.. SshTransport.SshOptions, _host, command], timeout);

    string RemotePath(string relativePath)
    {
        if (!HourFilePath().IsMatch(relativePath)) throw new ArgumentException($"'{relativePath}' is not an hour file path.", nameof(relativePath));
        return $"{_master}/{relativePath}";
    }

    [GeneratedRegex(@"^\d{4}/\d{2}-\d{2}/\d{6}\.(mp3|json)$")]
    private static partial Regex HourFilePath();

    [GeneratedRegex(@"^[0-9a-f]{64}$")]
    private static partial Regex DigestPattern();
}

/// <summary>
/// What <c>--push</c> reads from its JSON file (kept out of the repository): the peer host (user@host, key
/// authentication), the peer's name as written in receipts, the peer's merged master folder, and this PC's merged station
/// folder.
/// </summary>
public sealed record PushConfig(string Host, string Peer, string RemoteMergedMaster, string MergedStationDir)
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static PushConfig Load(string path)
    {
        var c = JsonSerializer.Deserialize<PushConfig>(File.ReadAllText(path), Json) ?? throw new InvalidDataException($"{path} is empty.");
        var missing = new[]
        {
            (c.Host, "host"), (c.Peer, "peer"), (c.RemoteMergedMaster, "remoteMergedMaster"), (c.MergedStationDir, "mergedStationDir"),
        }.Where(f => string.IsNullOrWhiteSpace(f.Item1)).Select(f => f.Item2).ToList();
        if (missing.Count > 0) throw new InvalidDataException($"{path} needs {string.Join(", ", missing)}.");

        return c;
    }
}
