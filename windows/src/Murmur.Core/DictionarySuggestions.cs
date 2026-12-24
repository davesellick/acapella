using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Murmur.Abstractions;
using Murmur.Dictionary;

namespace Murmur.Core;

/// <summary>A dictionary correction offered because the user made the same fix by hand.</summary>
public sealed record DictionarySuggestion
{
    /// <summary>Stable identity, for adding or dismissing one.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>What was typed, which becomes the trigger.</summary>
    public string Hear { get; init; } = string.Empty;

    /// <summary>What the user changed it to.</summary>
    public string Write { get; init; } = string.Empty;

    /// <summary>How many times the user has made this fix.</summary>
    public int Count { get; init; } = 1;

    /// <summary>When the fix was last seen.</summary>
    public DateTimeOffset LastSeen { get; init; }

    /// <summary>The words around the fix, as the user left them, so the suggestion reads in context.</summary>
    public string? Example { get; init; }

    /// <summary>Set when the user said no; the same fix is then never offered again.</summary>
    public bool Dismissed { get; init; }

    /// <summary>When the fix went into the dictionary on its own, without the user adding it; null until then.</summary>
    public DateTimeOffset? LearntAt { get; init; }

    /// <summary>Why it was added on its own, for the Dictionary tab and the log.</summary>
    public string? LearntBecause { get; init; }

    /// <summary>
    /// Set when <see cref="Hear"/> is a real word or somebody's name, so only the right
    /// spelling goes into the dictionary, as a word, and nothing is ever swapped for it.
    /// </summary>
    /// <remarks>Left out of the JSON when false, so rows from before it existed still match what the other computers last synced.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AsWord { get; init; }
}

/// <summary>
/// Which of the user's fixes are worth offering as dictionary corrections.
/// </summary>
/// <remarks>
/// Only swaps that sound alike: a mishearing is what a dictionary fixes, and a rewrite
/// ("want" to "need") is the user changing their mind, which no rule should repeat. Sounding
/// alike is judged on the letters, which catches the ones seen in Dave's history (Sarif and
/// serif, Gev and Jev, Cork Tax and Corp Tax, explanation mark and exclamation mark) and not
/// much else.
/// </remarks>
public static partial class DictionarySuggestions
{
    /// <summary>How alike two spellings must be, as one minus their edit distance over the longer length.</summary>
    public const double MinimumLikeness = 0.4;

    /// <summary>The most words either side of a fix that is still a mishearing rather than a rewrite.</summary>
    public const int MaximumWords = 3;

    /// <summary>The corrections to offer for <paramref name="changes"/>, leaving out any the dictionary already has.</summary>
    public static IReadOnlyList<(string Hear, string Write)> From(IReadOnlyList<WordChange> changes, IReadOnlyList<DictionaryEntry> entries)
    {
        var offers = new List<(string, string)>();
        foreach (var change in changes)
        {
            if (IsHalfTyped(change.Typed) || IsHalfTyped(change.Final)) continue;
            var hear = WithoutStraySymbols(change.Typed);
            var write = WithCapitals(hear, WithoutStraySymbols(change.Final), entries);
            // A version that changed along with the word is about this one sentence: as a rule
            // "Jemini 3.5" to "Gemini 3.6" would move every mention on to 3.6.
            if (Digits(hear) != Digits(write)) (hear, write) = (Version().Replace(hear, string.Empty).Trim(), Version().Replace(write, string.Empty).Trim());
            if (!IsWorthOffering(hear, write)) continue;
            if (entries.Any(e => e.Kind == EntryKind.Correction && string.Equals(e.Hear.Trim(), hear, StringComparison.OrdinalIgnoreCase))) continue;
            // "see" to "serif" would rewrite every "see"; a short trigger like "Gev" is fine
            // and the editor still warns about it if the user opens it.
            if (DictionaryWarning.IsOrdinaryWord(hear)) continue;
            offers.Add((hear, write));
        }
        return offers;
    }

    /// <summary>Whether a single fix looks like a mishearing put right.</summary>
    public static bool IsWorthOffering(string hear, string write)
    {
        if (hear.Length == 0 || write.Length == 0 || hear == write) return false;
        if (Count(hear) > MaximumWords || Count(write) > MaximumWords) return false;
        if (!write.Any(char.IsLetter)) return false;
        // "55" to "55k" is about this sentence; as a rule it would rewrite every 55.
        if (!hear.Any(char.IsLetter)) return false;
        // Letters lost off one end ("And the Circle" to "ircle") are a read that began or
        // ended part-way through, not a fix anyone makes.
        var (heard, written) = (Letters(hear), Letters(write));
        if (written.Length < heard.Length && (heard.EndsWith(written, StringComparison.Ordinal) || heard.StartsWith(written, StringComparison.Ordinal))) return false;
        // Punctuation only ("Interest" to "Interest/") or grammar ("adjustment" to
        // "adjustments"): the right word was heard.
        if (heard == written && !IsCaseOnly(hear, write)) return false;
        // Only a number changed ("SA100" to "SA800"): the words were heard right.
        if (heard != written && WithoutDigits(heard) == WithoutDigits(written)) return false;
        if (IsInflection(heard, written) || IsInflection(written, heard)) return false;
        if (IsGlued(hear, write)) return false;
        if (IsLabelled(hear, write)) return false;
        if (IsReordered(hear, write)) return false;
        return IsCaseOnly(hear, write) || Likeness(heard, written) >= MinimumLikeness;
    }

    /// <summary>A few words either side of <paramref name="write"/> in <paramref name="final"/>, to show the fix in context.</summary>
    public static string? Example(string final, string write, int around = 50)
    {
        var at = final.IndexOf(write, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var start = Math.Max(0, at - around);
        var end = Math.Min(final.Length, at + write.Length + around);
        // Whole words only at the cut ends.
        while (start > 0 && !char.IsWhiteSpace(final[start - 1])) start++;
        while (end < final.Length && !char.IsWhiteSpace(final[end])) end--;
        if (start > at) start = at;
        if (end < at + write.Length) end = at + write.Length;
        return (start > 0 ? "…" : string.Empty) + final[start..end].Trim() + (end < final.Length ? "…" : string.Empty);
    }

    /// <summary>
    /// Whether a fix was caught part-way: a word broken off with a hyphen ("cl- credits"), or
    /// a bracket or sentence mark in the middle of one ("busines(Edited").
    /// </summary>
    private static bool IsHalfTyped(string phrase) => HalfTyped().IsMatch(phrase);

    [GeneratedRegex(@"\p{L}-(?:\s|$)|\p{L}[()\[\]{}<>?!;:,""“”…]+[\p{L}\p{N}]|\p{N}[()\[\]{}<>?!;:,""“”…]+\p{L}")]
    private static partial Regex HalfTyped();

    /// <summary>
    /// The words without the symbols that come along when a field is read back, such as a
    /// list's bullet or a stray slash. The ones names have are kept: C#, Notepad++, @Sara and
    /// "Smith &amp; Sons".
    /// </summary>
    private static string WithoutStraySymbols(string phrase) => string.Join(' ', phrase
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(word => word is "&" or "+" ? word : StraySymbols().Replace(word, string.Empty))
        .Where(word => word.Length > 0));

    [GeneratedRegex(@"^[\p{P}\p{S}\p{C}-[@#£$€]]+|[\p{P}\p{S}\p{C}-[+#%]]+$")]
    private static partial Regex StraySymbols();

    /// <summary>
    /// <paramref name="write"/> with its capitals back when an abbreviation was put right
    /// without holding Shift: "ICAeW" for "ICAW", seen three times in Dave's dictionary on
    /// 24/12/2026. Capitals that look meant (Lyndon, GitHub, eBay) and words with none stay as
    /// typed, and a word the dictionary has already keeps the capitals it has there.
    /// </summary>
    private static string WithCapitals(string hear, string write, IReadOnlyList<DictionaryEntry> entries)
    {
        if (!IsAbbreviation(hear)) return write;
        var capitals = LetterRun().Replace(write, run => IsMissingShift(run.Value) ? run.Value.ToUpperInvariant() : run.Value);
        if (capitals == write) return write;
        return entries.FirstOrDefault(e => string.Equals(e.Write.Trim(), write, StringComparison.OrdinalIgnoreCase))?.Write.Trim() ?? capitals;

        static bool IsMissingShift(string run) =>
            run.Any(char.IsUpper) && run.Any(char.IsLower) && (run.Length == 2 || !NameCapitals().IsMatch(run));
    }

    /// <summary>Whether every letter is a capital, give or take a possessive: "ICAW", "ICAW's".</summary>
    private static bool IsAbbreviation(string phrase)
    {
        var letters = Possessive().Replace(phrase, string.Empty).Where(char.IsLetter).ToList();
        return letters.Count > 1 && letters.All(char.IsUpper);
    }

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex LetterRun();

    /// <summary>Capitals that each start a part of a name, after at most one small letter.</summary>
    [GeneratedRegex(@"^\p{Ll}?(?:\p{Lu}\p{Ll}+)+$")]
    private static partial Regex NameCapitals();

    [GeneratedRegex(@"['’]s\b")]
    private static partial Regex Possessive();

    /// <summary>
    /// Whether <paramref name="write"/> is one of the heard words with a neighbour stuck to it,
    /// a read-back that lost a space ("theUK", "Qwilrand"), rather than words run into a name
    /// ("get hub" to "GitHub"). One side of the join is an ordinary word or a lone letter, so
    /// a cut-off word put right ("Impecca" to "Impeccable") is still offered.
    /// </summary>
    private static bool IsGlued(string hear, string write)
    {
        if (write.Contains(' ', StringComparison.Ordinal)) return false;
        var words = hear.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return Stuck(words[^1], write[..Math.Max(0, write.Length - words[^1].Length)], string.Join(' ', words[..^1]), write.EndsWith(words[^1], StringComparison.OrdinalIgnoreCase))
            || Stuck(words[0], write[Math.Min(write.Length, words[0].Length)..], string.Join(' ', words[1..]), write.StartsWith(words[0], StringComparison.OrdinalIgnoreCase));

        // kept: the heard word found whole in the fix; stuck: the rest of the fix; others: the rest of what was heard.
        bool Stuck(string kept, string stuck, string others, bool found) =>
            found && stuck.Length > 0 && Letters(stuck) != Letters(others)
            && (stuck.Length == 1 || DictionaryWarning.IsOrdinaryWord(stuck) || (others.Length > 0 && DictionaryWarning.IsOrdinaryWord(kept)));
    }

    /// <summary>
    /// Whether <paramref name="write"/> is the heard words with a label from beside the field
    /// stuck to one end, past a bracket or other mark ("connectors(Edited") or as a new
    /// capitalised word ("connectorsEdited"). Slack's "(edited)", read back with the message,
    /// was learnt as connectors -> connectors(Edited on 12/10/2026.
    /// </summary>
    private static bool IsLabelled(string hear, string write)
    {
        if (write.Length <= hear.Length) return false;
        if (write.StartsWith(hear, StringComparison.OrdinalIgnoreCase))
        {
            var next = write[hear.Length];
            if (IsMark(next) || (char.IsUpper(next) && char.IsLower(hear[^1]))) return true;
        }
        return write.EndsWith(hear, StringComparison.OrdinalIgnoreCase) && IsMark(write[^(hear.Length + 1)]);

        static bool IsMark(char c) => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c) && c is not ('\'' or '’' or '-');
    }

    /// <summary>
    /// Whether <paramref name="write"/> is the heard words in another order ("not importantly"
    /// to "importantly not"): a change of mind, as they are heard in the order they were said.
    /// </summary>
    private static bool IsReordered(string hear, string write) =>
        !IsCaseOnly(hear, write) && InOrder(hear).SequenceEqual(InOrder(write), StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<string> InOrder(string phrase) =>
        phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.OrdinalIgnoreCase);

    private static bool IsCaseOnly(string hear, string write) =>
        !string.Equals(hear, write, StringComparison.Ordinal) && string.Equals(hear, write, StringComparison.OrdinalIgnoreCase);

    private static readonly string[] Endings = ["s", "es", "d", "ed", "ing", "ly", "er"];

    private static bool IsInflection(string stem, string longer) =>
        longer.Length > stem.Length && longer.StartsWith(stem, StringComparison.Ordinal) && Endings.Contains(longer[stem.Length..]);

    private static int Count(string phrase) => phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string Letters(string text) => new([.. text.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

    private static string Digits(string text) => new([.. text.Where(char.IsDigit)]);

    private static string WithoutDigits(string text) => new([.. text.Where(c => !char.IsDigit(c))]);

    /// <summary>A number standing on its own or after a hyphen: the 4.5 of "Sonnet 4.5", the 5.5 of "GPT-5.5", "v3".</summary>
    [GeneratedRegex(@"(?:^|[\s-])v?\d+(?:\.\d+)*(?=\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Version();

    /// <summary>One minus the edit distance over the longer length: 1 for the same letters, 0 for nothing in common.</summary>
    public static double Likeness(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            (previous, current) = (current, previous);
        }
        return 1 - (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }
}

/// <summary>
/// Suggestions waiting for a yes or a no, and the ones added on their own, kept in a small
/// JSON file beside the dictionary so every entry the app added itself can be seen and undone.
/// </summary>
public sealed class SuggestionStore
{
    private readonly string _path;
    private readonly Lock _lock = new();
    private DictionarySuggestion[] _all = [];

    /// <summary>Opens (and creates if needed) the suggestions at <paramref name="path"/>.</summary>
    public SuggestionStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
            {
                _all = JsonSerializer.Deserialize(File.ReadAllText(path), SuggestionJsonContext.Default.DictionarySuggestionArray) ?? [];
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warn($"dictionary suggestions could not be read: {e.Message}");
        }
    }

    /// <summary>The default location.</summary>
    public static string DefaultPath => Path.Combine(AppPaths.Root, "dictionary-suggestions.json");

    /// <summary>Suggestions not yet added or dismissed, most often made first.</summary>
    public IReadOnlyList<DictionarySuggestion> Pending =>
        [.. _all.Where(s => !s.Dismissed && s.LearntAt is null).OrderByDescending(s => s.Count).ThenByDescending(s => s.LastSeen)];

    /// <summary>Fixes added to the dictionary on their own and not undone, newest first.</summary>
    public IReadOnlyList<DictionarySuggestion> Learnt =>
        [.. _all.Where(s => !s.Dismissed && s.LearntAt is not null).OrderByDescending(s => s.LearntAt)];

    /// <summary>Raised whenever the suggestions change. Any thread.</summary>
    public event EventHandler? Changed;

    /// <summary>Every suggestion, dismissed and learnt ones included, in file order.</summary>
    public IReadOnlyList<DictionarySuggestion> All => _all;

    /// <summary>
    /// Adds or replaces <paramref name="upserts"/> by id and drops <paramref name="removals"/>,
    /// saving once and raising <see cref="Changed"/> once. For a sync.
    /// </summary>
    public void Merge(IEnumerable<DictionarySuggestion> upserts, IEnumerable<Guid> removals)
    {
        lock (_lock)
        {
            var gone = removals.ToHashSet();
            var list = _all.Where(s => !gone.Contains(s.Id)).ToList();
            foreach (var suggestion in upserts)
            {
                var index = list.FindIndex(s => s.Id == suggestion.Id);
                if (index >= 0) list[index] = suggestion; else list.Add(suggestion);
            }
            _all = [.. list];
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Offers a fix, or counts it again if it has been offered before, and returns it as it
    /// now stands. A dismissed fix stays dismissed and comes back with <see cref="DictionarySuggestion.Dismissed"/> set.
    /// </summary>
    /// <param name="hear">What was typed.</param>
    /// <param name="write">What the user changed it to.</param>
    /// <param name="example">The words around the fix.</param>
    /// <param name="at">When it was made.</param>
    /// <param name="asWord">Whether it may only go in as a word (<see cref="DictionarySuggestion.AsWord"/>); null leaves it as it stands.</param>
    public DictionarySuggestion Offer(string hear, string write, string? example, DateTimeOffset at, bool? asWord = null)
    {
        DictionarySuggestion result;
        lock (_lock)
        {
            var index = Array.FindIndex(_all, s => string.Equals(s.Hear, hear, StringComparison.OrdinalIgnoreCase) && string.Equals(s.Write, write, StringComparison.Ordinal));
            if (index >= 0)
            {
                if (_all[index].Dismissed) return _all[index];
                result = _all[index] with { Count = _all[index].Count + 1, LastSeen = at, Example = example ?? _all[index].Example, AsWord = asWord ?? _all[index].AsWord };
                _all = [.. _all[..index], result, .. _all[(index + 1)..]];
            }
            else
            {
                result = new DictionarySuggestion { Hear = hear, Write = write, LastSeen = at, Example = example, AsWord = asWord ?? false };
                _all = [.. _all, result];
            }
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>Records that a suggestion went into the dictionary on its own, why, and whether as a word rather than a swap.</summary>
    public void MarkLearnt(Guid id, DateTimeOffset at, string because, bool asWord = false)
    {
        lock (_lock)
        {
            _all = [.. _all.Select(s => s.Id == id ? s with { LearntAt = at, LearntBecause = because, AsWord = asWord } : s)];
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Remembers a no.</summary>
    public void Dismiss(Guid id)
    {
        lock (_lock)
        {
            _all = [.. _all.Select(s => s.Id == id ? s with { Dismissed = true } : s)];
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Forgets a suggestion, once it has been added to the dictionary.</summary>
    public void Remove(Guid id)
    {
        lock (_lock)
        {
            _all = [.. _all.Where(s => s.Id != id)];
            Save();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Save()
    {
        try
        {
            AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_all, SuggestionJsonContext.Default.DictionarySuggestionArray));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"dictionary suggestions could not be saved: {e.Message}");
        }
    }
}

/// <summary>Source-generated JSON for the suggestions, which survives trimming.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(DictionarySuggestion[]))]
public sealed partial class SuggestionJsonContext : JsonSerializerContext;
