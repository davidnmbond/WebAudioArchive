namespace WebAudioArchive.Core.Sync;

/// <summary>An ssh or scp that did not finish in time. It is an <see cref="IOException"/>, like every other transport failure.</summary>
public sealed class CommandTimeoutException(string program, TimeSpan timeout, bool retried = false)
    : IOException($"{program} did not finish within {timeout.TotalMinutes:0} minutes{(retried ? " (after one retry)" : "")}.")
{
    public string Program { get; } = program;

    public TimeSpan Timeout { get; } = timeout;
}
