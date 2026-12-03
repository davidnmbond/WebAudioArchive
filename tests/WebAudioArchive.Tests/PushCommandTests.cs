using WebAudioArchive.Core.Sync;
using WebAudioArchive.Worker;

namespace WebAudioArchive.Tests;

/// <summary>--push: its config file and the checks the SSH store makes before anything reaches a command line. No network.</summary>
public sealed class PushCommandTests : IDisposable
{
    readonly string _root = Directory.CreateTempSubdirectory("waa-push-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    string Write(string json)
    {
        var path = Path.Combine(_root, "push-config.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void The_config_round_trips()
    {
        var c = PushConfig.Load(Write("""{ "host": "user@example-host", "peer": "example-peer", "remoteMergedMaster": "/srv/waa/merged/burst/master", "mergedStationDir": "C:/data/merged/burst" }"""));

        Assert.Equal(new PushConfig("user@example-host", "example-peer", "/srv/waa/merged/burst/master", "C:/data/merged/burst"), c);
    }

    [Theory]
    [InlineData("""{ "peer": "p", "remoteMergedMaster": "/srv/m", "mergedStationDir": "C:/d" }""", "host")]
    [InlineData("""{ "host": "h", "remoteMergedMaster": "/srv/m", "mergedStationDir": "C:/d" }""", "peer")]
    [InlineData("""{ "host": "h", "peer": "p", "mergedStationDir": "C:/d" }""", "remoteMergedMaster")]
    [InlineData("""{ "host": "h", "peer": "p", "remoteMergedMaster": "/srv/m", "mergedStationDir": " " }""", "mergedStationDir")]
    public void A_missing_field_is_named(string json, string field) =>
        Assert.Contains(field, Assert.Throws<InvalidDataException>(() => PushConfig.Load(Write(json))).Message);

    [Theory]
    [InlineData("example-host; rm -rf /", "/srv/m")]
    [InlineData("example host", "/srv/m")]
    [InlineData("example-host", "/srv/m'; rm -rf / '")]
    [InlineData("example-host", "relative/path")]
    [InlineData("-oProxyCommand", "/srv/m")]
    [InlineData("-v", "/srv/m")]
    [InlineData("-user@example-host", "/srv/m")]
    [InlineData("user@-example-host", "/srv/m")]
    public void The_store_refuses_hosts_and_paths_that_are_not_plain(string host, string master) =>
        Assert.Throws<ArgumentException>(() => new SshRemoteStore(host, master));

    [Fact]
    public void A_host_beginning_with_a_dash_is_refused_by_every_ssh_store()
    {
        Assert.Throws<ArgumentException>(() => new SshRemoteStore("-example-host", "/srv/m"));
        Assert.Throws<ArgumentException>(() => new SshRemoteFiles("-example-host", "/srv/m"));
    }

    [Fact]
    public void An_uploaded_mp3_moves_a_differing_copy_aside_keeping_only_the_newest()
    {
        var command = SshRemoteStore.InstallCommand("/srv/m/2026/12-01/100000.mp3", "/srv/m/2026/12-01/100000.mp3.push-tmp");

        Assert.Equal(
            "if [ -e '/srv/m/2026/12-01/100000.mp3' ] && ! cmp -s '/srv/m/2026/12-01/100000.mp3' '/srv/m/2026/12-01/100000.mp3.push-tmp'; "
            + "then rm -f '/srv/m/2026/12-01/100000.mp3'.replaced-* && mv '/srv/m/2026/12-01/100000.mp3' \"/srv/m/2026/12-01/100000.mp3.replaced-$(date -u +%Y%m%dT%H%M%SZ)\"; fi "
            + "&& mv -f '/srv/m/2026/12-01/100000.mp3.push-tmp' '/srv/m/2026/12-01/100000.mp3'",
            command);
    }

    [Fact]
    public void An_uploaded_json_replaces_the_old_one_in_place()
    {
        var command = SshRemoteStore.InstallCommand("/srv/m/2026/12-01/100000.json", "/srv/m/2026/12-01/100000.json.push-tmp");

        Assert.Equal("mv -f '/srv/m/2026/12-01/100000.json.push-tmp' '/srv/m/2026/12-01/100000.json'", command);
        Assert.DoesNotContain("replaced", command, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../2026/12-01/100000.mp3")]
    [InlineData("2026/12-01/100000.mp3; rm -rf /")]
    [InlineData("2026/12-01/100000.wav")]
    [InlineData("/2026/12-01/100000.mp3")]
    public void The_store_refuses_a_relative_path_that_is_not_an_hour_file(string relative)
    {
        var store = new SshRemoteStore("user@example-host", "/srv/waa/merged/burst/master");

        Assert.Throws<ArgumentException>(() => store.Sha256(relative));
        Assert.Throws<ArgumentException>(() => store.Upload("local.mp3", relative));
    }

    [Fact]
    public void Push_without_exactly_one_config_is_a_usage_error()
    {
        Assert.Equal(2, PushCommand.Run([]));
        Assert.Equal(2, PushCommand.Run(["--push"]));
        Assert.Equal(2, PushCommand.Run(["--push", "a", "b"]));
    }

    [Fact]
    public void Push_with_an_unreadable_config_is_a_usage_error() =>
        Assert.Equal(2, PushCommand.Run(["--push", Path.Combine(_root, "missing.json")]));

    [Fact]
    public void Only_the_push_flag_requests_it()
    {
        Assert.True(PushCommand.Requested(["--push", "x"]));
        Assert.False(PushCommand.Requested(["--pull", "x"]));
        Assert.False(PushCommand.Requested([]));
    }
}
