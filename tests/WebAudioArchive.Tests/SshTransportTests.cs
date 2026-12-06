using WebAudioArchive.Core.Sync;

namespace WebAudioArchive.Tests;

/// <summary>
/// The pull and push tasks run under a headless console, and their children never read input, so each gets an empty
/// stdin rather than the console. (A test host's own stdin is already at its end, so only the launch settings can be
/// tested here.)
/// </summary>
public sealed class SshTransportTests
{
    [Fact]
    public void Children_get_their_own_stdin_never_the_console()
    {
        var start = SshTransport.CreateStartInfo("ssh", ["-o", "BatchMode=yes", "host", "true"]);

        Assert.True(start.RedirectStandardInput);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);
        Assert.False(start.UseShellExecute);
        Assert.Equal(["-o", "BatchMode=yes", "host", "true"], start.ArgumentList);
    }

    [Fact]
    public void A_timed_out_attempt_is_retried_once_with_twice_the_time()
    {
        var limits = new List<TimeSpan>();
        var output = SshTransport.Retrying(limit =>
        {
            limits.Add(limit);
            if (limits.Count == 1) throw new CommandTimeoutException("ssh", limit);
            return "ok";
        }, TimeSpan.FromMinutes(2));

        Assert.Equal("ok", output);
        Assert.Equal([TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4)], limits);
    }

    [Fact]
    public void A_second_timeout_is_reported_not_retried_again()
    {
        var attempts = 0;
        var ex = Assert.Throws<CommandTimeoutException>(() => SshTransport.Retrying<string>(limit =>
        {
            attempts++;
            throw new CommandTimeoutException("ssh", limit);
        }, TimeSpan.FromMinutes(2)));

        Assert.Equal(2, attempts);
        Assert.IsAssignableFrom<IOException>(ex);
        Assert.Equal("ssh did not finish within 4 minutes (after one retry).", ex.Message);
    }

    [Fact]
    public void A_failure_that_is_not_a_timeout_is_never_retried()
    {
        var attempts = 0;
        Assert.Throws<IOException>(() => SshTransport.Retrying<string>(_ =>
        {
            attempts++;
            throw new IOException("ssh failed (255): Permission denied");
        }, TimeSpan.FromMinutes(2)));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public void A_child_that_reads_stdin_sees_its_end_at_once()
    {
        // sort and cat read stdin to its end, then exit 0 with nothing to print.
        var (program, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", new[] { "/c", "sort" })
            : ("cat", Array.Empty<string>());

        var output = SshTransport.Run(program, args, TimeSpan.FromSeconds(20));

        Assert.Equal("", output.Trim());
    }
}
