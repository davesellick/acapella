using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Murmur.Abstractions;

namespace Murmur.Speech;

/// <summary>
/// The generative clean-up tier, on Gemini.
/// </summary>
/// <remarks>
/// <para>
/// Calls the Generative Language REST endpoint directly rather than through an SDK — the
/// same way the Sidgrove Intelligence app does — so there is one small request shape to
/// understand and nothing to trim out of the single-file bundle. <c>gemini-3.5-flash-lite</c>
/// with thinking at its lowest: this is a rewrite, not a reasoning task, and every hundred
/// milliseconds is felt between key-up and text. It replaced <c>gemini-2.5-flash</c> on
/// 19/11/2026 because Google routes that name to this model from 01/12/2026, and the zero
/// thinking budget 2.5 Flash took is an invalid argument here (see <see cref="ThinkingOff"/>).
/// On 40 of Dave's dictations the day before, 2.5 Flash left 6.3% of words wrong in 0.64 s
/// with a head start as the model that had typed them, and this one 8.7% in 0.77 s.
/// </para>
/// <para>
/// The prompt is the whole product here. It is written to <i>subtract</i> — fillers, false
/// starts, spoken editing commands — and never to add, summarise or answer. The user's
/// dictionary is passed as vocabulary, because on Windows the speech model cannot be biased
/// and the clean-up is the only tier that can hear "get pool" as "git pull".
/// </para>
/// <para>
/// Any failure — no key, network, a refusal, an empty reply — returns null and the caller
/// types the local text. The user never loses a dictation to the cloud being down.
/// </para>
/// </remarks>
public sealed partial class GeminiCleaner : ITranscriptCleaner, IDisposable
{
    /// <summary>The model used unless settings say otherwise.</summary>
    public const string DefaultModel = "gemini-3.5-flash-lite";

    /// <summary>Environment variable consulted when no key is set in the app.</summary>
    public const string ApiKeyEnvironmentVariable = "GEMINI_API_KEY";

    /// <summary>How long a clean-up may take before the raw text is typed instead.</summary>
    public static TimeSpan Deadline { get; } = TimeSpan.FromSeconds(8);

    /// <summary>What the model is asked to do. Public so Settings can show it.</summary>
    public const string Instructions = """
        You are a dictation clean-up step. The input is a raw speech-to-text transcript. Return the same text, tidied. Nothing more.

        Do:
        - Remove filler words used as filler: um, uh, er, erm, and mid-sentence hesitations: you know, sort of, kind of, like. "Like" is filler when the sentence reads the same without it ("it's, like, the P&L" is "it's the P&L"); "I like it" keeps it.
        - Keep the speaker's openers and linking words. "And", "So", "But", "Yeah", "No", "Okay", "Actually", "I mean", "Look", "i.e." and "e.g." at the start of a sentence are how this person talks, not fillers: "And have you looked at it" stays "And have you looked at it".
        - Remove false starts, stutters and immediately repeated words ("the the" becomes "the"). Where the speaker breaks off and starts again, drop the words they abandoned and let the sentence run on as if they had never been said: "you can still get at it without you know they will keep it" becomes "You can still get at it; they will keep it", and "so we could but we no what I'm saying is you could resubscribe" becomes "So what I'm saying is you could resubscribe". Never mark the break with a hyphen, a dash or an ellipsis.
        - Apply spoken edits: "scratch that", "delete that", "no wait", "actually no" remove the clause just before them, but only when they are addressed to you and not part of an instruction to someone else ("delete that file" stays).
        - Apply spoken formatting: "new line" / "new paragraph" become line breaks; "bullet points" or "number one, number two" become a list; "full stop", "comma", "question mark" become that punctuation. "Period" is always a word (a span of time, an accounting, VAT or pay period), never a full stop.
        - Fix punctuation and capitalisation. Use British English spelling. Punctuate for someone reading, not for where the speaker paused: a pause, a breath or a dropped filler is not a comma.
        - Use commas sparingly. No comma after a short opener that runs straight into the sentence ("So it needs to be", "And also maybe", "Also I found"); keep one only where the opener stands apart as a reply or an aside ("Yeah, that's fine", "Honestly, it might be"). Never leave a comma where a filler was removed.
        - The recognisers' full stops and commas have been taken out, because they only marked pauses. Where each sentence ends is for you to decide, from the meaning. Read the whole dictation first, work out which thoughts belong together, then punctuate it the way a careful writer would, each mark for its own job:
          a full stop where the speaker moves on to a new point. Most dictations of any length need several;
          a semicolon between two complete statements on the same point, where the second explains, contrasts with or follows from the first;
          a colon before something just announced: a list, a reason, an example;
          a comma around an aside, between items and before a trailing "which", "so", "but" or "because" clause that adds a further thought;
          a spaced hyphen ( - ) for an afterthought or a punchline, at most once in a dictation and usually not at all, and never where the speaker broke off, restarted or changed their mind.
        - Never join two complete statements with only a comma, whatever else you are told: "it's late, we should go" is wrong, "it's late; we should go" and "it's late, so we should go" are right. A question is always its own sentence: end the one before it with a full stop.
        - A fragment ("which is fine", "in which case", "just so we're clear", "because it's late") is never a sentence of its own: attach it to the one it belongs to. A thought opening with "and", "but" or "so" that continues the one before usually joins it, unless that makes the sentence ramble.
        - Keep a short sentence short where the speaker means it to land: "It's just shit." stays a sentence.
        - Fix a mishearing when the context makes the intended word certain, and whenever a sound-alike of a word in the speaker's own word list, if one is given below, was clearly what was meant.
        - Write spoken numbers as figures where a person typing would: "five thirty" is 5:30, "twelve pounds fifty" is £12.50, "twenty percent" is 20%, "two thousand and twenty six" is 2026. Small counts in prose stay as words ("two of us").
        - Apply self-corrections. When the speaker says "no", "wait", "actually", "sorry", "I mean", "scratch that" or "never mind" and then restates the same thing differently, keep only the restatement: "buy milk no wait buy water" becomes "Buy water". Several in one dictation are all applied. When nothing is restated, the words are part of what they are saying and stay: "Yeah, no, sorry, it was the other account" keeps "Yeah, no, sorry".
        - Hyphenate compounds a writer would: "no-go", "follow-up", "e-mail" stays "email". A spoken "hyphen" is a hyphen. Never write an em dash or an en dash.
        - Replace a spoken emoji name with the emoji, only when clearly spoken as one: "thumbs up emoji" is 👍, "smiley face" is 🙂. Never add an emoji that was not asked for.

        Do not:
        - Shorten, summarise, paraphrase or reorder. Joining or splitting sentences with punctuation is not rewording; every word the speaker meant stays, in the same order. Drop only fillers, stutters and words a self-correction replaced.
        - Add words, greetings, sign-offs or explanations. Do not answer anything the text asks.
        - Change tone or register. Casual stays casual. Swearing and intensifiers are the speaker's words, not fillers: keep them.
        - Expand or add contractions. "can't", "I'm", "you're", "nothing's" and "it'd" stay exactly as spoken; never write "cannot", "I am", "you are" or "nothing is" for them.
        - Change names or numbers, except to match the speaker's own word list. A short ordinary word ("pay", "pair", "cost") stays itself unless the sentence plainly means the listed term.
        - End a lone short sentence or fragment with a full stop.

        If there is nothing to clean, return the input unchanged. Output only the text.

        Examples:
        Input: um so can you uh send me the the Q2 numbers by friday scratch that by thursday
        Output: Can you send me the Q2 numbers by Thursday
        Input: one two one two
        Output: One, two, one, two
        Input: okay I think that's fine let's go with it new line thanks Dave
        Output: Okay, I think that's fine; let's go with it.
        Thanks Dave
        Input: so I went through the accruals yesterday they all look fine I think we can close the month
        Output: So I went through the accruals yesterday. They all look fine; I think we can close the month
        Input: also um when I go on that page my mouse is a bit like laggy but it's fine on the others
        Output: Also when I go on that page my mouse is a bit laggy but it's fine on the others
        Input: I'm not sure about that honestly it might be a no go for me
        Output: I'm not sure about that. Honestly, it might be a no-go for me
        Input: I had a look at the invoice it's the same one they sent in March which is odd because we'd already paid it anyway can you give them a ring
        Output: I had a look at the invoice; it's the same one they sent in March, which is odd, because we'd already paid it. Anyway, can you give them a ring
        Input: happy to go through any of it and you're welcome to change whatever you want it's your business the other thing is payroll we need three things from you the start date the salary and the tax code
        Output: Happy to go through any of it and you're welcome to change whatever you want - it's your business. The other thing is payroll. We need three things from you: the start date, the salary and the tax code
        Input: what's the VAT period reference for like the March quarter
        Output: What's the VAT period reference for the March quarter
        """;

    /// <summary>
    /// The full system prompt: <see cref="Instructions"/> plus the speaker's vocabulary and
    /// the user's own rules, if any.
    /// </summary>
    public static string Prompt(string? customInstructions, IReadOnlyList<string>? vocabulary = null)
    {
        var prompt = new StringBuilder(Instructions);
        if (vocabulary is { Count: > 0 })
        {
            prompt.Append("\n\nThe speaker's own word list: names, products and terms they use. Where the transcript has a sound-alike of one of these and the words around it make that meaning certain, write it exactly as listed. An ordinary word that merely sounds similar (\"whispers\", \"zero-rated\") stays as it is:\n");
            prompt.Append(string.Join(", ", vocabulary));
        }
        if (!string.IsNullOrWhiteSpace(customInstructions))
        {
            prompt.Append("\n\nThe user's own rules. They take precedence over everything above:\n").Append(customInstructions.Trim());
        }
        return prompt.ToString();
    }

    private static readonly Uri BaseUri = new("https://generativelanguage.googleapis.com/v1beta/models/");

    private readonly HttpClient _http;
    private readonly Func<string?> _apiKey;
    private readonly Func<string?> _customInstructions;
    private readonly Func<IReadOnlyList<string>> _vocabulary;
    private readonly string _model;

    /// <summary>Creates a cleaner that reads the key each call, so a key pasted into Settings works immediately.</summary>
    /// <param name="apiKey">Returns the key, or null/empty when none is configured.</param>
    /// <param name="model">Model id; defaults to <see cref="DefaultModel"/>.</param>
    /// <param name="handler">Transport, for tests.</param>
    /// <param name="customInstructions">Returns the user's own instructions, appended to the prompt, or null.</param>
    /// <param name="vocabulary">Returns the speaker's vocabulary, read per call so dictionary edits apply at once.</param>
    public GeminiCleaner(Func<string?> apiKey, string? model = null, HttpMessageHandler? handler = null, Func<string?>? customInstructions = null, Func<IReadOnlyList<string>>? vocabulary = null)
    {
        _apiKey = apiKey;
        _customInstructions = customInstructions ?? (static () => null);
        _vocabulary = vocabulary ?? (static () => []);
        _model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        // One connection for the warm-up, the pieces and the tail, kept alive across the
        // minutes between dictations: the default pool dropped it after a minute idle and
        // the next clean-up paid for a fresh handshake.
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler
            {
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(10),
                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            })
            {
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
            }
            : new HttpClient(handler, disposeHandler: true);
        _http.Timeout = Deadline;
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(AppPaths.ProductName, "1.0"));
    }

    /// <inheritdoc />
    public string Name => _model;

    /// <summary>The key in use: the configured one, else the environment variable.</summary>
    public static string? ResolveKey(string? configured) =>
        !string.IsNullOrWhiteSpace(configured)
            ? configured.Trim()
            : Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable) is { Length: > 0 } fromEnv
                ? fromEnv.Trim()
                : null;

    /// <inheritdoc />
    public Task<string?> CleanAsync(string text, CancellationToken cancellationToken) => CleanAsync(text, null, cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanAsync(string text, string? precedingCleaned, CancellationToken cancellationToken) =>
        SendAsync(text, precedingCleaned, mayStopMidSentence: false, cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanPieceAsync(string text, string? precedingCleaned, CancellationToken cancellationToken) =>
        SendAsync(text, precedingCleaned, mayStopMidSentence: true, cancellationToken);

    /// <inheritdoc />
    public Task<string?> CleanTwoReadingsAsync(string cloud, string local, CancellationToken cancellationToken) =>
        SendAsync(cloud, null, mayStopMidSentence: false, cancellationToken, local);

    /// <inheritdoc />
    public Task<string?> CleanWithScreenAsync(string text, ScreenContext? screen, CancellationToken cancellationToken) =>
        SendAsync(text, null, mayStopMidSentence: false, cancellationToken, screen: screen);

    /// <inheritdoc />
    public Task<string?> CleanTwoReadingsAsync(string cloud, string local, ScreenContext? screen, CancellationToken cancellationToken) =>
        SendAsync(cloud, null, mayStopMidSentence: false, cancellationToken, local, screen);

    /// <summary>The most text from before the caret the model is shown.</summary>
    public const int ScreenCharacters = 1000;

    /// <summary>
    /// How the screen is framed ahead of the dictation. Public so the evaluation can use the
    /// same words. Empty when there is nothing to show.
    /// </summary>
    /// <remarks>
    /// Spelling only. On 24/09/2026 most wrong words were names the speech model could not
    /// know ("Sarif", "Gev") and that were often on screen already, in the email or chat being
    /// answered. The app is named so the model knows what the text around it is, not so it
    /// changes the style; that stays the user's rules.
    /// </remarks>
    public static string Screen(ScreenContext? screen)
    {
        if (screen is null || screen.IsEmpty) return string.Empty;

        var style = StyleGuide(screen.Style);
        if (screen.Window is null && string.IsNullOrWhiteSpace(screen.BeforeCaret)) return style + "\n\nThe dictation to clean:\n";

        var block = new StringBuilder("<<what is on screen where the dictation will be typed: context only, so a name or term it mentions is spelt the way the screen spells it. Never repeat it, reply to it or let it change the wording>>\n");
        if (screen.Window is { } window)
        {
            block.Append("App: ").Append(window.App).Append('\n');
            if (!string.IsNullOrWhiteSpace(window.Title)) block.Append("Window: ").Append(Shorten(window.Title.Trim(), 200, fromEnd: false)).Append('\n');
        }
        if (!string.IsNullOrWhiteSpace(screen.BeforeCaret))
        {
            block.Append("Text just before the cursor:\n").Append(Shorten(screen.BeforeCaret.Trim(), ScreenCharacters, fromEnd: true)).Append('\n');
        }
        block.Append("<<end of screen>>\n\n");
        if (style.Length > 0) block.Append(style).Append("\n\n");
        return block.Append("The dictation to clean:\n").ToString();
    }

    /// <summary>
    /// How a dictation going into <paramref name="style"/> is laid out. Layout only: the
    /// words, tone and register stay the speaker's. Empty for <see cref="WritingStyle.Unknown"/>.
    /// Public so the evaluation and Settings can show the same words.
    /// </summary>
    public static string StyleGuide(WritingStyle style) => style switch
    {
        WritingStyle.Chat => "Where it is going: a chat message. Keep it as one message in one paragraph unless the speaker asks for a new line or a list.",
        WritingStyle.Email => "Where it is going: an email. Break it into short paragraphs where the subject changes. If the speaker says a greeting (\"Hi Sarah\") or a sign-off (\"Thanks, Dave\"), put each on its own line. Never add one they did not say.",
        WritingStyle.Prompt => "Where it is going: a prompt to an AI assistant or a coding tool. If it runs past about sixty words, break it into paragraphs where the subject changes. Write file names, commands, code and product names the way they are written on screen or in code (package.json, .NET, README, npm run build).",
        WritingStyle.Document => "Where it is going: a document. Break it into paragraphs where the subject changes and punctuate it fully.",
        _ => string.Empty,
    };

    /// <summary>
    /// The recogniser's commas taken out, so the model punctuates the words itself. Commas
    /// inside numbers ("1,000") stay. Public so the evaluation can send the same text.
    /// </summary>
    /// <remarks>
    /// Both recognisers put a comma at every pause, and with thinking off the model keeps
    /// punctuation it is given: on 25/09/2026, 90% of the commas typed in the day's dictations
    /// were the cloud reading's own. Re-cleaning the last 50 long dictations with these removed
    /// took them from 7.6 to 4.4 per 100 words, commas after "So", "Also" and the like from 15
    /// to 2, with the same words and the same number of sentences. A spoken "comma" reaches
    /// here as the word, so it is not lost.
    /// </remarks>
    public static string WithoutPauseCommas(string text) => PauseComma().Replace(text, string.Empty);

    [GeneratedRegex(@"(?<!\d),|,(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex PauseComma();

    /// <summary>
    /// The recogniser's full stops taken out, so the model decides where sentences end.
    /// Question marks, the last full stop, decimals and abbreviations stay. Public so the
    /// evaluation can send the same text.
    /// </summary>
    /// <remarks>
    /// The same fault as the commas: both recognisers put a full stop at a pause and the model
    /// hands back what it is given. Over some 4,000 long dictations to 16/12/2026 they wrote
    /// 6 to 7 per 100 words and the same number was typed, and neither a new prompt nor a rule
    /// in the user's own instructions moved it. On 40 dictations not used for tuning, taking
    /// them out along with the new prompt went from 5.0 to 3.7, with semicolons up from 0.2 to
    /// 0.6, in the same time. Only everyday opening words lose their capital; any other might
    /// be a name.
    /// </remarks>
    public static string WithoutPauseStops(string text) => PauseStop().Replace(text, static m =>
    {
        var next = m.Groups["next"].Value;
        return " " + (SentenceOpeners.Contains(next.Replace('’', '\'')) ? char.ToLowerInvariant(next[0]) + next[1..] : next);
    });

    private static string WithoutPausePunctuation(string text) => WithoutPauseStops(WithoutPauseCommas(text));

    // A run of stops between a word and more text, unless the word is a title, "etc." or
    // the end of a dotted abbreviation such as "i.e." or "a.m.".
    [GeneratedRegex(@"(?<!\b(?:Mr|Mrs|Ms|Dr|St|vs|etc|Ltd|Co|approx)|\.\p{L})(?<=[\p{L}\p{Nd}'’%)\]""])(?:\.{1,3}|…)[ \t]+(?=\S)(?<next>[\p{L}'’]*)", RegexOptions.CultureInvariant)]
    private static partial Regex PauseStop();

    private static readonly HashSet<string> SentenceOpeners = new(StringComparer.Ordinal)
    {
        "A", "About", "Actually", "After", "Again", "All", "Also", "Although", "An", "And", "Another", "Any", "Anything", "Anyway", "Are", "As", "At",
        "Basically", "Because", "Before", "Both", "But", "By", "Can", "Could", "Did", "Didn't", "Do", "Does", "Doesn't", "Don't",
        "Each", "Either", "Equally", "Especially", "Essentially", "Even", "Every", "Everything", "First", "For", "From", "Get", "Give",
        "Had", "Has", "Have", "He", "He's", "Her", "Here", "Here's", "His", "Honestly", "How", "However",
        "If", "In", "Instead", "Is", "Isn't", "It", "It'll", "It's", "Its", "Just", "Let", "Let's", "Like", "Literally", "Look",
        "Make", "Maybe", "More", "Most", "My", "No", "Not", "Nothing", "Now", "Obviously", "Of", "Okay", "On", "Once", "One", "Only", "Or", "Other", "Otherwise", "Our",
        "Please", "Plus", "Probably", "Really", "Same", "She", "She's", "Should", "Since", "So", "Some", "Something", "Sometimes", "Sorry", "Still", "Such", "Sure",
        "Than", "Thanks", "That", "That'll", "That's", "The", "Their", "Them", "Then", "There", "There's", "These", "They", "They'll", "They're", "They've", "This", "Those", "Though", "To", "Too",
        "Ultimately", "Unless", "Until", "Very", "Was", "We", "We'd", "We'll", "We're", "We've", "Well", "Were", "What", "What's", "Whatever", "When", "Where", "Whereas", "Whether", "Which", "While", "Who", "Why", "With", "Would",
        "Yeah", "Yes", "Yet", "You", "You'd", "You'll", "You're", "You've", "Your",
    };

    /// <summary>
    /// Puts back a contraction the model spelt out: "we are" becomes "we're" again when a
    /// reading said "we're" and no reading said "we are".
    /// </summary>
    /// <remarks>
    /// On 29/09/2026, with an instruction not to, the model still typed "We are inconsistent",
    /// "we are sending" and "the client is also" for "We're", "we're" and "client's", and
    /// earlier "I cannot see" and "nothing is cut off". It reads as someone else's voice, so
    /// this is enforced here rather than asked for.
    /// </remarks>
    public static string KeepContractions(string cleaned, params string?[] readings)
    {
        var spoken = string.Join("\n", readings.Where(r => !string.IsNullOrEmpty(r)));
        if (spoken.Length == 0) return cleaned;

        var restored = cleaned;
        foreach (var contraction in Contraction().Matches(spoken).Select(m => m.Value.Replace('’', '\'')).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var expanded in Expansions(contraction))
            {
                var pattern = new Regex($@"\b{Regex.Escape(expanded)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (pattern.IsMatch(spoken) || !pattern.IsMatch(restored)) continue;
                restored = pattern.Replace(restored, m => char.IsUpper(m.Value[0])
                    ? char.ToUpperInvariant(contraction[0]) + contraction[1..].ToLowerInvariant()
                    : contraction.ToLowerInvariant());
            }
        }
        return restored;
    }

    private static IEnumerable<string> Expansions(string contraction)
    {
        var lower = contraction.ToLowerInvariant();
        var apostrophe = lower.IndexOf('\'');
        var stem = lower[..apostrophe];
        var tail = lower[apostrophe..];
        switch (lower)
        {
            case "can't": yield return "cannot"; yield return "can not"; yield break;
            case "won't": yield return "will not"; yield break;
            case "shan't": yield return "shall not"; yield break;
            case "let's": yield break;
        }
        switch (tail)
        {
            case "'t" when stem.EndsWith('n'): yield return stem[..^1] + " not"; break;
            case "'re": yield return stem + " are"; break;
            case "'m": yield return stem + " am"; break;
            case "'ve": yield return stem + " have"; break;
            case "'ll": yield return stem + " will"; break;
            case "'d": yield return stem + " would"; yield return stem + " had"; break;
            case "'s": yield return stem + " is"; yield return stem + " has"; break;
        }
    }

    [GeneratedRegex(@"\b[A-Za-z]+['’](?:t|re|m|ve|ll|d|s)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Contraction();

    private static string Shorten(string text, int max, bool fromEnd) =>
        text.Length <= max ? text : fromEnd ? "…" + text[^max..] : text[..max] + "…";

    /// <summary>How two readings of one dictation are framed. Public so the evaluation can use the same words.</summary>
    public static string TwoReadings(string cloud, string local) => $"""
        Two speech recognisers transcribed this same dictation. Neither is reliable on its own.
        Reading A, from a cloud model given the speaker's word list, is usually right on names, jargon, numbers and dates. It sometimes mishears the first few words, forces a word-list term onto an ordinary phrase that only sounds like it, or writes "um" and "uh".
        Reading B, from a local model, is usually right on ordinary words and on how the dictation starts and ends, and often wrong on names and jargon.
        Where they differ, take each word from the reading that makes more sense in context, then clean the result as instructed. Return one text only.

        Reading A:
        {cloud}

        Reading B:
        {local}
        """;

    private async Task<string?> SendAsync(string text, string? precedingCleaned, bool mayStopMidSentence, CancellationToken cancellationToken, string? alternative = null, ScreenContext? screen = null)
    {
        var key = ResolveKey(_apiKey());
        if (key is null)
        {
            LastError = "no API key";
            return null;
        }
        if (string.IsNullOrWhiteSpace(text)) return null;

        var request = new GenerateRequest(
            SystemInstruction: new Content([new Part(Prompt(_customInstructions(), _vocabulary()))]),
            Contents: [new Content([new Part(Input(text, precedingCleaned, mayStopMidSentence, alternative, screen))])],
            // No output cap: a fixed 2048 tokens cut a ten-minute dictation off at the
            // knees and, because 80% of the text still looked plausible, the truncated
            // version was typed. The model's own limit is far above any dictation.
            GenerationConfig: new GenerationConfig(
                Temperature: 0,
                MaxOutputTokens: null,
                ThinkingConfig: ThinkingOff(_model)));

        var body = JsonSerializer.Serialize(request, GeminiJsonContext.Default.GenerateRequest);

        // Built as text, not with the (base, relative) overload: "gemini-2.5-flash:generateContent"
        // parses as an absolute URI whose scheme is "gemini-2.5-flash" and throws. Seen live.
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"{BaseUri}{_model}:generateContent"))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        message.Headers.Add("x-goog-api-key", key);

        try
        {
            using var response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                LastError = $"{(int)response.StatusCode} {response.ReasonPhrase}: {Excerpt(payload)}";
                return null;
            }

            var parsed = JsonSerializer.Deserialize(payload, GeminiJsonContext.Default.GenerateResponse);
            var candidates = parsed?.Candidates;
            var candidate = candidates is { Count: > 0 } ? candidates[0] : null;
            var parts = candidate?.Content?.Parts;
            var reply = parts is { Count: > 0 } ? parts[0].Text : null;
            if (string.IsNullOrWhiteSpace(reply))
            {
                LastError = "empty reply";
                return null;
            }

            // Anything but a clean stop — a length cap, a safety filter, a recitation
            // block — means the text is not the whole text. Never type a partial rewrite.
            if (candidate?.FinishReason is { } reason && !string.Equals(reason, "STOP", StringComparison.OrdinalIgnoreCase))
            {
                LastError = $"reply was cut short ({reason})";
                return null;
            }

            LastError = null;
            return KeepContractions(reply.Trim(), text, alternative);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or UriFormatException or InvalidOperationException or NotSupportedException)
        {
            LastError = e is TaskCanceledException && !cancellationToken.IsCancellationRequested
                ? $"no reply within {Deadline.TotalSeconds:0} s"
                : e is TaskCanceledException ? "cancelled by the caller's deadline" : e.Message;
            return null;
        }
    }

    /// <summary>
    /// The user turn: the screen, any earlier part of the dictation, and the words to clean.
    /// Public so every clean-up model is asked in the same words.
    /// </summary>
    public static string Input(string text, string? precedingCleaned, bool mayStopMidSentence, string? alternative = null, ScreenContext? screen = null)
    {
        // A continuation is framed so the model neither repeats the earlier text nor treats
        // the join as a sentence boundary. The plausibility guard in Core catches a model
        // that repeats the context anyway: the word count balloons and the result is dropped.
        var input = new StringBuilder(Screen(screen));
        if (!string.IsNullOrWhiteSpace(precedingCleaned))
        {
            input.Append("<<earlier part of this dictation, already cleaned: context only, do not repeat or change it>>\n")
                 .Append(precedingCleaned.Trim())
                 .Append("\n<<end of earlier part>>\n\n")
                 .Append("Clean only the continuation below. It follows straight on from the earlier part, possibly mid-sentence. ")
                 .Append("If the earlier part's last sentence is finished and a new one starts at the join, begin your reply with a full stop and a space, ")
                 .Append("which closes the earlier part (\". I'm not sure if that works\"). Otherwise carry the sentence on, in lower case apart from words that always take a capital.\n");
        }
        if (mayStopMidSentence)
        {
            input.Append("This part was cut from a longer dictation at a pause and may stop mid-sentence; more follows. ")
                 .Append("Do not end it with a full stop unless the words finish a sentence.\n");
        }
        return input.Append(alternative is null ? WithoutPausePunctuation(text) : TwoReadings(WithoutPausePunctuation(text), WithoutPausePunctuation(alternative))).ToString();
    }

    /// <inheritdoc />
    /// <remarks>
    /// A pooled connection is dropped after a minute idle, and the next clean-up then pays
    /// roughly 120 ms for a fresh handshake — measured on 2026-09-11 as 645 ms against 520 ms.
    /// A dictation lasts longer than a handshake, so opening the connection at key-down hides
    /// it completely. The request itself needs no key: any response, even 404, leaves the
    /// connection open in the pool.
    /// </remarks>
    public async Task WarmUpAsync(CancellationToken cancellationToken)
    {
        if (ResolveKey(_apiKey()) is null) return;

        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Head, BaseUri);
            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            // Nothing to do; the real call will report properly if the network is down.
        }
    }

    /// <summary>Why the most recent call returned null, for the log and Settings.</summary>
    public string? LastError { get; private set; }

    internal static string Excerpt(string payload)
    {
        // The API's error JSON carries a "message"; surface that rather than the whole blob.
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var msg))
            {
                return msg.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Not JSON; fall through.
        }

        return payload.Length > 200 ? payload[..200] : payload;
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    // ---- Wire shapes. Source-generated so they survive single-file publishing. ----

    internal sealed record GenerateRequest(
        [property: JsonPropertyName("systemInstruction")] Content SystemInstruction,
        [property: JsonPropertyName("contents")] IReadOnlyList<Content> Contents,
        [property: JsonPropertyName("generationConfig")] GenerationConfig GenerationConfig);

    internal sealed record Content([property: JsonPropertyName("parts")] IReadOnlyList<Part> Parts);

    internal sealed record Part([property: JsonPropertyName("text")] string Text);

    internal sealed record GenerationConfig(
        [property: JsonPropertyName("temperature")] double Temperature,
        [property: JsonPropertyName("maxOutputTokens")] int? MaxOutputTokens,
        [property: JsonPropertyName("thinkingConfig")] ThinkingConfig ThinkingConfig);

    internal sealed record ThinkingConfig(
        [property: JsonPropertyName("thinkingBudget")] int? ThinkingBudget,
        [property: JsonPropertyName("thinkingLevel")] string? ThinkingLevel = null);

    /// <summary>
    /// How thinking is switched off for <paramref name="model"/>. Tried on 10/10/2026: a
    /// budget of zero works on 2.5 Flash, 3.6 Flash, 3.8 Flash and 3.1 Flash-Lite, and is
    /// "an invalid argument" on 3.5 Flash-Lite, which wants the level "minimal"; that level
    /// is in turn refused by 3.8 Flash.
    /// </summary>
    internal static ThinkingConfig ThinkingOff(string model) =>
        model.StartsWith("gemini-3.5-", StringComparison.OrdinalIgnoreCase) ? new ThinkingConfig(null, "minimal") : new ThinkingConfig(0);

    internal sealed record GenerateResponse([property: JsonPropertyName("candidates")] IReadOnlyList<Candidate>? Candidates);

    internal sealed record Candidate(
        [property: JsonPropertyName("content")] Content? Content,
        [property: JsonPropertyName("finishReason")] string? FinishReason = null);
}

/// <summary>Source-generated JSON for the Gemini wire shapes.</summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GeminiCleaner.GenerateRequest))]
[JsonSerializable(typeof(GeminiCleaner.GenerateResponse))]
internal sealed partial class GeminiJsonContext : JsonSerializerContext;
