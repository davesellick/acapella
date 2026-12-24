using Murmur.Core;
using Murmur.Speech;
using Shouldly;
using Xunit;

namespace Murmur.CoreTests;

/// <summary>Which words come first when a speech service takes only so many.</summary>
public sealed class KeyTermRankerTests
{
    [Fact]
    public void The_words_said_most_come_first()
    {
        var ranker = new KeyTermRanker(() => ["ask Raz about Xero", "Xero again", "Xero and raz", "Xero"]);
        ranker.Refresh(["AMV", "Raz", "Xero"]);

        ranker.Order(["AMV", "Raz", "Xero"]).ShouldBe(["Xero", "Raz", "AMV"]);
    }

    [Fact]
    public void Words_said_equally_often_put_the_newest_first()
    {
        // A word just added is one that was just got wrong; an old one never said is not.
        var ranker = new KeyTermRanker(() => []);
        ranker.Refresh(["Old", "Older still", "New"]);

        ranker.Order(["Old", "Older still", "New"]).ShouldBe(["New", "Older still", "Old"]);
    }

    [Fact]
    public void A_word_not_counted_yet_is_kept_and_nothing_is_counted_on_the_way()
    {
        var reads = 0;
        var ranker = new KeyTermRanker(() => { reads++; return ["Xero"]; });
        ranker.Refresh(["Xero", "AMV"]);

        ranker.Order(["Xero", "AMV", "Astra"]).ShouldBe(["Xero", "Astra", "AMV"]);
        reads.ShouldBe(1, "ordering happens as the key goes down, so it must not read the history");
    }

    [Fact]
    public void Only_recent_dictations_count()
    {
        var texts = Enumerable.Repeat("Raz", KeyTermRanker.RecentDictations).Concat(Enumerable.Repeat("AMV", KeyTermRanker.RecentDictations * 2));
        var ranker = new KeyTermRanker(() => texts);
        ranker.Refresh(["AMV", "Raz"]);

        ranker.Order(["AMV", "Raz"]).ShouldBe(["Raz", "AMV"]);
    }

    [Fact]
    public void A_much_used_word_late_in_a_long_dictionary_still_reaches_Scribe()
    {
        string[] words = [.. Enumerable.Range(0, 120).Select(i => $"Word{i}"), "Acapella", "Last"];
        var ranker = new KeyTermRanker(() => ["open Acapella"]);
        ranker.Refresh(words);

        var uri = ElevenLabsTranscriber.Endpoint("scribe_v3_live", "en", ranker.Order(words)).AbsoluteUri;

        uri.ShouldContain("keyterms=Acapella");
        uri.Split("keyterms=").Length.ShouldBe(ElevenLabsTranscriber.MaxKeyTerms + 1);
    }
}
