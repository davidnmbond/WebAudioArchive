using WebAudioArchive.Worker.Consolidation;

namespace WebAudioArchive.Tests;

/// <summary>The consolidator's timings and mode are settings, with today's values as the defaults.</summary>
public sealed class ConsolidatorSettingsTests
{
    static (ConsolidatorSettings? Settings, IReadOnlyList<string> Errors) Read(params (string Key, string Value)[] env)
    {
        var values = new Dictionary<string, string> { ["WAA_STATION"] = "burst" };
        foreach (var (key, value) in env) values[key] = value;
        return ConsolidatorSettings.Read(key => values.GetValueOrDefault(key));
    }

    [Fact]
    public void Defaults_keep_todays_behaviour()
    {
        var (settings, errors) = Read();

        Assert.Empty(errors);
        Assert.NotNull(settings);
        Assert.Equal(TimeSpan.FromMinutes(1440), settings.MinAge);
        Assert.Equal(TimeSpan.FromMinutes(60), settings.Interval);
        Assert.Equal(0, settings.MaxHoursPerPass);
        Assert.Equal(TimeSpan.FromDays(7), settings.HoldPeriod);
        Assert.Equal(12, settings.MaxUnpushedHours);
        Assert.Equal(TimeSpan.FromMinutes(120), settings.PeerWait);
        Assert.False(settings.WaitsForPeer, "with the default 24-hour minimum age, hours do not wait for the peer pull");
        Assert.Equal(ConsolidatorSettings.MergeMode, settings.Mode);
        Assert.False(settings.Holds);
        Assert.False(settings.Releases);
    }

    [Fact]
    public void The_timings_are_read_from_the_environment()
    {
        var (settings, errors) = Read(
            ("WAA_MIN_AGE_MINUTES", "15"), ("WAA_INTERVAL_MINUTES", "5"), ("WAA_MAX_HOURS_PER_PASS", "3"),
            ("WAA_HOLD_DAYS", "0"), ("WAA_MAX_UNPUSHED_HOURS", "2"), ("WAA_PEER_WAIT_MINUTES", "30"));

        Assert.Empty(errors);
        Assert.NotNull(settings);
        Assert.Equal(TimeSpan.FromMinutes(15), settings.MinAge);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.Interval);
        Assert.Equal(3, settings.MaxHoursPerPass);
        Assert.Equal(TimeSpan.Zero, settings.HoldPeriod);
        Assert.Equal(2, settings.MaxUnpushedHours);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.PeerWait);
        Assert.True(settings.WaitsForPeer);
    }

    [Theory]
    [InlineData("WAA_INTERVAL_MINUTES", "1440")]
    [InlineData("WAA_HOLD_DAYS", "3650")]
    [InlineData("WAA_MIN_AGE_MINUTES", "10080")]
    [InlineData("WAA_PEER_WAIT_MINUTES", "10080")]
    public void The_upper_bounds_are_allowed(string key, string value)
    {
        var (settings, errors) = Read((key, value));

        Assert.Empty(errors);
        Assert.NotNull(settings);
    }

    [Theory]
    [InlineData("WAA_INTERVAL_MINUTES", "1441")]
    [InlineData("WAA_HOLD_DAYS", "3651")]
    [InlineData("WAA_MIN_AGE_MINUTES", "10081")]
    [InlineData("WAA_PEER_WAIT_MINUTES", "10081")]
    [InlineData("WAA_PEER_WAIT_MINUTES", "-1")]
    [InlineData("WAA_PEER_WAIT_MINUTES", "2h")]
    public void A_number_above_its_upper_bound_or_an_unusable_peer_wait_is_an_error_naming_the_setting(string key, string value)
    {
        var (settings, errors) = Read((key, value));

        Assert.Null(settings);
        Assert.Contains(errors, e => e.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void Release_mode_parses_and_holds()
    {
        var (settings, errors) = Read(("WAA_CONSOLIDATE_MODE", "release"), ("WAA_ANALYSIS", ""));

        Assert.Empty(errors);
        Assert.NotNull(settings);
        Assert.Equal(ConsolidatorSettings.ReleaseMode, settings.Mode);
        Assert.True(settings.Holds);
        Assert.True(settings.Releases);
    }

    [Fact]
    public void Hold_mode_holds_but_does_not_release()
    {
        var (settings, _) = Read(("WAA_CONSOLIDATE_MODE", "hold"));

        Assert.NotNull(settings);
        Assert.True(settings.Holds);
        Assert.False(settings.Releases);
    }

    [Fact]
    public void Release_mode_with_analysis_is_an_error()
    {
        var (settings, errors) = Read(("WAA_CONSOLIDATE_MODE", "release"), ("WAA_ANALYSIS", "/data/analysis"));

        Assert.Null(settings);
        Assert.Contains("release mode deletes originals that analysis reads; set WAA_ANALYSIS empty until analysis reads merged hours (spec 4.5)", errors);
    }

    [Theory]
    [InlineData("WAA_INTERVAL_MINUTES", "0")]
    [InlineData("WAA_INTERVAL_MINUTES", "-5")]
    [InlineData("WAA_MAX_HOURS_PER_PASS", "-1")]
    [InlineData("WAA_MIN_AGE_MINUTES", "-1")]
    [InlineData("WAA_HOLD_DAYS", "-1")]
    [InlineData("WAA_MAX_UNPUSHED_HOURS", "-1")]
    [InlineData("WAA_MIN_AGE_MINUTES", "soon")]
    [InlineData("WAA_HOLD_DAYS", "1.5")]
    public void An_unusable_number_is_an_error_naming_the_setting(string key, string value)
    {
        var (settings, errors) = Read((key, value));

        Assert.Null(settings);
        Assert.Contains(errors, e => e.Contains(key));
    }
}
