using Murmur.Abstractions;

namespace Murmur.Speech;

/// <summary>
/// Cleans with one model and turns to a second when the first gives no answer.
/// </summary>
/// <remarks>
/// On 14/12/2026 Google's monthly spend cap refused 31 of 182 clean-ups, one here and one
/// there, and each was typed as spoken. A refusal comes back in about 0.1 to 0.2 s, which
/// leaves most of the engine's clean-up budget for the second model. The first is still
/// tried every time, since the next call after a refusal usually goes through and it is
/// several times quicker. When the caller's own deadline has passed there is no time left
/// to ask anyone else, so nothing more is sent.
/// </remarks>
public sealed class BackupCleaner : ITranscriptCleaner, IDisposable
{
    private readonly ITranscriptCleaner _first;
    private readonly ITranscriptCleaner _backup;
    private readonly Action<string>? _log;
    private volatile ITranscriptCleaner _answered;
    private volatile bool _backupNeeded;

    /// <summary>Creates the pair, and owns both.</summary>
    /// <param name="first">Asked every time.</param>
    /// <param name="backup">Asked only when <paramref name="first"/> gives no answer.</param>
    /// <param name="log">Told each time the backup does the work, and why; null for nobody.</param>
    public BackupCleaner(ITranscriptCleaner first, ITranscriptCleaner backup, Action<string>? log = null)
    {
        _first = first;
        _backup = backup;
        _log = log;
        _answered = first;
    }

    /// <summary>The model that gave the most recent answer, so the history and the log name the one that did the work.</summary>
    public string Name => _answered.Name;

    /// <inheritdoc />
    public string? LastError { get; private set; }

    /// <inheritdoc />
    public Task<string?> CleanAsync(string text, CancellationToken cancellationToken) =>
        AskAsync(c => c.CleanAsync(text, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanAsync(string text, string? precedingCleaned, CancellationToken cancellationToken) =>
        AskAsync(c => c.CleanAsync(text, precedingCleaned, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanPieceAsync(string text, string? precedingCleaned, CancellationToken cancellationToken) =>
        AskAsync(c => c.CleanPieceAsync(text, precedingCleaned, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanTwoReadingsAsync(string cloud, string local, CancellationToken cancellationToken) =>
        AskAsync(c => c.CleanTwoReadingsAsync(cloud, local, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanWithScreenAsync(string text, ScreenContext? screen, CancellationToken cancellationToken) =>
        AskAsync(c => c.CleanWithScreenAsync(text, screen, cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanTwoReadingsAsync(string cloud, string local, ScreenContext? screen, CancellationToken cancellationToken) =>
        AskAsync(c => c.CleanTwoReadingsAsync(cloud, local, screen, cancellationToken), cancellationToken);

    /// <inheritdoc />
    /// <remarks>The backup's connection is only opened ahead of time once it has been needed.</remarks>
    public Task WarmUpAsync(CancellationToken cancellationToken) =>
        _backupNeeded
            ? Task.WhenAll(_first.WarmUpAsync(cancellationToken), _backup.WarmUpAsync(cancellationToken))
            : _first.WarmUpAsync(cancellationToken);

    /// <inheritdoc />
    public void Dispose()
    {
        (_first as IDisposable)?.Dispose();
        (_backup as IDisposable)?.Dispose();
    }

    private async Task<string?> AskAsync(Func<ITranscriptCleaner, Task<string?>> ask, CancellationToken cancellationToken)
    {
        if (await ask(_first).ConfigureAwait(false) is { } answer)
        {
            _answered = _first;
            LastError = null;
            return answer;
        }

        var why = _first.LastError ?? "no reason given";
        LastError = why;
        // A missing key means clean-up was never set up, not that it was refused.
        if (cancellationToken.IsCancellationRequested || why == "no API key") return null;

        _backupNeeded = true;
        var second = await ask(_backup).ConfigureAwait(false);
        if (second is null)
        {
            LastError = $"{why}; {_backup.Name} as backup: {_backup.LastError ?? "no reason given"}";
            return null;
        }

        _log?.Invoke($"clean-up: {_first.Name} gave no answer ({why}), so {_backup.Name} did it");
        _answered = _backup;
        LastError = null;
        return second;
    }
}
