namespace WebAudioArchive.Worker.Consolidation;

/// <summary>One recorder's data root, as its id (the id analysis uses: a or b) and the folder its station folders are in.</summary>
public sealed record ConsolidatorSource(string Id, string Root);

/// <summary>
/// The consolidator's settings (issue #104), read from WAA_STATION, WAA_SOURCES (a=/data/a,b=/data/b), WAA_MERGED,
/// WAA_ANALYSIS (empty means analysis is not waited for), WAA_CONSOLIDATE_MODE (merge, hold or release), WAA_PORT, and the
/// timings WAA_MIN_AGE_MINUTES, WAA_INTERVAL_MINUTES, WAA_MAX_HOURS_PER_PASS, WAA_HOLD_DAYS, WAA_MAX_UNPUSHED_HOURS and
/// WAA_PEER_WAIT_MINUTES. <see cref="PeerWait"/> applies only while <see cref="MinAge"/> is under
/// <see cref="PeerWaitBelowMinAge"/>: an hour then waits until recorder B's pull (its sync.json) is caught up to the
/// hour's end, or until <see cref="PeerWait"/> after the hour's end.
/// </summary>
public sealed record ConsolidatorSettings(
    string Station, ConsolidatorSource A, ConsolidatorSource B, string MergedRoot, string? AnalysisRoot, string Mode, string Port,
    TimeSpan MinAge, TimeSpan Interval, int MaxHoursPerPass, TimeSpan HoldPeriod, int MaxUnpushedHours, TimeSpan PeerWait)
{
    /// <summary>With a minimum age of this or more, hours do not wait for the peer pull (today's behaviour).</summary>
    public static readonly TimeSpan PeerWaitBelowMinAge = TimeSpan.FromHours(24);

    /// <summary>Whether merging waits for recorder B's pull: only while the minimum age is under 24 hours.</summary>
    public bool WaitsForPeer => MinAge < PeerWaitBelowMinAge;

    public const string MergeMode = "merge";
    public const string HoldMode = "hold";
    public const string ReleaseMode = "release";

    public IReadOnlyList<ConsolidatorSource> Sources => [A, B];

    public bool Holds => Mode is HoldMode or ReleaseMode;

    public bool Releases => Mode == ReleaseMode;

    /// <summary>&lt;merged&gt;/&lt;station&gt;: where failures.json and deletions.jsonl live.</summary>
    public string MergedStationDir => Path.Combine(MergedRoot, Station);

    /// <summary>&lt;merged&gt;/&lt;station&gt;/master: the merged hours.</summary>
    public string MergedMasterDir => Path.Combine(MergedStationDir, "master");

    /// <summary>The settings, or the reasons they cannot be used. <paramref name="get"/> returns null for a setting that is not set.</summary>
    public static (ConsolidatorSettings? Settings, IReadOnlyList<string> Errors) Read(Func<string, string?> get)
    {
        var errors = new List<string>();
        var station = get("WAA_STATION")?.Trim();
        if (string.IsNullOrEmpty(station)) errors.Add("WAA_STATION is required");
        else if (station.IndexOfAny(['/', '\\']) >= 0 || station is "." or "..") errors.Add($"WAA_STATION '{station}' is not a station id");

        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in (get("WAA_SOURCES") ?? "a=/data/a,b=/data/b").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            var id = eq > 0 ? part[..eq].Trim() : "";
            var root = eq > 0 ? part[(eq + 1)..].Trim() : "";
            if (id.Length == 0 || root.Length == 0) errors.Add($"WAA_SOURCES entry '{part}' is not id=path");
            else if (!sources.TryAdd(id, root)) errors.Add($"WAA_SOURCES names recorder '{id}' twice");
        }

        // The merge counts frames from recorder a, and analysis names its jobs by these ids, so they must be a and b.
        if (sources.Count != 2 || !sources.ContainsKey("a") || !sources.ContainsKey("b"))
            errors.Add("WAA_SOURCES must name exactly the recorders a and b, as analysis does (a=/data/a,b=/data/b)");

        var merged = get("WAA_MERGED") ?? "/data/merged";
        if (string.IsNullOrWhiteSpace(merged)) errors.Add("WAA_MERGED must not be empty");

        var analysis = get("WAA_ANALYSIS") ?? "/data/analysis";
        var mode = (get("WAA_CONSOLIDATE_MODE") ?? MergeMode).Trim().ToLowerInvariant();
        if (mode.Length == 0) mode = MergeMode;
        if (mode is not (MergeMode or HoldMode or ReleaseMode)) errors.Add($"WAA_CONSOLIDATE_MODE '{mode}' must be merge, hold or release");
        if (mode == ReleaseMode && !string.IsNullOrWhiteSpace(analysis))
            errors.Add("release mode deletes originals that analysis reads; set WAA_ANALYSIS empty until analysis reads merged hours (spec 4.5)");

        var port = get("WAA_PORT") ?? "8080";
        var minAge = Whole(get, "WAA_MIN_AGE_MINUTES", 1440, errors, max: 10080);
        var interval = Whole(get, "WAA_INTERVAL_MINUTES", 60, errors, max: 1440);
        if (interval == 0) errors.Add("WAA_INTERVAL_MINUTES must be at least 1");
        var maxHours = Whole(get, "WAA_MAX_HOURS_PER_PASS", 0, errors);
        var holdDays = Whole(get, "WAA_HOLD_DAYS", 7, errors, max: 3650);
        var maxUnpushed = Whole(get, "WAA_MAX_UNPUSHED_HOURS", 12, errors);
        var peerWait = Whole(get, "WAA_PEER_WAIT_MINUTES", 120, errors, max: 10080);
        if (errors.Count > 0) return (null, errors);

        return (new ConsolidatorSettings(
            station!,
            new ConsolidatorSource("a", sources["a"]),
            new ConsolidatorSource("b", sources["b"]),
            merged,
            string.IsNullOrWhiteSpace(analysis) ? null : analysis,
            mode,
            port,
            TimeSpan.FromMinutes(minAge), TimeSpan.FromMinutes(interval), maxHours, TimeSpan.FromDays(holdDays), maxUnpushed,
            TimeSpan.FromMinutes(peerWait)), errors);
    }

    /// <summary>
    /// A whole number of at least 0, and at most <paramref name="max"/> when one is given, from a setting, or
    /// <paramref name="fallback"/> when it is not set; adds an error naming the setting otherwise.
    /// </summary>
    static int Whole(Func<string, string?> get, string name, int fallback, List<string> errors, int? max = null)
    {
        var text = get(name)?.Trim();
        if (string.IsNullOrEmpty(text)) return fallback;
        if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value))
        {
            errors.Add($"{name} '{text}' must be a whole number of at least 0");
            return fallback;
        }

        if (max is { } most && value > most)
        {
            errors.Add($"{name} '{text}' must be at most {most}");
            return fallback;
        }

        return value;
    }
}
