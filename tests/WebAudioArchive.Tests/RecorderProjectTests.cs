using WebAudioArchive.Tests.Support;

namespace WebAudioArchive.Tests;

/// <summary>The recorders are their own compose project, so building or restarting anything else can never recreate them (issue #102).</summary>
public class RecorderProjectTests
{
    const string RecordersFile = "docker/docker-compose.recorders.yml";
    static readonly Dictionary<string, string> Recorders = RepoFiles.ComposeServices(RecordersFile);
    static readonly Dictionary<string, string> Main = RepoFiles.ComposeServices("docker/docker-compose.yml");

    [Fact]
    public void Recorders_live_only_in_their_own_project()
    {
        Assert.Equal(new[] { "recorder-a" }, Recorders.Keys.Order(StringComparer.Ordinal));
        Assert.Matches("(?m)^name: waa-recorders\r?$", RepoFiles.Read(RecordersFile));
        Assert.False(Main.ContainsKey("recorder-a"));
        Assert.False(Main.ContainsKey("recorder-b"));
        foreach (var name in Recorders.Keys)
        {
            Assert.Contains("waa.role: recorder", Recorders[name]);
            Assert.Contains("restart: always", RepoFiles.Read(RecordersFile));
        }
    }

    [Fact]
    public void Recorder_b_runs_on_another_host_in_its_own_project_and_is_published_only_on_an_address_named_there()
    {
        // Owner decision 2026-10-23: A and B in one Docker were both stopped for 48 h by one Docker Desktop update, so B
        // runs on pdl-rune-02. This PC pulls B's closed segments into data/b (WebAudioArchive.Worker --pull).
        const string file = "docker/docker-compose.recorder-b-remote.yml";
        var text = RepoFiles.Read(file);
        var services = RepoFiles.ComposeServices(file);
        var b = services["recorder-b"];

        Assert.Equal(new[] { "recorder-b" }, services.Keys);
        Assert.Matches("(?m)^name: waa-recorder-b\r?$", text);
        Assert.Contains("container_name: waa-recorder-b", b);
        Assert.Contains("restart: always", text);
        Assert.Contains("waa.role: recorder", b);
        Assert.Contains("dockerfile: docker/Dockerfile", text);
        Assert.Contains("WAA_INSTANCE_ID: ${WAA_INSTANCE_ID:-rune-02}-b", b);
        Assert.Contains("/b:/data", b);
        Assert.Contains("../config:/config:ro", b);
        // Published on the LAN address the operator names, never on every interface by default.
        Assert.Contains("\"${WAA_PUBLISH_IP:?", b);
        Assert.DoesNotContain("0.0.0.0", b);
        Assert.Contains(":8081:8080\"", b);

        Assert.Contains("WAA_RECORDER_HEALTH: a=http://recorder-a:8080/healthz,b=${WAA_RECORDER_B_HEALTH:-http://recorder-b:8080/healthz}", Main["web"]);
        // The remote host's LAN address lives in the git-ignored docker/.env, never in this public file.
        Assert.DoesNotContain("192.168.", Main["web"]);
    }

    [Fact]
    public void The_runbook_moves_a_into_the_recorders_project_then_cuts_b_over_to_the_remote_host()
    {
        var ops = RepoFiles.Read("docs/operations.md");

        Assert.Contains("docker compose -f docker/docker-compose.recorder-b-remote.yml up -d --build recorder-b", ops);
        Assert.Contains("docker stop waa-recorder-b", ops);
        Assert.Contains("--pull", ops);
        Assert.Contains("cutoverUtc", ops);
        Assert.Contains("sync.json", ops);
        Assert.DoesNotContain("up -d --build recorder-a recorder-b", ops);
    }

    [Fact]
    public void The_consolidator_never_builds_the_recorder_image_and_cannot_restart_a_recorder()
    {
        var c = Main["consolidator"];

        Assert.DoesNotContain("build:", c);
        Assert.DoesNotContain("depends_on", c);
        Assert.Contains("image: webaudioarchive:local", c);
        Assert.Contains("[\"--consolidate\"]", c);
        // Plan 6 phase 1: release mode with the rollout's timings (docs/operations.md, "Phase 1: push and release").
        Assert.Contains("WAA_CONSOLIDATE_MODE: release", c);
        Assert.Contains("WAA_MIN_AGE_MINUTES: \"15\"", c);
        Assert.Contains("WAA_HOLD_DAYS: \"0\"", c);
        Assert.Contains("WAA_MAX_UNPUSHED_HOURS: \"12\"", c);
        Assert.Contains("WAA_PEER_WAIT_MINUTES: \"120\"", c);
        Assert.Contains("WAA_SOURCES: a=/data/a,b=/data/b", c);
        // Owner decision: analysis is not required until the analysis service runs (issue #111); the read-only mount
        // stays so switching it on is one line.
        Assert.Contains("WAA_ANALYSIS: \"\"", c);
        Assert.DoesNotContain("WAA_ANALYSIS: /data/analysis", c);
        Assert.Contains("/analysis:/data/analysis:ro", c);
        Assert.Contains("\"127.0.0.1:8096:8080\"", c);
        foreach (var (name, block) in Main)
            Assert.DoesNotContain("waa.role: recorder", block, StringComparison.Ordinal);
    }

    [Fact]
    public void The_docs_rebuild_the_consolidator_through_the_recorders_file_and_never_with_build()
    {
        var ops = RepoFiles.Read("docs/operations.md");

        // The consolidator has no build, so --build on it keeps the old image: the shared image is built from the
        // recorders file (which leaves the running recorders alone) and the consolidator is then recreated from it.
        Assert.Matches(
            @"docker compose -f docker/docker-compose\.recorders\.yml build recorder-a\r?\n\s*docker compose -f docker/docker-compose\.yml up -d consolidator\r?\n",
            ops);

        foreach (var (file, text) in new[] { ("docs/operations.md", ops), ("docker/docker-compose.yml", RepoFiles.Read("docker/docker-compose.yml")) })
            foreach (var line in text.Split('\n'))
                Assert.False(line.Contains("docker compose", StringComparison.Ordinal) && line.Contains("--build", StringComparison.Ordinal) && line.Contains("consolidator", StringComparison.Ordinal),
                    $"{file}: '{line.Trim()}' builds nothing for the consolidator, which has no build");

        Assert.Matches(@"data/merged[^\n]*\n?[^\n]*1654|1654[^\n]*\n?[^\n]*data/merged", ops);
    }

    [Fact]
    public void Web_and_consolidator_reach_the_recorders_over_the_shared_network()
    {
        Assert.Matches("(?m)^networks:\r?$", RepoFiles.Read(RecordersFile));
        Assert.Contains("name: waa", RepoFiles.Read(RecordersFile));
        foreach (var name in Recorders.Keys) Assert.Contains("- waa", Recorders[name]);

        var main = RepoFiles.Read("docker/docker-compose.yml");
        Assert.Matches("(?ms)^networks:\r?\n  waa:\r?\n    external: true", main);
        Assert.Contains("- waa", Main["web"]);
        Assert.Contains("- waa", Main["consolidator"]);
        Assert.Contains("WAA_MERGED: /data/merged", Main["web"]);
        Assert.Contains("WAA_CONSOLIDATOR: http://consolidator:8080", Main["web"]);
    }
}
