using System.Diagnostics;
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
        if (!HostPattern().IsMatch(host)) throw new ArgumentException($"'{host}' is not a host name or user@host.", nameof(host));
        if (!PathPattern().IsMatch(remoteMaster)) throw new ArgumentException($"'{remoteMaster}' is not an absolute path of plain names.", nameof(remoteMaster));
        _host = host;
        _master = remoteMaster.TrimEnd('/');
    }

    static readonly string[] SshOptions = ["-o", "BatchMode=yes", "-o", "ConnectTimeout=15", "-o", "ServerAliveInterval=15"];

    public IReadOnlyList<RemoteFile> List()
    {
        var output = Run("ssh", [.. SshOptions, _host, $"find '{_master}' -type f \\( -name '*.mp3' -o -name '*.json' \\) -printf '%P\\t%s\\n'"], ListTimeout);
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
        Run("scp", ["-q", "-B", "-o", "ConnectTimeout=15", $"{_host}:{_master}/{path}", localFile], DownloadTimeout);
    }

    static string Run(string program, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start) ?? throw new IOException($"{program} could not be started.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeout))
        {
            p.Kill(entireProcessTree: true);
            throw new IOException($"{program} did not finish within {timeout.TotalMinutes:0} minutes.");
        }

        if (p.ExitCode != 0) throw new IOException($"{program} failed ({p.ExitCode}): {stderr.Result.Trim()}");
        return stdout.Result;
    }

    [GeneratedRegex(@"^([A-Za-z0-9._-]+@)?[A-Za-z0-9.-]+$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^/[A-Za-z0-9._/-]+$")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"^\d{4}/\d{2}-\d{2}/\d{6}(-\d+)?\.(mp3|json)$")]
    private static partial Regex SegmentPath();
}
