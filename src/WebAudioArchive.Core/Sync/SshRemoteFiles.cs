using System.Globalization;
using System.Text.RegularExpressions;

namespace WebAudioArchive.Core.Sync;

/// <summary>
/// The remote recorder's station master folder over SSH, with the system's own ssh and scp (key authentication only,
/// no prompts). Nothing taken from the remote is used in a command line unless it is a plain segment name.
/// </summary>
public sealed partial class SshRemoteFiles : IRemoteFiles
{
    static readonly TimeSpan ListTimeout = TimeSpan.FromMinutes(2);
    static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    readonly string _host;
    readonly string _master;

    public SshRemoteFiles(string host, string remoteMaster)
    {
        SshTransport.RequireHost(host);
        _host = host;
        _master = SshTransport.RequireAbsolutePath(remoteMaster, nameof(remoteMaster));
    }

    public IReadOnlyList<RemoteFile> List()
    {
        var output = SshTransport.Run("ssh", [.. SshTransport.SshOptions, _host, $"find '{_master}' -type f \\( -name '*.mp3' -o -name '*.json' \\) -printf '%P\\t%s\\n'"], ListTimeout);
        var files = new List<RemoteFile>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tab = line.LastIndexOf('\t');
            if (tab > 0 && long.TryParse(line[(tab + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                files.Add(new RemoteFile(line[..tab], size));
        }

        return files;
    }

    public void Download(string path, string localFile)
    {
        if (!SegmentPath().IsMatch(path)) throw new ArgumentException($"'{path}' is not a segment file name.", nameof(path));
        SshTransport.Run("scp", ["-q", "-B", "-o", "ConnectTimeout=15", $"{_host}:{_master}/{path}", localFile], DownloadTimeout);
    }

    [GeneratedRegex(@"^\d{4}/\d{2}-\d{2}/\d{6}(-\d+)?\.(mp3|json)$")]
    private static partial Regex SegmentPath();
}
