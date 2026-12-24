using System.Text.RegularExpressions;
using Murmur.Abstractions;
using Murmur.Dictionary;

namespace Murmur.Core;

/// <summary>
/// Turns the fixes the user makes by hand into dictionary entries, asking the decision model
/// first whether each was a mishearing or a change of mind.
/// </summary>
/// <remarks>
/// <para>
/// A fix goes into the dictionary on its own when the decision model is sure it was a
/// mishearing, the first time when the words replaced are ones the user hardly ever says
/// (Quilla for Quiller: nothing is lost if every Quilla becomes Quiller), or when the user has
/// made the same fix <see cref="AddAfter"/> times. Anything else waits in the Dictionary tab
/// for a yes or a no. A fix the model is sure was the user
/// changing their mind is never offered: repeating it would put words in their mouth.
/// </para>
/// <para>
/// What goes in depends on what was heard. Only something nobody says (Quilla, Sarif) becomes
/// a swap. A swap runs over every dictation before the clean-up sees it, so nothing can put
/// the word back: on 24/12/2026 one learnt from a single fix had "a bit more precise" typed as
/// a name from the dictionary five times out of five. A real word, or a name other people
/// have, is left alone and the right spelling is learnt as a word, which the cloud speech
/// model and the clean-up are both given and can use where it fits.
/// </para>
/// <para>
/// Runs after the watch has ended, minutes after typing, so the model's half-second is
/// never felt. With no model, or no answer, the count alone decides whether to learn, and what
/// is learnt is the word: nobody has said a swap would be safe.
/// </para>
/// </remarks>
public sealed class EditLearner
{
    private readonly DictionaryFile _dictionary;
    private readonly SuggestionStore _suggestions;
    private readonly Func<IDecisionModel?> _judge;
    private readonly Func<bool> _addByItself;
    private readonly Func<string, int> _timesSaid;

    /// <summary>Creates a learner over the user's dictionary and suggestions.</summary>
    /// <param name="dictionary">Where learnt fixes go.</param>
    /// <param name="suggestions">Where fixes wait, and where learnt ones are recorded so they can be undone.</param>
    /// <param name="judge">The decision model to ask, read per edit; null for none.</param>
    /// <param name="addByItself">Whether fixes may go into the dictionary without the user adding them, read per edit.</param>
    /// <param name="timesSaid">How many dictations in the history contain a phrase as whole words; null to always wait for a second fix.</param>
    public EditLearner(DictionaryFile dictionary, SuggestionStore suggestions, Func<IDecisionModel?> judge, Func<bool> addByItself, Func<string, int>? timesSaid = null)
    {
        _timesSaid = timesSaid ?? (_ => int.MaxValue);
        _dictionary = dictionary;
        _suggestions = suggestions;
        _judge = judge;
        _addByItself = addByItself;
    }

    /// <summary>How many times the same fix is made before it is added without asking.</summary>
    public const int AddAfter = 2;

    /// <summary>
    /// The most dictations a phrase may appear in, the one being fixed included, for one fix to
    /// be enough to learn from. Rarely said is not the same as never meant, so whether it is
    /// learnt as a swap is for <see cref="HeardQuestion"/> to say.
    /// </summary>
    public const int RarelySaid = 2;

    /// <summary>
    /// The most dictations a phrase may appear in for the decision model's say-so to be enough.
    /// Real mishearings (Gev, Sarif, Quilla) turn up in a handful; git turned up in 22.
    /// </summary>
    public const int SeldomSaid = 10;

    /// <summary>The decision model's probability of a mishearing above which one fix is enough.</summary>
    public const double SureMishearing = 0.85;

    /// <summary>
    /// The decision model's probability of a mishearing below which a rarely said fix waits for
    /// a second one: more likely a change of mind, as with payroll -> payrun (0.38 from
    /// jev-1.16.0, 24/12/2026). With no answer the rarity alone still decides, and only ever
    /// for the word: a swap needs <see cref="HeardQuestion"/> answered as well.
    /// </summary>
    public const double LikelyMishearing = 0.5;

    /// <summary>The probability below which the fix is taken to be a change of mind and dropped.</summary>
    public const double SureChangeOfMind = 0.2;

    /// <summary>Learns what it can from one finished edit. Never throws.</summary>
    public async Task LearnAsync(DictationEdit edit, CancellationToken cancellationToken = default)
    {
        try
        {
            foreach (var (hear, write) in DictionarySuggestions.From(edit.Changes, _dictionary.Entries))
            {
                var (mishearing, garbled) = await JudgeAsync(edit, hear, write, cancellationToken).ConfigureAwait(false);
                var verdict = (mishearing is { } p ? $"Jev {p:0.00}" : "not judged") + garbled switch { true => ", garbled", false => ", a real word or name", null => string.Empty };
                if (mishearing < SureChangeOfMind)
                {
                    Log.Info($"dictionary suggestion: {hear} -> {write} left out ({verdict}: a change of mind)");
                    continue;
                }

                // A spelling the dictionary writes is a real word to this user, whatever the
                // model makes of it: swapping it would undo the entry that writes it. Its
                // capitals can still be put right, as that never makes it another word.
                if (Writes(hear) && !string.Equals(hear, write, StringComparison.OrdinalIgnoreCase)) garbled = false;
                if (garbled == false && Writes(write))
                {
                    Log.Info($"dictionary suggestion: {hear} -> {write} left out ({verdict}; {hear} is never swapped and {write} is already in the dictionary)");
                    continue;
                }

                var suggestion = _suggestions.Offer(hear, write, DictionarySuggestions.Example(edit.Final, write), edit.At, asWord: !garbled);
                if (suggestion.Dismissed) continue;

                // Jev judges the one sentence, not what a rule would do to every other one: a
                // word said often waits for a second fix however sure it is (git -> gift).
                var because = mishearing >= SureMishearing && _timesSaid(hear) <= SeldomSaid ? "Jev was sure it was a mishearing"
                    : suggestion.Count >= AddAfter ? $"you made this fix {suggestion.Count} times"
                    : _timesSaid(hear) <= RarelySaid && !(mishearing < LikelyMishearing) ? "you fixed it and hardly ever say it otherwise"
                    : null;
                var asWord = garbled != true;
                if (because is null || !_addByItself() || (asWord && Writes(write)))
                {
                    Log.Info($"dictionary suggestion: {hear} -> {write} ({verdict}; fixed {suggestion.Count}x)");
                    continue;
                }

                if (asWord)
                {
                    _dictionary.Add(DictionaryEntry.Term(write));
                }
                // Checked again at the last moment: the user may have added it by hand meanwhile.
                else if (!_dictionary.Entries.Any(e => e.Kind == EntryKind.Correction && string.Equals(e.Hear.Trim(), hear, StringComparison.OrdinalIgnoreCase)))
                {
                    _dictionary.Add(DictionaryEntry.Correction(hear, write));
                }
                _suggestions.MarkLearnt(suggestion.Id, edit.At, because, asWord);
                Log.Info($"dictionary: learnt {(asWord ? $"the word {write}, typed as {hear}" : $"{hear} -> {write}")} ({because}; {verdict})");
            }
        }
        catch (Exception e)
        {
            Log.Warn($"could not learn from an edit: {e.Message}");
        }
    }

    /// <summary>How many of <paramref name="texts"/> contain <paramref name="phrase"/> as whole words, ignoring case.</summary>
    public static int TimesSaid(IEnumerable<string> texts, string phrase)
    {
        var parts = phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape).ToArray();
        if (parts.Length == 0) return 0;
        var pattern = new Regex($@"(?<![\p{{L}}\p{{N}}]){string.Join(@"\s+", parts)}(?![\p{{L}}\p{{N}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return texts.Count(t => !string.IsNullOrEmpty(t) && pattern.IsMatch(t));
    }

    /// <summary>Whether <paramref name="entry"/> is what <paramref name="learnt"/> put in the dictionary: its word, or its swap.</summary>
    public static bool IsEntryOf(DictionaryEntry entry, DictionarySuggestion learnt) =>
        entry.Kind == (learnt.AsWord ? EntryKind.Term : EntryKind.Correction)
        && (learnt.AsWord || string.Equals(entry.Hear.Trim(), learnt.Hear, StringComparison.OrdinalIgnoreCase))
        && string.Equals(entry.Write.Trim(), learnt.Write, StringComparison.Ordinal);

    /// <summary>Undoes a fix added on its own: out of the dictionary, and never offered again.</summary>
    public static void Undo(DictionarySuggestion learnt, DictionaryFile dictionary, SuggestionStore suggestions)
    {
        foreach (var entry in dictionary.Entries.Where(e => IsEntryOf(e, learnt)).ToList())
        {
            dictionary.Remove(entry.Id);
        }
        suggestions.Dismiss(learnt.Id);
        Log.Info($"dictionary: undid learnt {learnt.Hear} -> {learnt.Write}");
    }

    /// <summary>The question put to the decision model. Public so the wording can be tested and reused.</summary>
    public static DecisionQuestion Question { get; } = new("mishearing", "noul",
        "The dictation app's speech recogniser misheard the speaker, and the user's edit spells the words they actually said, rather than the user changing their mind about what to say.",
        new Dictionary<string, string?>
        {
            ["true"] = "The same sounds, spelt right: Sarif to serif, Gev to Jev, get hub to GitHub, Cork Tax to Corp Tax.",
            ["false"] = "Different words chosen after seeing the text: want to need, Tuesday to Wednesday, a rephrasing.",
        });

    /// <summary>
    /// The other question put to the decision model, in the same call: whether the heard words
    /// are ones people say, so that a swap would rewrite them when they were meant.
    /// </summary>
    /// <remarks>
    /// Tried on 24/12/2026 on 220 fixes, Dave's own and made-up ones, three times over with
    /// jev-1.16.0: all 66 garbled words came back as garbled every time and 151 of the 154
    /// real ones never did, two of the other three being names with a version number that
    /// <see cref="DictionarySuggestions.From"/> now takes off. The other way tried, a word
    /// list, was worse: Windows' own takes Quiller and Superbase for English, so neither would
    /// ever have become a swap. As one of three rather than yes or no, there is no cut-off to
    /// keep in step with the model.
    /// <para>
    /// It leans on the sentence for an obscure word. Quiller was garbled 48 times out of 48 in
    /// the sentences Dave said it in, but a word 9 times out of 24 in short made-up ones. That
    /// errs the safe way: the right spelling is learnt, and a later fix can still make it a swap.
    /// </para>
    /// </remarks>
    public static DecisionQuestion HeardQuestion(string hear, string write) => new("heard", "choice",
        $"What is \"{hear}\", taken by itself?",
        new Dictionary<string, string?>
        {
            ["word"] = "English: a dictionary word in any form, or an everyday phrase, such as harbour, invoicing or better than that.",
            ["name"] = "A name that people, a place, a company or a product really has, such as Rebecca, Collins or Vodafone.",
            [Garbled] = $"Neither: only what the speech recogniser made of \"{write}\", such as Sarif, Gev or Netfliks.",
        });

    /// <summary>The answer to <see cref="HeardQuestion"/> that makes a swap safe.</summary>
    public const string Garbled = "garbled";

    /// <summary>What the decision model is shown about one fix.</summary>
    public static string State(DictationEdit edit, string hear, string write) =>
        $"Typed by the dictation app: {DictionarySuggestions.Example(edit.Typed, hear, 120) ?? edit.Typed}\n"
        + $"After the user's edit: {DictionarySuggestions.Example(edit.Final, write, 120) ?? edit.Final}\n"
        + $"The edit replaced \"{hear}\" with \"{write}\".";

    /// <summary>Whether the dictionary writes <paramref name="spelling"/> already, as a word or as what a swap becomes.</summary>
    private bool Writes(string spelling) =>
        _dictionary.Entries.Any(e => string.Equals(e.Write.Trim(), spelling, StringComparison.OrdinalIgnoreCase));

    /// <summary>How likely the fix put a mishearing right, and whether what was heard is nothing anyone says; null for no answer.</summary>
    private async Task<(double? Mishearing, bool? Garbled)> JudgeAsync(DictationEdit edit, string hear, string write, CancellationToken cancellationToken)
    {
        if (_judge() is not { } model) return (null, null);
        var answers = await model.DecideAsync(State(edit, hear, write), [Question, HeardQuestion(hear, write)], cancellationToken).ConfigureAwait(false);
        if (answers is null && model.LastError is { } error && error != "no API key") Log.Warn($"jev edit: no answer ({error})");
        var heard = answers?.FirstOrDefault(a => a.Key == "heard")?.Choice;
        return (answers?.FirstOrDefault(a => a.Key == Question.Key)?.Noul, heard is null ? null : heard == Garbled);
    }
}
