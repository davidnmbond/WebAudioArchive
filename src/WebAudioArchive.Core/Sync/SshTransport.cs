using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace WebAudioArchive.Core.Sync;

/// <summary>
/// What the SSH-backed stores share: the host and path patterns, the ssh options and a runner for the system's own
/// ssh and scp (key authentication only, no prompts). Every failure to run a program is an <see cref="IOException"/>.
/// </summary>
internal static partial class SshTransport
{
    public static readonly string[] SshOptions = ["-o", "BatchMode=yes", "-o", "ConnectTimeout=15", "-o", "ServerAliveInterval=15"];

    /// <summary>A host name or user@host of plain characters. Neither part may begin with '-', which ssh or scp would read as an option.</summary>
    public static void RequireHost(string host)
    {
        if (!HostPattern().IsMatch(host)) throw new ArgumentException($"'{host}' is not a host name or user@host.", nameof(host));
    }

    public static string RequireAbsolutePath(string path, string paramName)
    {
        if (!PathPattern().IsMatch(path)) throw new ArgumentException($"'{path}' is not an absolute path of plain names.", paramName);
        return path.TrimEnd('/');
    }

    /// <summary>
    /// Every stream is redirected, stdin included: <see cref="Run"/> closes it at once, so a child that reads stdin sees
    /// its end, as `ssh -n` would, and never waits on the task's console. (This is hygiene, not the cure for the pull
    /// and push timeouts of December 2026: those were ssh starved of CPU on an overloaded PC, with or without stdin.)
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(string program, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) start.ArgumentList.Add(a);
        return start;
    }

    public static string Run(string program, IReadOnlyList<string> args, TimeSpan timeout)
    {
        var start = CreateStartInfo(program, args);
        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception ex)
        {
            throw new IOException($"{program} could not be started: {ex.Message}", ex);
        }

        using var p = process ?? throw new IOException($"{program} could not be started.");
        p.StandardInput.Close();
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

    [GeneratedRegex(@"^([A-Za-z0-9._][A-Za-z0-9._-]*@)?[A-Za-z0-9.][A-Za-z0-9.-]*$")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"^/[A-Za-z0-9._/-]+$")]
    private static partial Regex PathPattern();
}
