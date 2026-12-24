using Murmur.Abstractions;
using Murmur.Core;
using Murmur.Core.Sync;
using Murmur.Dictionary;
using Murmur.Speech;

namespace Murmur.App;

/// <summary>
/// Wires the app together: settings, storage, the platform layer, and the engine.
/// </summary>
/// <remarks>
/// <para>
/// The only place that knows about every layer at once. Views take what they need; nothing
/// else reaches across.
/// </para>
/// <para>
/// The platform implementations are resolved by reflection rather than referenced directly,
/// so <c>Murmur.App</c> can target plain <c>net10.0</c> and therefore be built, run and
/// headless-tested on macOS — which is the entire reason Avalonia was chosen over WPF. On any
/// non-Windows machine the lookup simply finds nothing and the app runs with inert stand-ins,
/// which is exactly what a UI test wants.
/// </para>
/// </remarks>
public sealed class Composition : IAsyncDisposable
{
    private Composition(
        AppSettings settings,
        DictionaryFile dictionary,
        TranscriptStore transcripts,
        DictationEngine? engine,
        ReloadableTranscriber? transcriber,
        IStartupRegistration? startup,
        IAudioDeviceCatalog? devices,
        bool platformAvailable,
        SuggestionStore suggestions,
        ApiKeys keys,
        SyncService? sync = null,
        IDisposable? syncClient = null)
    {
        Keys = keys;
        Sync = sync;
        _syncClient = syncClient;
        Settings = settings;
        Dictionary = dictionary;
        Suggestions = suggestions;
        Transcripts = transcripts;
        Engine = engine;
        Transcriber = transcriber;
        Startup = startup;
        Devices = devices;
        IsPlatformAvailable = platformAvailable;
    }

    private readonly IDisposable? _syncClient;

    /// <summary>The key each AI client uses: typed in Settings, else from Sidgrove Intelligence, else the environment.</summary>
    public ApiKeys Keys { get; }

    /// <summary>Sync with Sidgrove Intelligence, or null in a preview.</summary>
    public SyncService? Sync { get; }

    /// <summary>Microphone enumeration, or null where the platform offers none.</summary>
    public IAudioDeviceCatalog? Devices { get; }

    /// <summary>User preferences.</summary>
    public AppSettings Settings { get; }

    /// <summary>The correction dictionary.</summary>
    public DictionaryFile Dictionary { get; }

    /// <summary>Corrections offered because the user made the same fix by hand.</summary>
    public SuggestionStore Suggestions { get; }

    /// <summary>Transcript history.</summary>
    public TranscriptStore Transcripts { get; }

    /// <summary>The dictation engine, or null when no platform layer is available.</summary>
    public DictationEngine? Engine { get; }

    /// <summary>The speech engine wrapper, so Settings can ask whether a model is loaded.</summary>
    public ReloadableTranscriber? Transcriber { get; }

    /// <summary>Start-at-sign-in, or null where the platform offers none.</summary>
    public IStartupRegistration? Startup { get; }

    /// <summary>Whether real audio and hotkey support were found.</summary>
    public bool IsPlatformAvailable { get; }

    /// <summary>Whether the speech model is present on disk.</summary>
    public static bool IsModelInstalled => ParakeetTranscriber.Locate() is not null;

    /// <summary>
    /// A composition over the given stores with no engine or platform layer, so every window
    /// can be built and rendered headless against sample data, never the user's own files.
    /// </summary>
    public static Composition ForPreview(AppSettings settings, DictionaryFile dictionary, TranscriptStore transcripts, SuggestionStore suggestions, SyncService? sync = null) =>
        // No secret store: the managed keys are held in memory and the user's own file is never touched.
        new(settings, dictionary, transcripts, engine: null, transcriber: null, startup: null, devices: null, platformAvailable: false, suggestions,
            new ApiKeys(settings, new ManagedKeys(ManagedKeys.DefaultPath, secrets: null)), sync);

    /// <summary>Builds the object graph.</summary>
    public static Composition Create()
    {
        AppPaths.MigrateLegacyFolder();
        Log.Info($"{AppPaths.ProductName} starting: {Environment.ProcessPath} on {Environment.OSVersion}");

        // The platform layer cannot reference the log; give it a way in. Before this, a
        // ducker that had given up for good said so only in a Debug build.
        PlatformDiagnostics.Sink = message => Log.Warn($"platform: {message}");

        var settings = new AppSettings(AppSettings.DefaultPath, PlatformFactory.CreateSecretStore());
        // The keys Sidgrove Intelligence handed over at sign-in, read from disk once here and
        // from memory on every dictation; sync keeps them fresh in the background.
        var managedKeys = new ManagedKeys(ManagedKeys.DefaultPath, PlatformFactory.CreateSecretStore());
        var keys = new ApiKeys(settings, managedKeys);
        var dictionary = new DictionaryFile(DictionaryFile.DefaultPath);
        RecoverStrandedDictionaries(dictionary);
        var suggestions = new SuggestionStore(SuggestionStore.DefaultPath);
        var transcripts = new TranscriptStore(TranscriptStore.DefaultPath);
        var archive = new RecordingArchive(RecordingArchive.DefaultFolder);

        // Warm: the microphone stays open between dictations so the first word is never lost
        // to device start-up, and the moments before the key press are included.
        WarmAudioCapture? capture = PlatformFactory.CreateAudioCapture(() => settings.Data.MicrophoneDeviceId) is { } device
            ? new WarmAudioCapture(device)
            : null;

        // A different microphone chosen in Settings must be the one the next recording
        // uses; a warm stream would otherwise keep the old device open for minutes.
        var lastMicrophone = settings.Data.MicrophoneDeviceId;
        settings.Changed += (_, _) =>
        {
            if (settings.Data.MicrophoneDeviceId == lastMicrophone) return;
            lastMicrophone = settings.Data.MicrophoneDeviceId;
            capture?.ReopenDevice();
        };
        var hotkey = PlatformFactory.CreateHotkeySource(settings.Data.PushToTalkKey);
        var injector = PlatformFactory.CreateTextInjector();
        var startup = PlatformFactory.CreateStartupRegistration();
        var devices = PlatformFactory.CreateAudioDeviceCatalog();

        DictationEngine? engine = null;
        ReloadableTranscriber? transcriber = null;
        var available = capture is not null && hotkey is not null && injector is not null;

        Log.Info(available ? "platform layer loaded" : "platform layer NOT available — running inert");

        if (available)
        {
            // Resolved lazily so a model downloaded from Settings is picked up without a
            // restart. An explicit ModelDirectory in settings wins over the search paths.
            transcriber = new ReloadableTranscriber(
                () => settings.Data.ModelDirectory is { } chosen && ParakeetTranscriber.IsComplete(chosen)
                    ? chosen
                    : ParakeetTranscriber.Locate(),
                directory => new ParakeetTranscriber(directory));

            engine = new DictationEngine(
                capture!, hotkey!, transcriber, injector!,
                // The engine reads this on a pool thread mid-transcription; DictionaryFile
                // hands back an immutable snapshot, so a click in the editor cannot race it.
                () => dictionary.Entries)
            {
                InjectText = settings.Data.InjectText,
                SendWord = settings.Data.SendWord,
                SendWordAliases = settings.Data.SendWordAliases,
                SendOnlyPhrase = settings.Data.SendOnlyPhrase,
                SendOnlyAliases = settings.Data.SendOnlyAliases,
                FullStops = settings.Data.FullStops,
                Mode = settings.Data.Mode,
                SpokenCommands = settings.Data.SpokenCommands,
                RemoveFillers = settings.Data.RemoveFillers,
                NoCommaBeforeAnd = settings.Data.NoCommaBeforeAnd,
                BritishSpelling = settings.Data.BritishSpelling,
                ReviewWholeDictation = settings.Data.ReviewWholeDictation,
                JoinDictations = settings.Data.JoinDictations,
                CleanupSeesScreen = settings.Data.CleanupSeesScreen,
                MatchStyleToApp = settings.Data.MatchStyleToApp,
                Ducker = PlatformFactory.CreateAudioDucker(),
                DuckAudio = settings.Data.DuckOtherAudio,
                AiCleanup = settings.Data.AiCleanup,
                IsEnabled = settings.Data.IsEnabled,
                HotkeyModifiers = settings.Data.PushToTalkModifiers,
                // Key and model are read per call, so pasting a key into Settings, or one
                // arriving from Sidgrove Intelligence, works at once.
                Cleaner = NewCleaner(settings, keys, dictionary),
                CloudTranscriber = NewCloudTranscriber(settings, keys),
                Decisions = new JevClient(keys.Jev, settings.Data.JevBaseUrl, settings.Data.JevModel),
            };

            // Scribe takes only so many words, so when the dictionary is longer it gets the ones said most.
            // Counted off to one side, at start-up, when the dictionary changes and hourly in
            // use, because reading the history as the key goes down would hold up the dictation.
            var ranker = new KeyTermRanker(() => transcripts.Records.Select(r => r.EditedText ?? r.Text));
            void CountKeyTerms() => _ = Task.Run(() => ranker.Refresh(DictionaryCorrector.Vocabulary(dictionary.Entries)));
            engine.OrderKeyTerms = ranker.Order;
            CountKeyTerms();
            dictionary.Changed += (_, _) => CountKeyTerms();
            engine.Completed += (_, _) =>
            {
                if (ranker.Age > TimeSpan.FromHours(1)) CountKeyTerms();
            };

            // What the user makes of each dictation: kept in the history as the words that
            // should have been typed, with its recording kept for good when they changed it,
            // and a sound-alike fix is learnt: added by itself when Jev is sure or it keeps
            // happening, otherwise suggested in the Dictionary tab.
            var edits = new EditWatcher(injector!);
            var learner = new EditLearner(dictionary, suggestions, () => engine.Decisions, () => settings.Data.AddLearntFixes,
                phrase => EditLearner.TimesSaid(transcripts.Records.Select(r => r.Text), phrase));
            engine.Edits = settings.Data.LearnFromEdits ? edits : null;
            edits.Finished += (_, edit) =>
            {
                transcripts.Update(r => r.At == edit.At, r => r with { EditChecked = true, EditedText = edit.IsEdited ? edit.Final : null });
                // Only the audio of what needed amending is kept; the rest goes now.
                if (edit.IsEdited && settings.Data.KeepRecordings) archive.Keep(edit.At); else archive.Discard(edit.At);
                _ = learner.LearnAsync(edit);
            };

            var jevBase = settings.Data.JevBaseUrl;
            settings.Changed += (_, _) =>
            {
                engine.InjectText = settings.Data.InjectText;
                engine.SendWord = settings.Data.SendWord;
                engine.SendWordAliases = settings.Data.SendWordAliases;
                engine.SendOnlyPhrase = settings.Data.SendOnlyPhrase;
                engine.SendOnlyAliases = settings.Data.SendOnlyAliases;
                engine.FullStops = settings.Data.FullStops;
                engine.Mode = settings.Data.Mode;
                engine.SpokenCommands = settings.Data.SpokenCommands;
                engine.RemoveFillers = settings.Data.RemoveFillers;
                engine.NoCommaBeforeAnd = settings.Data.NoCommaBeforeAnd;
                engine.BritishSpelling = settings.Data.BritishSpelling;
                engine.ReviewWholeDictation = settings.Data.ReviewWholeDictation;
                engine.JoinDictations = settings.Data.JoinDictations;
                engine.CleanupSeesScreen = settings.Data.CleanupSeesScreen;
                engine.MatchStyleToApp = settings.Data.MatchStyleToApp;
                if (!settings.Data.LearnFromEdits) edits.Stop();
                engine.Edits = settings.Data.LearnFromEdits ? edits : null;
                engine.DuckAudio = settings.Data.DuckOtherAudio;
                engine.AiCleanup = settings.Data.AiCleanup;
                engine.IsEnabled = settings.Data.IsEnabled;
                // Idempotent both ways: warm stays warm, released stays released.
                if (settings.Data.IsEnabled) capture!.WarmUp(); else capture!.Release();
                if (engine.HotkeyVirtualKey != settings.Data.PushToTalkKey) engine.HotkeyVirtualKey = settings.Data.PushToTalkKey;
                if (engine.HotkeyModifiers != settings.Data.PushToTalkModifiers) engine.HotkeyModifiers = settings.Data.PushToTalkModifiers;
                // By name, which is the model and never the key: a transcriber made before any
                // key existed asks for the key at each dictation, so one that arrives later is used.
                if (engine.CloudTranscriber?.Name != NewCloudTranscriber(settings, keys)?.Name) engine.CloudTranscriber = NewCloudTranscriber(settings, keys);
                if (engine.Cleaner?.Name != (string.IsNullOrWhiteSpace(settings.Data.GeminiModel) ? GeminiCleaner.DefaultModel : settings.Data.GeminiModel.Trim()))
                {
                    (engine.Cleaner as IDisposable)?.Dispose();
                    engine.Cleaner = NewCleaner(settings, keys, dictionary);
                }
                // The key is read per call; only a new base or model needs a new client.
                if (engine.Decisions is JevClient jev && (jev.Name != (string.IsNullOrWhiteSpace(settings.Data.JevModel) ? JevClient.DefaultModel : settings.Data.JevModel.Trim()) || jevBase != settings.Data.JevBaseUrl))
                {
                    jevBase = settings.Data.JevBaseUrl;
                    jev.Dispose();
                    engine.Decisions = new JevClient(keys.Jev, settings.Data.JevBaseUrl, settings.Data.JevModel);
                }
            };

            // Open the microphone now rather than on the first key press: a cold stream
            // spent up to 900 ms delivering silence, which is where first words went.
            if (settings.Data.IsEnabled) capture!.WarmUp();

            engine.Completed += (_, result) =>
            {
                if (!settings.Data.KeepHistory) return;

                // Off the typing path: the text is already in the field by now.
                // Held until the edit check says whether it needed amending, so without that
                // check there is nothing to decide with and nothing is saved.
                if (settings.Data.KeepRecordings && settings.Data.LearnFromEdits && !result.Audio.IsEmpty) _ = Task.Run(() => archive.Save(result.At, result.Audio));

                transcripts.Add(new TranscriptRecord
                {
                    At = result.At,
                    AudioSeconds = result.AudioDuration.TotalSeconds,
                    ProcessingSeconds = result.ProcessingTime.TotalSeconds,
                    Text = result.Text,
                    Corrections = result.Corrections.Count > 0 ? result.Corrections : null,
                    CleanedBy = result.CleanedBy,
                    RawText = result.RawText,
                    CleanupFailed = result.CleanupFailed,
                    TranscribedBy = result.TranscribedBy,
                    LocalRawText = result.LocalRawText,
                    App = result.App,
                    Style = result.Style == WritingStyle.Unknown ? null : result.Style.ToString(),
                });
            };
        }

        // Sync with Sidgrove Intelligence: everything learnt here reaches Dave's other PCs.
        // The token is read per call, so signing in needs no new client; the engine applies
        // pulled changes through the stores, whose events then update the UI and the engine.
        var account = new SyncAccount(SyncAccount.DefaultPath, PlatformFactory.CreateSecretStore());
        var syncClient = new SidgroveSyncClient(() => account.Token, () => settings.Data.SyncServer);
        var syncEngine = new SyncEngine(syncClient, SyncEngine.DefaultStatePath, Environment.MachineName,
            dictionary, suggestions, transcripts, settings, archive);
        var sync = new SyncService(syncEngine, syncClient, account, settings,
            token => new SidgroveSignIn(settings.Data.SyncServer, Environment.MachineName, OpenBrowser).RunAsync(token))
        {
            Keys = managedKeys,
            KeyServer = syncClient,
        };
        dictionary.Changed += (_, _) => sync.Notify();
        suggestions.Changed += (_, _) => sync.Notify();
        transcripts.Changed += (_, _) => sync.Notify();
        transcripts.Updated += (_, _) => sync.Notify();
        settings.Changed += (_, _) => sync.Notify();
        sync.Start();

        return new Composition(settings, dictionary, transcripts, engine, transcriber, startup, devices, available, suggestions, keys, sync, syncClient);
    }

    /// <summary>Opens the sign-in page in the default browser.</summary>
    private static bool OpenBrowser(Uri url)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            Log.Warn($"sync: could not open the browser: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// The AI tier over the current settings and dictionary. The dictionary's correct
    /// spellings go to the model as vocabulary: the speech model on Windows cannot be
    /// biased, so this is the one tier that can hear "get pool" as "git pull".
    /// </summary>
    /// <summary>The cloud speech-to-text over the current settings, or null when it is off.</summary>
    private static IStreamingTranscriber? NewCloudTranscriber(AppSettings settings, ApiKeys keys) =>
        !settings.Data.CloudTranscription ? null
        : string.Equals(settings.Data.CloudTranscriptionProvider, "gemini", StringComparison.OrdinalIgnoreCase)
            ? new GeminiLiveTranscriber(keys.Gemini, settings.Data.CloudTranscriptionModel, settings.Data.BritishSpelling ? "en-GB" : "en-US")
            : new ElevenLabsTranscriber(keys.ElevenLabs, settings.Data.CloudTranscriptionModel);

    /// <summary>
    /// Adds back entries a copy running in another app's package sandbox wrote there. Not
    /// from inside a sandbox: there the "stranded" file is this copy's own dictionary.
    /// </summary>
    private static void RecoverStrandedDictionaries(DictionaryFile dictionary)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (AppDataRedirect.FindRedirectingPackage(localAppData, AppPaths.Root, $".package-probe-{Environment.ProcessId}") is not null) return;
            StrandedDictionaries.Recover(localAppData, dictionary, DateTimeOffset.Now);
        }
        catch (Exception e)
        {
            // Never stop the app starting over this.
            Log.Warn($"dictionary: stranded copies not checked: {e.Message}");
        }
    }

    private static ITranscriptCleaner NewCleaner(AppSettings settings, ApiKeys keys, DictionaryFile dictionary) =>
        TranscriptCleaners.CreateWithBackup(settings.Data.GeminiModel, keys.Gemini, keys.Anthropic,
            customInstructions: () => settings.Data.CustomInstructions,
            vocabulary: () => DictionaryCorrector.Vocabulary(dictionary.Entries),
            log: Log.Info);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Sync is not null) await Sync.DisposeAsync().ConfigureAwait(false);
        _syncClient?.Dispose();
        if (Engine is not null) await Engine.DisposeAsync().ConfigureAwait(false);
        Log.Info($"{AppPaths.ProductName} stopped");
    }
}
