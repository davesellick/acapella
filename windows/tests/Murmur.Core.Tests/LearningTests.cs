using Murmur.Abstractions;
using Murmur.Core;
using Murmur.Dictionary;
using Murmur.Testing;
using Shouldly;
using Xunit;

namespace Murmur.CoreTests;

/// <summary>A read-back that starts part-way through the dictation is not an edit.</summary>
public sealed class ClippedReadTests
{
    // Seen in Claude's window on 25/09/2026, with nothing changed by the user.
    private const string Rest = "Firstly, the ordering of the tabs, which I talked about before, which you haven't sorted out, and also the finding section, making that world-class in terms of a very clear workflow";
    private const string Typed = "How are we getting on with this whole prepayments and accruals? " + Rest;
    private const string Clipped = "ccruals? " + Rest;

    [Fact]
    public void A_start_cut_mid_word_is_put_back()
    {
        EditAlignment.StartsMidWord(Typed, Clipped).ShouldBeTrue();
        EditAlignment.RestoreClippedStart(Typed, Clipped, wholeWords: false).ShouldBe(Typed);
    }

    [Fact]
    public void Whole_missing_words_are_put_back_only_with_other_evidence()
    {
        const string typed = "And the VAT return, is there any way to change it";
        const string found = "the VAT return, is there any way to change it";

        EditAlignment.StartsMidWord(typed, found).ShouldBeFalse();
        EditAlignment.RestoreClippedStart(typed, found, wholeWords: false).ShouldBe(found);
        EditAlignment.RestoreClippedStart(typed, found, wholeWords: true).ShouldBe(typed);
    }

    [Fact]
    public void A_real_rewrite_of_the_start_is_left_alone()
    {
        const string typed = "Sounds good, send the Sarif version";
        const string found = "Great, thanks. Send the serif version";

        EditAlignment.RestoreClippedStart(typed, found, wholeWords: true).ShouldBe(found);
    }

    [Fact]
    public void Letters_lost_off_the_end_of_a_word_are_not_a_fix()
    {
        DictionarySuggestions.IsWorthOffering("And the Circle", "ircle").ShouldBeFalse();
        DictionarySuggestions.IsWorthOffering("accruals", "ccruals").ShouldBeFalse();
    }

    private static EditWatcher Fast(ITextInjector injector) => new(injector)
    {
        FirstLook = TimeSpan.FromMilliseconds(10),
        Interval = TimeSpan.FromMilliseconds(20),
        Duration = TimeSpan.FromSeconds(5),
    };

    [Fact]
    public async Task A_read_that_starts_inside_the_dictation_is_widened()
    {
        var conversation = "Earlier in the chat. ";
        var injector = new RecordingTextInjector
        {
            FocusTarget = "claude",
            // Only a read reaching well back finds the whole dictation.
            AroundCaretFor = before => before > Typed.Length + EditWatcher.Margin ? conversation + Typed : Clipped,
        };
        var watcher = Fast(injector);
        DictationEdit? edit = null;
        watcher.Finished += (_, e) => edit = e;

        watcher.Watch(DateTimeOffset.UnixEpoch, Typed, "claude", textBefore: true);
        (await Wait.UntilAsync(() => injector.AroundCaretReads >= 4)).ShouldBeTrue();
        watcher.Stop();
        await watcher.Current.WaitAsync(Wait.Timeout);

        edit.ShouldNotBeNull().IsEdited.ShouldBeFalse();
        edit.Final.ShouldBe(Typed);
    }

    [Fact]
    public async Task A_clipped_read_missing_too_much_to_match_is_widened_rather_than_given_up_on()
    {
        var injector = new RecordingTextInjector
        {
            FocusTarget = "claude",
            AroundCaretFor = before => before > Typed.Length + EditWatcher.Margin ? "Earlier. " + Typed : "the tabs",
        };
        var watcher = Fast(injector);
        DictationEdit? edit = null;
        watcher.Finished += (_, e) => edit = e;

        watcher.Watch(DateTimeOffset.UnixEpoch, Typed, "claude", textBefore: true);
        (await Wait.UntilAsync(() => injector.AroundCaretReads >= 4)).ShouldBeTrue();
        watcher.Stop();
        await watcher.Current.WaitAsync(Wait.Timeout);

        edit.ShouldNotBeNull().Final.ShouldBe(Typed);
    }

    [Fact]
    public async Task A_read_that_never_reaches_the_start_takes_it_as_typed_and_still_sees_a_fix_later_on()
    {
        var injector = new RecordingTextInjector { FocusTarget = "claude", AroundCaretText = Clipped.Replace("tabs", "tables", StringComparison.Ordinal) };
        var watcher = Fast(injector);
        DictationEdit? edit = null;
        watcher.Finished += (_, e) => edit = e;

        watcher.Watch(DateTimeOffset.UnixEpoch, Typed, "claude", textBefore: true);
        (await Wait.UntilAsync(() => injector.AroundCaretReads >= 2)).ShouldBeTrue();
        watcher.Stop();
        await watcher.Current.WaitAsync(Wait.Timeout);

        edit.ShouldNotBeNull().Changes.ShouldBe([new WordChange("tabs", "tables")]);
        edit.Final.ShouldStartWith("How are we getting on");
    }
}

/// <summary>Fixes the user makes become dictionary entries, judged first.</summary>
public sealed class EditLearnerTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"acapella-learn-{Guid.NewGuid():N}");
    private readonly DictionaryFile _dictionary;
    private readonly SuggestionStore _suggestions;

    public EditLearnerTests()
    {
        Directory.CreateDirectory(_folder);
        _dictionary = new DictionaryFile(Path.Combine(_folder, "dictionary.txt"));
        _suggestions = new SuggestionStore(Path.Combine(_folder, "suggestions.json"));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static DictationEdit Edit(string typed, string final, int minute = 0) =>
        new(new DateTimeOffset(2026, 9, 25, 12, minute, 0, TimeSpan.FromHours(1)), typed, final, EditAlignment.Changes(typed, final), EditAlignment.WordErrorRate(typed, final));

    /// <param name="mishearing">How likely it says the fix put a mishearing right.</param>
    /// <param name="heard">What it says the heard words are on their own: word, name or garbled.</param>
    private static FakeDecisionModel Jev(double mishearing, string heard = "garbled")
    {
        var jev = new FakeDecisionModel();
        jev.Answers["mishearing"] = new Decision("mishearing", mishearing, null, null);
        jev.Answers["heard"] = new Decision("heard", null, heard, 0.6);
        jev.Release.SetResult();
        return jev;
    }

    private bool Has(string hear, string write) =>
        _dictionary.Entries.Any(e => e.Kind == EntryKind.Correction && e.Hear == hear && e.Write == write);

    /// <summary>The dictionary as its lines read: a word on its own, or heard -> written.</summary>
    private string[] Lines => [.. _dictionary.Entries.Select(e => e.Kind == EntryKind.Term ? e.Write : $"{e.Hear} -> {e.Write}")];

    /// <summary>A history in which every phrase turns up once, the fix's own dictation.</summary>
    private static int Rare(string phrase) => 1;

    [Fact]
    public async Task A_fix_the_model_is_sure_was_a_mishearing_is_learnt_at_once()
    {
        var jev = Jev(0.93);
        var learner = new EditLearner(_dictionary, _suggestions, () => jev, () => true, Rare);

        await learner.LearnAsync(Edit("run it over the Sarif headings", "run it over the serif headings"));

        Has("Sarif", "serif").ShouldBeTrue();
        _suggestions.Pending.ShouldBeEmpty();
        var learnt = _suggestions.Learnt.ShouldHaveSingleItem();
        learnt.LearntBecause.ShouldNotBeNull().ShouldContain("Jev");
        jev.Calls.ShouldHaveSingleItem().State.ShouldContain("\"Sarif\" with \"serif\"");
    }

    [Theory]
    [InlineData("a bit more concise than that", "a bit more CONSISE than that", "word", "CONSISE")]
    [InlineData("the Collins account", "the Kollins account", "name", "Kollins")]
    public async Task A_real_word_or_name_is_never_swapped_and_the_right_spelling_is_learnt_as_a_word(string typed, string final, string heard, string word)
    {
        // 24/12/2026: a fix made once had "a bit more precise" typed as a name from the
        // dictionary five times out of five, as the swap runs before the clean-up sees a word of it.
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.93, heard), () => true, Rare);

        await learner.LearnAsync(Edit(typed, final));

        Lines.ShouldBe([word]);
        _suggestions.Learnt.ShouldHaveSingleItem().AsWord.ShouldBeTrue();
        new DictionaryCorrector(_dictionary.Entries).Apply(typed).Text.ShouldBe(typed);
    }

    [Fact]
    public async Task Both_questions_go_in_one_call()
    {
        var jev = Jev(0.93);

        await new EditLearner(_dictionary, _suggestions, () => jev, () => true, Rare).LearnAsync(Edit("the Sarif font", "the serif font"));

        jev.Calls.ShouldHaveSingleItem().Keys.ShouldBe(["mishearing", "heard"]);
    }

    [Fact]
    public async Task A_spelling_the_dictionary_already_writes_is_never_swapped_for_another()
    {
        _dictionary.Add(DictionaryEntry.Correction("Collins", "Kollins"));
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.95), () => true, Rare);

        await learner.LearnAsync(Edit("Ask Kollins the actor", "Ask Collins the actor"));

        Lines.ShouldBe(["Collins -> Kollins", "Collins"]);
    }

    [Fact]
    public async Task The_capitals_of_a_word_the_dictionary_writes_can_still_be_put_right()
    {
        _dictionary.Add(DictionaryEntry.Correction("Quiller", "Qwilr"));
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.95), () => true, Rare);

        await learner.LearnAsync(Edit("send it in Qwilr", "send it in QWILR"));

        Lines.ShouldBe(["Quiller -> Qwilr", "Qwilr -> QWILR"]);
    }

    [Fact]
    public async Task A_word_the_dictionary_already_has_is_not_learnt_a_second_time()
    {
        _dictionary.Add(DictionaryEntry.Term("KOLLINS"));
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.95, "name"), () => true, Rare);

        await learner.LearnAsync(Edit("the Collins account", "the Kollins account"));

        Lines.ShouldBe(["KOLLINS"]);
        _suggestions.All.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null)]     // the model was away
    [InlineData("word")]   // or wrong, as it now and then is about Quiller
    public async Task A_fix_learnt_as_a_word_becomes_a_swap_once_the_model_says_the_heard_word_is_garbled(string? first)
    {
        var jev = first is null ? null : Jev(0.95, first);
        var learner = new EditLearner(_dictionary, _suggestions, () => jev, () => true, Rare);
        await learner.LearnAsync(Edit("the Sarif font", "the serif font"));
        Lines.ShouldBe(["serif"]);

        jev = Jev(0.95);
        await learner.LearnAsync(Edit("a Sarif heading", "a serif heading", minute: 9));

        Lines.ShouldBe(["serif", "Sarif -> serif"]);
        _suggestions.Learnt.ShouldHaveSingleItem().AsWord.ShouldBeFalse();
    }

    [Fact]
    public async Task A_sure_fix_to_a_word_said_often_still_waits_for_a_second_fix()
    {
        // 12/10/2026: one edit at Jev 0.86 learnt "git -> gift", a word in 22 dictations.
        var history = Enumerable.Range(0, 22).Select(i => $"git pull number {i}").ToArray();
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.86), () => true, p => EditLearner.TimesSaid(history, p));

        await learner.LearnAsync(Edit("the live reporting in what git", "the live reporting in what gift"));

        _dictionary.Entries.ShouldBeEmpty();
        _suggestions.Pending.ShouldHaveSingleItem().Hear.ShouldBe("git");
    }

    [Fact]
    public async Task A_change_of_mind_is_never_offered()
    {
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.05), () => true);

        await learner.LearnAsync(Edit("meet at the Brixton office", "meet at the Brighton office"));

        _dictionary.Entries.ShouldBeEmpty();
        _suggestions.Pending.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_an_answer_the_same_fix_twice_is_learnt_as_a_word_and_not_a_swap()
    {
        var learner = new EditLearner(_dictionary, _suggestions, () => null, () => true);

        await learner.LearnAsync(Edit("ask Gev about it", "ask Jev about it"));
        Lines.ShouldBeEmpty();
        _suggestions.Pending.ShouldHaveSingleItem().Count.ShouldBe(1);

        await learner.LearnAsync(Edit("Gev said no", "Jev said no", minute: 5));
        Lines.ShouldBe(["Jev"]);
        _suggestions.Learnt.ShouldHaveSingleItem().LearntBecause.ShouldBe("you made this fix 2 times");
    }

    [Fact]
    public async Task Without_an_answer_a_word_the_dictionary_has_already_leaves_the_fix_waiting()
    {
        _dictionary.Add(DictionaryEntry.Term("Jev"));
        var learner = new EditLearner(_dictionary, _suggestions, () => null, () => true, Rare);

        await learner.LearnAsync(Edit("ask Gev about it", "ask Jev about it"));

        Lines.ShouldBe(["Jev"]);
        _suggestions.Pending.ShouldHaveSingleItem().AsWord.ShouldBeFalse();
    }

    [Fact]
    public async Task Switched_off_a_sure_fix_only_waits_as_a_suggestion()
    {
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.95), () => false);

        await learner.LearnAsync(Edit("the Sarif font", "the serif font"));

        _dictionary.Entries.ShouldBeEmpty();
        _suggestions.Pending.ShouldHaveSingleItem().Hear.ShouldBe("Sarif");
    }

    [Fact]
    public async Task Undo_takes_it_out_of_the_dictionary_and_it_is_never_learnt_again()
    {
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.95), () => true, Rare);
        await learner.LearnAsync(Edit("the Sarif font", "the serif font"));

        EditLearner.Undo(_suggestions.Learnt.Single(), _dictionary, _suggestions);
        await learner.LearnAsync(Edit("a Sarif heading", "a serif heading", minute: 9));

        _dictionary.Entries.ShouldBeEmpty();
        _suggestions.Learnt.ShouldBeEmpty();
        _suggestions.Pending.ShouldBeEmpty();
    }

    [Fact]
    public async Task Undo_takes_a_learnt_word_out_and_leaves_the_users_own_swap_alone()
    {
        var learner = new EditLearner(_dictionary, _suggestions, () => Jev(0.95, "name"), () => true, Rare);
        await learner.LearnAsync(Edit("the Collins account", "the Kollins account"));
        _dictionary.Add(DictionaryEntry.Correction("Collins", "Kollins"));

        EditLearner.Undo(_suggestions.Learnt.Single(), _dictionary, _suggestions);

        Lines.ShouldBe(["Collins -> Kollins"]);
        _suggestions.Learnt.ShouldBeEmpty();
    }
}

/// <summary>Which kind of writing an app is for.</summary>
public sealed class AppStyleTests
{
    [Theory]
    [InlineData("claude", "Claude", WritingStyle.Prompt)]
    [InlineData("slack", "Slack | general | Sidgrove", WritingStyle.Chat)]
    [InlineData("OUTLOOK", "Inbox - dave@sidgrove.com - Outlook", WritingStyle.Email)]
    [InlineData("chrome", "Inbox (3) - dave@sidgrove.com - Gmail - Google Chrome", WritingStyle.Email)]
    [InlineData("chrome", "ChatGPT - Google Chrome", WritingStyle.Prompt)]
    [InlineData("msedge", "Q3 board pack - Google Docs - Microsoft Edge", WritingStyle.Document)]
    [InlineData("chrome", "Acme internal tool - Google Chrome", WritingStyle.Unknown)]
    [InlineData("chrome", "WordPress admin - Google Chrome", WritingStyle.Unknown)]
    [InlineData("EXCEL", "Book1 - Excel", WritingStyle.Unknown)]
    public void The_rules_place_the_apps_Dave_uses(string app, string title, WritingStyle expected)
    {
        AppStyles.FromWindow(new FocusedWindow(app, title)).ShouldBe(expected);
    }

    [Fact]
    public void An_unsure_or_other_answer_changes_nothing()
    {
        AppStyles.FromDecision(new Decision("style", null, "email", 0.9)).ShouldBe(WritingStyle.Email);
        AppStyles.FromDecision(new Decision("style", null, "email", 0.4)).ShouldBe(WritingStyle.Unknown);
        AppStyles.FromDecision(new Decision("style", null, "other", 0.99)).ShouldBe(WritingStyle.Unknown);
        AppStyles.FromDecision(null).ShouldBe(WritingStyle.Unknown);
    }
}

/// <summary>The history as training examples.</summary>
public sealed class TrainingSetTests
{
    [Fact]
    public void Only_dictations_read_back_have_a_final_text_and_edited_ones_carry_the_users_words()
    {
        var at = new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.FromHours(1));
        TranscriptRecord[] records =
        [
            new() { At = at, RawText = "the sarif font", Text = "The Sarif font", EditChecked = true, EditedText = "The serif font", App = "slack", Style = "Chat" },
            new() { At = at.AddMinutes(1), RawText = "left alone", Text = "Left alone", EditChecked = true },
            new() { At = at.AddMinutes(2), RawText = "never read", Text = "Never read" },
            new() { At = at.AddMinutes(3), Text = "no raw text, from before it was kept" },
        ];

        var examples = TrainingSet.From(records, a => a == at ? "corrected.wav" : null);

        examples.Count.ShouldBe(3);
        examples[0].Final.ShouldBe("The serif font");
        examples[0].Audio.ShouldBe("corrected.wav");
        examples[0].Edited.ShouldBeTrue();
        examples[1].Final.ShouldBe("Left alone");
        examples[2].Final.ShouldBeNull();
        TrainingSet.ToJsonLines(examples).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(3);
    }
}
