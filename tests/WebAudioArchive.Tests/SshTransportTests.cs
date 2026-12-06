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
