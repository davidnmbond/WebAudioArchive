using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WebAudioArchive.Web.Consolidation;

/// <summary>One hour the consolidator could not merge, and why.</summary>
public sealed record ConsolidatorFailure(DateTimeOffset HourUtc, string Reason);

/// <summary>
/// What the consolidator's /healthz reports (issue #104). MinAgeMinutes is the consolidator's configured minimum age;
/// null from a consolidator too old to report it.
/// </summary>
public sealed record ConsolidatorHealth(
    string Station,
    string Mode,
    DateTimeOffset? LastMergedHourUtc,
    int BacklogHours,
    int WaitingForAnalysis,
    IReadOnlyList<ConsolidatorFailure> Failures,
    int Held,
    int Ready,
    int HeldFailed,
    long DeletedBytes,
    DateTimeOffset? LastRunUtc,
    string? LastError,
    DateTimeOffset? OldestWaitingHourUtc = null,
    int Refused = 0,
    IReadOnlyList<RefusedOriginal>? RefusedOriginals = null,
    int? MinAgeMinutes = null);

/// <summary>An original whose hours are merged but that the consolidator refused to hold, and why.</summary>
public sealed record RefusedOriginal(string Recorder, string File, string Reason);

/// <summary>A held original that is ready to delete: recorder id and the file under held/ (yyyy/MM-dd/HHmmss.mp3, or HHmmss-n.mp3 after a restart).</summary>
public sealed partial record HeldItem(string Recorder, string File, long Bytes, DateTimeOffset? HeldUtc, DateTimeOffset? CheckedUtc)
{
    [GeneratedRegex(@"^(\d{4})/(\d{2})-(\d{2})/(\d{2})(\d{2})(\d{2})(?:-\d+)?\.mp3$")]
    private static partial Regex FilePattern();

    /// <summary>The UTC start of the segment, read from its file name; null when the name is not of that form.</summary>
    public DateTimeOffset? StartUtc => FilePattern().Match(File) is { Success: true } m
        ? new DateTimeOffset(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture), TimeSpan.Zero)
        : null;

    public string RecorderLabel => Recorder.ToUpperInvariant();
}

/// <summary>One requested deletion: deleted, or the reason the consolidator refused it.</summary>
public sealed record DeletionResult(string? Recorder, string? File, bool Deleted, string? Reason);

public sealed class ConsolidatorException(string message) : Exception(message);

public static class ByteText
{
    public static string Humanize(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }

        return i == 0 ? $"{bytes} B" : string.Create(CultureInfo.InvariantCulture, $"{v:0.0} {units[i]}");
    }
}

/// <summary>
/// Reads the consolidator's HTTP API (WAA_CONSOLIDATOR) and sends it confirmed deletions. The consolidator decides
/// whether each deletion is allowed; this only passes on what a manager confirmed.
/// </summary>
public sealed class ConsolidatorClient(WebSettings settings, IHttpClientFactory http)
{
    public const string HttpClientName = "consolidator";

    /// <summary>Deletions have their own client: the consolidator re-hashes every held original before deleting, which takes far longer than a health read.</summary>
    public const string DeletionsHttpClientName = "consolidator-deletions";

    /// <summary>How long a deletion request may take before its outcome is reported as unknown.</summary>
    public static readonly TimeSpan DeletionTimeout = TimeSpan.FromMinutes(10);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public bool IsConfigured => settings.ConsolidatorUrl is not null;

    /// <summary>The consolidator's health, or null when it is not configured or did not answer.</summary>
    public async Task<ConsolidatorHealth?> HealthAsync(CancellationToken ct) => (await TryHealthAsync(ct)).Health;

    /// <summary>The health, or why there is none.</summary>
    public async Task<(ConsolidatorHealth? Health, string? Error)> TryHealthAsync(CancellationToken ct)
    {
        if (settings.ConsolidatorUrl is null) return (null, "WAA_CONSOLIDATOR is not set.");
        var url = new Uri(settings.ConsolidatorUrl, "/healthz");
        try
        {
            using var client = http.CreateClient(HttpClientName);
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode) return (null, $"{url} answered {(int)response.StatusCode}");
            var health = await response.Content.ReadFromJsonAsync<ConsolidatorHealth>(Json, ct);
            return health is null ? (null, $"{url} sent no health") : (health, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or NotSupportedException)
        {
            return (null, $"{url} did not answer ({ex.Message})");
        }
    }

    /// <summary>The held originals the consolidator says are ready to delete. Throws <see cref="ConsolidatorException"/> when it cannot be read.</summary>
    public async Task<IReadOnlyList<HeldItem>> ReadyAsync(CancellationToken ct) =>
        await SendAsync<List<HeldItem>>(HttpClientName, null, HttpMethod.Get, "/held", null, ct) ?? [];

    /// <summary>Sends the confirmed deletions; each item comes back with its own result.</summary>
    public async Task<IReadOnlyList<DeletionResult>> DeleteAsync(string confirmedBy, IReadOnlyList<HeldItem> items, CancellationToken ct)
    {
        var body = new { confirmedBy, items = items.Select(i => new { recorder = i.Recorder, file = i.File }).ToList() };
        return await SendAsync<List<DeletionResult>>(DeletionsHttpClientName, DeletionTimeout, HttpMethod.Post, "/deletions", body, ct) ?? [];
    }

    async Task<T?> SendAsync<T>(string clientName, TimeSpan? timeout, HttpMethod method, string path, object? body, CancellationToken callerCt)
    {
        if (settings.ConsolidatorUrl is null) throw new ConsolidatorException("WAA_CONSOLIDATOR is not set.");
        var url = new Uri(settings.ConsolidatorUrl, path);
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(callerCt);
            if (timeout is { } t) timeoutSource.CancelAfter(t);
            var ct = timeoutSource.Token;
            using var client = http.CreateClient(clientName);
            using var request = new HttpRequestMessage(method, url);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) throw new ConsolidatorException($"{url} answered {(int)response.StatusCode}");
            return await response.Content.ReadFromJsonAsync<T>(Json, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or NotSupportedException)
        {
            throw new ConsolidatorException($"{url} did not answer ({ex.Message})");
        }
    }
}

/// <summary>
/// The review page state: which ready originals are chosen, the confirmation step, and the results. Nothing is sent
/// to the consolidator until <see cref="RequestConfirmation"/> and then <see cref="ConfirmAsync"/>, in that order.
/// </summary>
public sealed class ConsolidationReview(ConsolidatorClient client)
{
    readonly HashSet<HeldItem> _selected = [];

    public IReadOnlyList<HeldItem> Items { get; private set; } = [];
    public string? Error { get; private set; }
    /// <summary>Set when a deletion request failed after it may have been sent: nothing is known about what was deleted.</summary>
    public string? UnknownOutcome { get; private set; }
    public bool Confirming { get; private set; }
    public IReadOnlyList<DeletionResult> Results { get; private set; } = [];

    /// <summary>The chosen items, in list order.</summary>
    public IReadOnlyList<HeldItem> Selected => [.. Items.Where(_selected.Contains)];

    public bool IsSelected(HeldItem item) => _selected.Contains(item);

    public async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            Items = await client.ReadyAsync(ct);
            Error = null;
        }
        catch (ConsolidatorException ex)
        {
            Items = [];
            Error = ex.Message;
        }

        _selected.IntersectWith(Items);
    }

    public void Toggle(HeldItem item)
    {
        if (!_selected.Remove(item)) _selected.Add(item);
        Confirming = false; // a changed choice has to be confirmed again
    }

    public const string UnknownDay = "Unknown day";

    /// <summary>The UTC day of an item, from its file name (yyyy-MM-dd), or <see cref="UnknownDay"/>.</summary>
    public static string DayOf(HeldItem item) =>
        item.StartUtc is { } s ? s.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : UnknownDay;

    /// <summary>The items grouped by UTC day, oldest day first.</summary>
    public IReadOnlyList<IGrouping<string, HeldItem>> Days =>
        [.. Items.GroupBy(DayOf).OrderBy(g => g.Key, StringComparer.Ordinal)];

    /// <summary>True when the day has items and every one of them is chosen.</summary>
    public bool IsDaySelected(string day) => AllChosen(Items.Where(i => DayOf(i) == day));

    /// <summary>True when the list has items and every one is chosen.</summary>
    public bool IsEverythingSelected => AllChosen(Items);

    /// <summary>Chooses every item of the day, or, when all of them are chosen already, none of them.</summary>
    public void ToggleDay(string day) => ToggleAll([.. Items.Where(i => DayOf(i) == day)]);

    /// <summary>Chooses every item listed, or, when all are chosen already, none.</summary>
    public void ToggleEverything() => ToggleAll(Items);

    bool AllChosen(IEnumerable<HeldItem> items)
    {
        var any = false;
        foreach (var i in items)
        {
            if (!_selected.Contains(i)) return false;
            any = true;
        }

        return any;
    }

    void ToggleAll(IReadOnlyList<HeldItem> items)
    {
        if (AllChosen(items)) _selected.ExceptWith(items);
        else _selected.UnionWith(items);
        Confirming = false; // a changed choice has to be confirmed again
    }

    /// <summary>Asks the manager to confirm; does nothing when nothing is chosen.</summary>
    public void RequestConfirmation() => Confirming = _selected.Count > 0;

    public void Cancel() => Confirming = false;

    /// <summary>Posts the chosen items. Throws when the confirmation step was not taken.</summary>
    public async Task ConfirmAsync(string confirmedBy, CancellationToken ct)
    {
        if (!Confirming || _selected.Count == 0) throw new InvalidOperationException("Deletion has not been confirmed.");
        var chosen = Selected;
        Confirming = false;
        try
        {
            Results = await client.DeleteAsync(confirmedBy, chosen, ct);
            Error = null;
        }
        catch (ConsolidatorException ex)
        {
            // The request may have reached the consolidator and some or all files may be gone: say so, and show what is there now.
            Results = [];
            UnknownOutcome = $"The outcome of the deletion is unknown ({ex.Message}). The consolidator may have deleted some or all of the chosen originals; the list below has been reloaded and shows what is still held.";
            _selected.Clear();
            await LoadAsync(ct);
            return;
        }

        UnknownOutcome = null;

        _selected.Clear();
        await LoadAsync(ct);
    }
}
