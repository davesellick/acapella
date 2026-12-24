using System.Diagnostics;

namespace Murmur.Core;

/// <summary>
/// Puts the dictionary's words in the order a speech service should get them, most said
/// first, because the service takes only so many (Scribe 100) and the rest are left out.
/// </summary>
/// <remarks>
/// Counting reads thousands of dictations, so <see cref="Refresh"/> does it ahead of time
/// and <see cref="Order"/>, which runs as the key goes down, only sorts by the last count.
/// </remarks>
/// <param name="texts">The dictations to count in, newest first.</param>
public sealed class KeyTermRanker(Func<IEnumerable<string>> texts)
{
    /// <summary>How many dictations are counted, so words from old work give up their place.</summary>
    public const int RecentDictations = 2000;

    /// <summary>Replaced whole by each refresh, so a key press never sees a half-made count.</summary>
    private volatile Dictionary<string, int> _counts = [];

    private long _countedAt = Stopwatch.GetTimestamp();

    /// <summary>How long ago the words were last counted.</summary>
    public TimeSpan Age => Stopwatch.GetElapsedTime(Interlocked.Read(ref _countedAt));

    /// <summary>Counts how many recent dictations say each word. Slow: not for the typing path.</summary>
    public void Refresh(IReadOnlyList<string> words)
    {
        Interlocked.Exchange(ref _countedAt, Stopwatch.GetTimestamp());
        try
        {
            string[] recent = [.. texts().Take(RecentDictations)];
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var word in words) counts[word] = EditLearner.TimesSaid(recent, word);
            _counts = counts;
        }
        catch (Exception e)
        {
            // The last order still stands; a dictation must not suffer for this.
            Log.Warn($"could not count the dictionary's words: {e.Message}");
        }
    }

    /// <summary>
    /// <paramref name="words"/> with the most said first. Among words said equally often the
    /// later one in the dictionary leads: a word just added is one that was just got wrong.
    /// </summary>
    public IReadOnlyList<string> Order(IReadOnlyList<string> words)
    {
        var counts = _counts;
        return [.. words.Reverse().OrderByDescending(w => counts.GetValueOrDefault(w))];
    }
}
