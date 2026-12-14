using Murmur.Abstractions;
using Murmur.Speech;
using Shouldly;
using Xunit;

namespace Murmur.CoreTests;

/// <summary>When the first model refuses, the second cleans the dictation instead of it being typed as spoken.</summary>
public sealed class BackupCleanerTests
{
    private const string Refusal = "429 Too Many Requests: monthly spending cap";
    private static readonly ScreenContext Screen = new(new FocusedWindow("OUTLOOK", "Inbox"), "Hi");

    [Fact]
    public async Task The_backup_is_left_alone_while_the_first_model_answers()
    {
        var first = new Stub("gemini", "Tidy");
        var backup = new Stub("claude", "Other");
        using var cleaner = new BackupCleaner(first, backup);

        (await cleaner.CleanAsync("tidy", CancellationToken.None)).ShouldBe("Tidy");
        await cleaner.WarmUpAsync(CancellationToken.None);

        cleaner.Name.ShouldBe("gemini");
        backup.Calls.ShouldBeEmpty();
        backup.WarmUps.ShouldBe(0);
        first.WarmUps.ShouldBe(1);
    }

    [Fact]
    public async Task A_refusal_goes_to_the_backup_with_everything_the_first_was_given()
    {
        var first = new Stub("gemini", null, Refusal);
        var backup = new Stub("claude", "Tidy");
        using var cleaner = new BackupCleaner(first, backup);

        (await cleaner.CleanAsync("a", CancellationToken.None)).ShouldBe("Tidy");
        (await cleaner.CleanAsync("a", "before", CancellationToken.None)).ShouldBe("Tidy");
        (await cleaner.CleanPieceAsync("a", "before", CancellationToken.None)).ShouldBe("Tidy");
        (await cleaner.CleanTwoReadingsAsync("a", "b", CancellationToken.None)).ShouldBe("Tidy");
        (await cleaner.CleanWithScreenAsync("a", Screen, CancellationToken.None)).ShouldBe("Tidy");
        (await cleaner.CleanTwoReadingsAsync("a", "b", Screen, CancellationToken.None)).ShouldBe("Tidy");

        backup.Calls.ShouldBe(["clean a", "clean a after before", "piece a after before", "two a b", "screen a OUTLOOK", "two a b OUTLOOK"]);
        backup.Calls.ShouldBe(first.Calls);
        cleaner.Name.ShouldBe("claude");
        cleaner.LastError.ShouldBeNull();

        await cleaner.WarmUpAsync(CancellationToken.None);
        backup.WarmUps.ShouldBe(1, "once needed, its connection is opened at key-down too");
    }

    [Fact]
    public async Task The_first_model_is_tried_again_next_time()
    {
        var first = new Stub("gemini", null, Refusal);
        using var cleaner = new BackupCleaner(first, new Stub("claude", "Other"));
        await cleaner.CleanAsync("a", CancellationToken.None);

        first.Reply = "Tidy";

        (await cleaner.CleanAsync("a", CancellationToken.None)).ShouldBe("Tidy");
        cleaner.Name.ShouldBe("gemini");
    }

    [Fact]
    public async Task When_both_fail_both_reasons_are_kept()
    {
        using var cleaner = new BackupCleaner(new Stub("gemini", null, Refusal), new Stub("claude", null, "401 Unauthorized"));

        (await cleaner.CleanAsync("a", CancellationToken.None)).ShouldBeNull();

        cleaner.LastError.ShouldBe($"{Refusal}; claude as backup: 401 Unauthorized");
    }

    [Fact]
    public async Task Nothing_more_is_sent_once_time_is_up_or_when_no_key_was_set()
    {
        var backup = new Stub("claude", "Tidy");
        using (var late = new BackupCleaner(new Stub("gemini", null, "cancelled"), backup))
            (await late.CleanAsync("a", new CancellationToken(canceled: true))).ShouldBeNull();
        using (var unset = new BackupCleaner(new Stub("gemini", null, "no API key"), backup))
        {
            (await unset.CleanAsync("a", CancellationToken.None)).ShouldBeNull();
            unset.LastError.ShouldBe("no API key");
        }

        backup.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, typeof(BackupCleaner))]
    [InlineData("gemini-3.5-flash-lite", typeof(BackupCleaner))]
    [InlineData("claude-haiku-5-5", typeof(ClaudeCleaner))]
    public void Only_gemini_is_given_a_backup(string? model, Type expected)
    {
        var cleaner = TranscriptCleaners.CreateWithBackup(model, () => "gemini", () => "anthropic");
        using var owned = cleaner as IDisposable;

        cleaner.ShouldBeOfType(expected);
    }

    private sealed class Stub(string name, string? reply, string? error = null) : ITranscriptCleaner
    {
        public string? Reply { get; set; } = reply;
        public List<string> Calls { get; } = [];
        public int WarmUps { get; private set; }
        public string Name => name;
        public string? LastError => Reply is null ? error : null;

        public Task<string?> CleanAsync(string text, CancellationToken cancellationToken) => Answer($"clean {text}");
        public Task<string?> CleanAsync(string text, string? precedingCleaned, CancellationToken cancellationToken) => Answer($"clean {text} after {precedingCleaned}");
        public Task<string?> CleanPieceAsync(string text, string? precedingCleaned, CancellationToken cancellationToken) => Answer($"piece {text} after {precedingCleaned}");
        public Task<string?> CleanTwoReadingsAsync(string cloud, string local, CancellationToken cancellationToken) => Answer($"two {cloud} {local}");
        public Task<string?> CleanWithScreenAsync(string text, ScreenContext? screen, CancellationToken cancellationToken) => Answer($"screen {text} {screen?.Window?.App}");
        public Task<string?> CleanTwoReadingsAsync(string cloud, string local, ScreenContext? screen, CancellationToken cancellationToken) => Answer($"two {cloud} {local} {screen?.Window?.App}");

        public Task WarmUpAsync(CancellationToken cancellationToken)
        {
            WarmUps++;
            return Task.CompletedTask;
        }

        private Task<string?> Answer(string call)
        {
            Calls.Add(call);
            return Task.FromResult(Reply);
        }
    }
}
