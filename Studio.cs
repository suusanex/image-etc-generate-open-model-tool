#!/usr/bin/env dotnet
#:package Microsoft.UI.Reactor@0.1.0-preview.18
#:package Microsoft.WindowsAppSDK@2.2.0
#:property OutputType=WinExe
#:property TargetFramework=net11.0-windows10.0.22621.0
#:property UseWinUI=true
#:property WindowsPackageType=None
#:property PublishAot=false
#:include ClientCore.cs
#:include GenerationNotifications.cs

using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media.Imaging;
using Controls = Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Globalization;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

#if !ANIMA_STUB
ReactorApp.Run<Studio>(new WindowSpec { Title = "Anima Studio", Width = 1180, Height = 880, MinWidth = 420, MinHeight = 520 });
#endif

interface IGenerationWorker : IAsyncDisposable, IDisposable
{
    Task<byte[]> GenerateAsync(Guid requestId, Parameters input, Action<string>? onCall = null,
        string gpu = "Default", Func<bool>? terminateContainers = null, CancellationToken cancel = default);
}

sealed class BridgeWorkerAdapter(BridgeWorker inner) : IGenerationWorker
{
    public Task<byte[]> GenerateAsync(Guid requestId, Parameters input, Action<string>? onCall = null,
        string gpu = "Default", Func<bool>? terminateContainers = null, CancellationToken cancel = default) =>
        inner.GenerateAsync(requestId, input, onCall, gpu, terminateContainers, cancel);

    public ValueTask DisposeAsync() => inner.DisposeAsync();
    public void Dispose() => inner.Dispose();
}

sealed record GeneratedImage(
    int Number,
    Guid RequestId,
    string TempPath,
    BitmapImage Thumbnail,
    Parameters Parameters,
    string RequestedGpu,
    double ElapsedSeconds,
    int PixelWidth,
    int PixelHeight,
    DateTimeOffset CreatedAt);

static class StudioUi
{
    public static string SamplingSummary(Parameters p) => FormattableString.Invariant(
        $"{p.Model} / {p.Preset} · {p.Sampler} · {p.Scheduler} · Steps {p.Steps} · CFG {p.Cfg} · Shift {p.Shift}");

    public static Element WrappingRow(double spacing, params Element[] children) =>
        FlexRow(children) with
        {
            Wrap = Microsoft.UI.Reactor.Layout.FlexWrap.Wrap,
            ColumnGap = spacing,
            RowGap = spacing
        };

    public static async Task<BitmapImage> LoadBitmapFromFileAsync(string path, int? decodePixelWidth = null)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var randomAccess = file.AsRandomAccessStream();
        var bitmap = new BitmapImage();
        if (decodePixelWidth is int width && width > 0)
            bitmap.DecodePixelWidth = width;
        await bitmap.SetSourceAsync(randomAccess);
        if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
            throw new InvalidDataException("The PNG could not be decoded.");
        return bitmap;
    }
}

sealed class PreviewWindow : Component
{
    readonly GeneratedImage item;
    readonly Session session;
    BitmapImage? fullImage;
    string saveStatus = "";
    string loadError = "";
    bool saving;
    bool loaded;

    public PreviewWindow(GeneratedImage item, Session session)
    {
        this.item = item;
        this.session = session;
    }

    public override Element Render()
    {
        var window = UseWindow();
        var (_, update) = UseReducer(0, threadSafe: true);
        void Refresh() => update(n => n + 1);

        UseEffect(() =>
        {
            if (loaded) return;
            loaded = true;
            _ = LoadAsync(Refresh);
        });

        async Task LoadAsync(Action refresh)
        {
            try
            {
                fullImage = await StudioUi.LoadBitmapFromFileAsync(item.TempPath);
                loadError = "";
            }
            catch (Exception e)
            {
                loadError = $"Failed to load preview: {e.GetType().Name}";
            }
            refresh();
        }

        async Task SaveAsync()
        {
            if (saving) return;
            saving = true;
            saveStatus = "";
            Refresh();
            try
            {
                var owner = window ?? throw new InvalidOperationException("Preview window is unavailable.");
                var picker = new FileSavePicker(owner.AppWindow.Id)
                {
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                    SuggestedFileName = $"Anima-{item.CreatedAt:yyyyMMdd-HHmmss}-{item.Number:D4}-s{item.Parameters.Seed}",
                    DefaultFileExtension = ".png",
                    ShowOverwritePrompt = true
                };
                picker.FileTypeChoices.Add("PNG", new List<string> { ".png" });
                var result = await picker.PickSaveFileAsync();
                if (result is null) return;
                await session.SaveFileAsync(item.TempPath, result.Path, item.RequestId, item.Parameters, item.ElapsedSeconds);
                saveStatus = $"Saved: {result.Path}";
            }
            catch (Exception e)
            {
                saveStatus = $"Save failed: {e.GetType().Name}";
                try { session.Log("save", $"Failed:{e.GetType().Name}:0x{e.HResult:X8}", item.RequestId); }
                catch (Exception) { }
            }
            finally
            {
                saving = false;
                Refresh();
            }
        }

        string metadata = $"#{item.Number} · {item.PixelWidth}×{item.PixelHeight} · Seed: {item.Parameters.Seed} · " +
                          $"{StudioUi.SamplingSummary(item.Parameters)} · " +
                          $"GPU: {item.RequestedGpu} · {item.ElapsedSeconds:F1}s";

        var header = VStack(6,
            StudioUi.WrappingRow(12,
                Button("Save PNG As…", () => { _ = SaveAsync(); }).IsEnabled(!saving),
                TextBlock(metadata).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap).VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center)),
            saveStatus.Length > 0 ? TextBlock(saveStatus).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap) : null,
            loadError.Length > 0 ? TextBlock(loadError).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap) : null
        ).Padding(12);

        Element body = fullImage is not null
            ? Border(TextBlock(""))
                .Background(new Microsoft.UI.Xaml.Media.ImageBrush
                {
                    ImageSource = fullImage,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
                })
                .AutomationName($"Preview #{item.Number}")
                .Padding(8)
            : Border(TextBlock(loadError.Length > 0 ? loadError : "Loading image…").Center());

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            header.Grid(row: 0, column: 0),
            body.Grid(row: 1, column: 0));
    }
}

sealed record CountdownDisplayProps(CountdownClock Clock, string IdleText, int Generation, bool Active, Action<int> OnExpired);

// 毎秒の表示更新で親 Studio の再描画を誘発しないよう、UseReducer を使わず TextBlock.Text を直接更新する。
sealed class CountdownDisplay : Component<CountdownDisplayProps>
{
    Controls.TextBlock? textBlock;
    int liveGeneration = -1;
    string liveText = "";

    public override Element Render()
    {
        var props = Props;
        string text = props.Active && liveGeneration == props.Generation ? liveText : props.IdleText;
        if (textBlock is not null)
            textBlock.Text = text;

        UseEffect(() =>
        {
            if (textBlock is not null)
                textBlock.Text = props.Active && liveGeneration == props.Generation ? liveText : props.IdleText;
            if (!props.Active) return () => { };
            bool stopped = false;
            var ticker = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            ticker.Interval = TimeSpan.FromSeconds(1);
            ticker.Tick += (_, _) =>
            {
                // Stop() 前にキュー済みの Tick が、リセット後や停止後の世代へ影響しないようにする。
                if (stopped || !Props.Active || Props.Generation != props.Generation) return;
                int remaining = props.Clock.RemainingSeconds;
                liveGeneration = props.Generation;
                liveText = GenerationTimer.FormatRemaining(remaining);
                if (textBlock is not null)
                    textBlock.Text = liveText;
#if ANIMA_STUB
                Debug.WriteLine($"[stub] CountdownDisplay tick gen={props.Generation} rem={remaining}");
#endif
                if (remaining <= 0)
                {
                    stopped = true;
                    ticker.Stop();
                    Props.OnExpired(props.Generation);
                }
            };
            ticker.Start();
            return () =>
            {
                stopped = true;
                ticker.Stop();
            };
        }, props.Generation, props.Active);

        return TextBlock(text).FontSize(16).SemiBold().Set(tb =>
        {
            textBlock = tb;
            string current = Props.Active && liveGeneration == Props.Generation ? liveText : Props.IdleText;
            if (tb.Text != current)
                tb.Text = current;
        });
    }
}

sealed record KeepWarmEstimateProps(int Seconds, long StartTimestamp, bool Active);

sealed class KeepWarmEstimate : Component<KeepWarmEstimateProps>
{
    Controls.TextBlock? textBlock;
    long liveStart;
    string liveText = "";

    public override Element Render()
    {
        var props = Props;
        string text = liveStart == props.StartTimestamp
            ? liveText
            : $"GPU keep-warm estimate: {props.Seconds}s remaining";
        if (textBlock is not null)
            textBlock.Text = text;

        UseEffect(() =>
        {
            if (textBlock is not null)
            {
                textBlock.Text = liveStart == props.StartTimestamp
                    ? liveText
                    : $"GPU keep-warm estimate: {props.Seconds}s remaining";
            }
            if (!props.Active) return () => { };
            bool stopped = false;
            var ticker = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
            ticker.Interval = TimeSpan.FromSeconds(1);
            ticker.Tick += (_, _) =>
            {
                if (stopped) return;
                int left = GenerationFeedback.Remaining(props.Seconds, Stopwatch.GetElapsedTime(props.StartTimestamp));
                liveStart = props.StartTimestamp;
                liveText = left > 0 ? $"GPU keep-warm estimate: {left}s remaining" : "Keep-warm estimate elapsed";
                if (textBlock is not null)
                    textBlock.Text = liveText;
                if (left == 0)
                {
                    stopped = true;
                    ticker.Stop();
                }
            };
            ticker.Start();
            return () =>
            {
                stopped = true;
                ticker.Stop();
            };
        }, props.StartTimestamp, props.Active);

        return Caption(text).Foreground(Theme.SecondaryText).Set(tb =>
        {
            textBlock = tb;
            string current = liveStart == Props.StartTimestamp
                ? liveText
                : $"GPU keep-warm estimate: {Props.Seconds}s remaining";
            if (tb.Text != current)
                tb.Text = current;
        });
    }
}

sealed record StableComboBoxProps(
    string[] Items,
    int SelectedIndex,
    string Header,
    double Width,
    double MinWidth,
    bool IsEnabled,
    Action<int> OnSelectedIndexChanged)
{
    public bool Equals(StableComboBoxProps? other) =>
        other is not null &&
        ReferenceEquals(Items, other.Items) &&
        SelectedIndex == other.SelectedIndex &&
        string.Equals(Header, other.Header, StringComparison.Ordinal) &&
        Width.Equals(other.Width) &&
        MinWidth.Equals(other.MinWidth) &&
        IsEnabled == other.IsEnabled;

    public override int GetHashCode() =>
        HashCode.Combine(Items, SelectedIndex, Header, Width, MinWidth, IsEnabled);
}

// 親の再描画(onCall・画像完了等)で開いている ComboBox が再照合されスクロール位置が先頭へ戻るのを防ぐ。
sealed class StableComboBox : Component<StableComboBoxProps>
{
    Action<int>? latestHandler;

    protected override bool ShouldUpdate(StableComboBoxProps? oldProps, StableComboBoxProps? newProps)
    {
        if (newProps is not null)
            latestHandler = newProps.OnSelectedIndexChanged;
        bool update = !Equals(oldProps, newProps);
#if ANIMA_STUB
        Debug.WriteLine($"[stub] StableComboBox[{newProps?.Header}].ShouldUpdate={update}");
#endif
        return update;
    }

    public override Element Render()
    {
        var props = Props;
        latestHandler = props.OnSelectedIndexChanged;
#if ANIMA_STUB
        Debug.WriteLine($"[stub] StableComboBox[{props.Header}].Render selected={props.SelectedIndex}");
#endif
        var box = ComboBox(props.Items, props.SelectedIndex, i => latestHandler?.Invoke(i))
            .Header(props.Header)
            .IsEnabled(props.IsEnabled);
        if (!double.IsNaN(props.Width)) box = box.Width(props.Width);
        if (!double.IsNaN(props.MinWidth)) box = box.MinWidth(props.MinWidth);
        return box;
    }
}

sealed class Studio : Component
{
#if ANIMA_STUB
    static readonly string Root = StudioStubHost.PrepareRoot();
#else
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnimaStudio");
#endif
    readonly Session run = new(Root);
    readonly GenerationNotifications notifications = new(Root);
    readonly SessionImageStore? imageStore;
    readonly IGenerationWorker worker;
    readonly CountdownClock countdownClock = new();
    readonly List<GeneratedImage> images = [];
    readonly IReadOnlyList<CharacterPreset> characters;
    readonly string[] characterLabels;

    string keepWarm;
    bool notify = true, includePreview = true;
    string notificationStatus = "";
    KeepWarmEstimateProps? keepWarmEstimate;
    int countdownGeneration;
    bool countdownActive;

    int characterIndex;
    string characterWeight = CharacterPresets.DefaultWeightInput;
    string prompt, negative, width, height, seed;
    readonly ModelDefinition[] models;
    readonly string[] modelLabels;
    string[] presetLabels;
    int modelIndex, presetIndex;
    SamplingDraft sampling;
    int gpuIndex;
    string requestedGpu = "Default";

    string timeLimit = GenerationTimer.DefaultInput;
    string remainingDisplay = "05:00";
    string applyNotice = "";
    string timerNotice = "";

    Parameters? appliedDraft;
    string? appliedSnapshotKey;
    bool lastUnappliedState;

    bool running;
    bool stopAfterCurrent;
    bool cancelRequested;
    bool terminateOnCancel;
    bool appClosing;
    bool closeCleanupStarted;
    bool closeCleanupCompleted;
    Task? activeRunTask;
    string stopReason = "";
    int nextImageNumber = 1;
    int runGeneratedCount;
    string? latestPngPath;
    Guid? activeRequestId;
    CancellationTokenSource? currentCallCts;

    string status = "Ready";
    string importStatus = "";
    bool importing;
    string? callId;
    string? diagnostics;
    string copyStatus = "";
    ModalTarget target = ModalTarget.FromEnvironment();

    public Studio()
    {
        try { SessionImageStore.CleanupStaleSessions(Root); }
        catch (Exception) { }
        try { imageStore = new SessionImageStore(Root); }
        catch (Exception e) { Fail("storage", e); }

        try
        {
            var settings = run.LoadSettings() ?? new();
            target = ModalTarget.FromEnvironment(settings);
            notify = settings.NotifyOnCompletion;
            includePreview = settings.IncludePreview;
        }
        catch (Exception e) { notify = includePreview = false; Fail("config", e); }
#if ANIMA_STUB
        worker = StudioStubHost.CreateWorker(run, target);
#else
        worker = new BridgeWorkerAdapter(new BridgeWorker(run, target: target));
#endif

        Parameters p;
        try { p = run.Load(); }
        catch (Exception e) { Fail("settings", e); p = new(); }
        prompt = p.Prompt ?? "";
        keepWarm = p.KeepWarmSeconds.ToString(CultureInfo.InvariantCulture);
        negative = p.Negative ?? "";
        width = p.Width.ToString(CultureInfo.InvariantCulture);
        height = p.Height.ToString(CultureInfo.InvariantCulture);
        seed = p.Seed.ToString(CultureInfo.InvariantCulture);
        try
        {
            var skipped = new List<string>();
            models = run.LoadModels(p, skipped.Add);
            if (skipped.Count > 0)
                LogFailure("models", $"Ignored invalid models.json entries: {string.Join(", ", skipped)}", "models:InvalidEntries");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Fail("models.json: using default model", e);
            models = [ModelDefinition.Default(p)];
        }
        modelLabels = models.Select(m => m.Name).ToArray();
        presetLabels = models[0].Presets.Select(x => x.Name).ToArray();
        sampling = SamplingDraft.FromPreset(models[0], 0);
        if (sampling.SamplerIndex < 0) status = "Unsupported sampler in generation.json. Select a sampler.";
        try { characters = run.LoadCharacters(); }
        catch (Exception e) { characters = []; Fail("characters", e); }
        characterLabels = CharacterPresets.BuildLabels(characters);
        try
        {
            gpuIndex = run.LoadGpu();
            if (gpuIndex < 0) status = "Unknown saved GPU. Select a GPU.";
        }
        catch (Exception e) { gpuIndex = -1; Fail("gpu", e); }
        if (GenerationTimer.TryParseLimit(timeLimit, out int secs, out _))
            remainingDisplay = GenerationTimer.FormatRemaining(secs);
    }

    CharacterPreset? SelectedCharacter =>
        characterIndex > 0 && characterIndex <= characters.Count ? characters[characterIndex - 1] : null;

    string CurrentDraftKey() =>
        string.Join("\u001f",
            characterIndex.ToString(CultureInfo.InvariantCulture),
            SelectedCharacter is null ? "" : characterWeight.Trim(),
            prompt, negative, width.Trim(), height.Trim(), seed.Trim(), modelIndex, presetIndex,
            sampling.Steps.Trim(), sampling.Cfg.Trim(), sampling.Shift.Trim(), sampling.SamplerIndex, sampling.SchedulerIndex);

    bool HasUnappliedChanges() =>
        running && appliedSnapshotKey is not null && !string.Equals(CurrentDraftKey(), appliedSnapshotKey, StringComparison.Ordinal);

    string FormatAppliedSummary()
    {
        if (appliedDraft is not { } p) return "(none)";
        string flatPrompt = string.Join(" ", p.Prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (flatPrompt.Length > 48) flatPrompt = flatPrompt[..48] + "…";
        string seedLabel = p.Seed == -1 ? "random" : p.Seed.ToString(CultureInfo.InvariantCulture);
        return $"{p.Width}×{p.Height} · {StudioUi.SamplingSummary(p)} · Seed {seedLabel} · \"{flatPrompt}\"";
    }

    void ReportFailure(string summary, string code, Guid? requestId = null)
    {
        status = summary;
        diagnostics = GenerationDiagnostics.Format(summary, code, requestId ?? run.Id, DateTimeOffset.UtcNow,
            target.App, target.Environment, target.Workspace, callId, requestedGpu);
        copyStatus = "";
    }

    void Fail(string stage, Exception error, Guid? requestId = null) =>
        LogFailure(stage, $"Operation failed: {stage}.", $"{stage}:{error.GetType().Name}:0x{error.HResult:X8}", requestId);

    void LogFailure(string stage, string summary, string code, Guid? requestId = null)
    {
        try { run.Log(stage, code, requestId); }
        catch (Exception) { summary += " (log unavailable)"; }
        ReportFailure(summary, code, requestId);
    }

    void StartEstimate(int seconds) =>
        keepWarmEstimate = new KeepWarmEstimateProps(seconds, Stopwatch.GetTimestamp(), Active: true);

    void StopEstimate()
    {
        if (keepWarmEstimate is { Active: true } current)
            keepWarmEstimate = current with { Active = false };
    }

    void StartCountdownTimer(int limitSeconds)
    {
        countdownClock.StartOrReset(limitSeconds);
        remainingDisplay = GenerationTimer.FormatRemaining(limitSeconds);
        countdownGeneration++;
        countdownActive = true;
    }

    void StopCountdownTimer()
    {
        if (!countdownActive) return;
        countdownActive = false;
        remainingDisplay = GenerationTimer.FormatRemaining(countdownClock.RemainingSeconds);
    }

    bool HandleCountdownExpired(int generation)
    {
        if (generation != countdownGeneration || !countdownActive || appClosing || !running) return false;
        countdownActive = false;
        remainingDisplay = GenerationTimer.FormatRemaining(0);
        // PUR-001: 00:00 到達で停止を確定させ、リセットによる取消しを許可しない。
        if (!stopAfterCurrent)
        {
            stopAfterCurrent = true;
            stopReason = "Time limit reached";
            status = "Time limit reached. Finishing current image and stopping…";
        }
        return true;
    }

    void ResetTimer(Action refresh)
    {
        if (!GenerationTimer.CanReset(running, stopAfterCurrent, countdownClock.IsExpired))
            return;
        if (!GenerationTimer.TryParseLimit(timeLimit, out int limitSeconds, out string err))
        {
            timerNotice = err;
            refresh();
            return;
        }
        timerNotice = "";
        StartCountdownTimer(limitSeconds);
        refresh();
    }

    void StopAfterCurrent(Action refresh)
    {
        if (!running || stopAfterCurrent) return;
        stopAfterCurrent = true;
        stopReason = "Stopped after current image";
        StopCountdownTimer();
        status = "Stopping after the current image finishes…";
        refresh();
    }

    void CancelNow(Action refresh)
    {
        if (!running) return;
        stopAfterCurrent = true;
        cancelRequested = true;
        stopReason = "Cancelled";
        StopCountdownTimer();
        status = terminateOnCancel
            ? "Requesting cancellation and container termination…"
            : "Requesting cancellation (keeping container warm)…";
        if (currentCallCts is { IsCancellationRequested: false } cts)
            cts.Cancel();
        refresh();
    }

    void ApplyDraft(Action refresh)
    {
        if (!running || appliedDraft is null) return;
        if (!Parameters.TryParseDraft(prompt, negative, width, height, seed, sampling,
                appliedDraft.KeepWarmSeconds, out var updated, out string err,
                SelectedCharacter, characterWeight))
        {
            applyNotice = $"Apply failed: {err} (keeping previous active settings)";
            refresh();
            return;
        }
        appliedDraft = updated;
        appliedSnapshotKey = CurrentDraftKey();
        lastUnappliedState = false;
        applyNotice = "Applied. New settings will be used starting with the next image.";
        refresh();
    }

    void StartContinuous(Action refresh)
    {
        if (running || sampling.SamplerIndex < 0 || gpuIndex < 0) return;
        if (imageStore is null)
        {
            status = "Temporary session storage is unavailable.";
            refresh();
            return;
        }
        if (!int.TryParse(keepWarm.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int keepWarmSeconds) ||
            keepWarmSeconds is < 2 or > 3600)
        {
            status = "Keep warm must be an integer from 2 to 3600 seconds.";
            refresh();
            return;
        }
        if (!Parameters.TryParseDraft(prompt, negative, width, height, seed, sampling,
                keepWarmSeconds, out var initialDraft, out string paramError,
                SelectedCharacter, characterWeight))
        {
            status = paramError;
            refresh();
            return;
        }
        if (!GenerationTimer.TryParseLimit(timeLimit, out int limitSeconds, out string timerError))
        {
            timerNotice = timerError;
            status = timerError;
            refresh();
            return;
        }
        activeRunTask = RunContinuousLoopAsync(initialDraft, limitSeconds, refresh);
    }

    async Task RunContinuousLoopAsync(Parameters initialDraft, int limitSeconds, Action refresh)
    {
        keepWarmEstimate = null;
        notificationStatus = copyStatus = applyNotice = timerNotice = "";
        diagnostics = null;
        callId = null;
        requestedGpu = Gpu.Options[gpuIndex].Id;
        appliedDraft = initialDraft;
        appliedSnapshotKey = CurrentDraftKey();
        lastUnappliedState = false;
        running = true;
        stopAfterCurrent = false;
        cancelRequested = false;
        stopReason = "";
        runGeneratedCount = 0;
        latestPngPath = null;
        bool failed = false;
        var runClock = Stopwatch.StartNew();

        StartCountdownTimer(limitSeconds);
        // 前回の keep-warm 表示とそのタイマーを、通知リセットの待機前に破棄する。
        refresh();
        try { await notifications.ResetAsync(notify); }
        catch (Exception e) { notificationStatus = $"Notification setup failed: {e.GetType().Name}"; }
        refresh();

        try
        {
            while (!appClosing)
            {
                if (stopAfterCurrent || cancelRequested) break;
                if (countdownClock.IsExpired)
                {
                    stopAfterCurrent = true;
                    stopReason = "Time limit reached";
                    StopCountdownTimer();
                    break;
                }

                var requestId = Guid.NewGuid();
                activeRequestId = requestId;
                callId = null;
                var paramsForCall = appliedDraft!.Resolve();
                int imageNumber = nextImageNumber;
                var imageClock = Stopwatch.StartNew();
                using var callCts = new CancellationTokenSource();
                currentCallCts = callCts;

                status = $"#{imageNumber}: Submitting to Modal… Seed: {paramsForCall.Seed}";
                refresh();

                string stage = "generate";
                try
                {
                    var bytes = await worker.GenerateAsync(
                        requestId,
                        paramsForCall,
                        onCall: id =>
                        {
                            if (activeRequestId == requestId)
                                callId = id;
                            status = stopAfterCurrent
                                ? $"#{imageNumber}: Finishing current image before stopping… GPU: {requestedGpu} | Seed: {paramsForCall.Seed}"
                                : $"#{imageNumber}: Accepted by Modal; generating… GPU: {requestedGpu} | Seed: {paramsForCall.Seed}";
                            refresh();
                        },
                        gpu: requestedGpu,
                        terminateContainers: () => terminateOnCancel,
                        cancel: callCts.Token);

                    currentCallCts = null;
                    stage = "storage";
                    var (pixelWidth, pixelHeight) = SessionImageStore.ReadPngDimensions(bytes);
                    var tempPath = await imageStore!.WriteTempPngAsync(imageNumber, requestId, bytes);
                    stage = "thumbnail";
                    var thumbnail = await StudioUi.LoadBitmapFromFileAsync(tempPath, decodePixelWidth: 240);

                    var item = new GeneratedImage(
                        imageNumber,
                        requestId,
                        tempPath,
                        thumbnail,
                        paramsForCall,
                        requestedGpu,
                        imageClock.Elapsed.TotalSeconds,
                        pixelWidth,
                        pixelHeight,
                        DateTimeOffset.Now);

                    images.Insert(0, item);
                    nextImageNumber++;
                    runGeneratedCount++;
                    latestPngPath = tempPath;
                    run.Log("preview", "Ready", requestId);

                    if (stopAfterCurrent || cancelRequested)
                    {
                        status = $"Stopped after #{imageNumber} ({stopReason}). Generated {runGeneratedCount} image(s) in {runClock.Elapsed.TotalSeconds:F1}s.";
                        break;
                    }
                    if (countdownClock.IsExpired)
                    {
                        stopAfterCurrent = true;
                        stopReason = "Time limit reached";
                        StopCountdownTimer();
                        status = $"Time limit reached after #{imageNumber}. Generated {runGeneratedCount} image(s) in {runClock.Elapsed.TotalSeconds:F1}s.";
                        break;
                    }
                    status = $"#{imageNumber} done ({item.ElapsedSeconds:F1}s). Starting next image…";
                    refresh();
                }
                catch (BridgeFailure e) when (e.Code == "remote:WaitTimeoutCancelRequested")
                {
                    failed = true;
                    ReportFailure("Wait timed out. Cancellation requested, not confirmed. Check Modal before retrying.", e.Code, requestId);
                    break;
                }
                catch (OperationCanceledException)
                {
                    failed = true;
                    ReportFailure("Local wait timed out. Remote state unknown. Check Modal before retrying.", "bridge:LocalWaitTimeout", requestId);
                    break;
                }
                catch (BridgeFailure e)
                {
                    failed = true;
                    ReportFailure(GenerationDiagnostics.Guidance(e.Code), e.Code, requestId);
                    break;
                }
                catch (Exception e)
                {
                    failed = true;
                    Fail(stage, e, requestId);
                    break;
                }
                finally
                {
                    currentCallCts = null;
                }
            }
        }
        finally
        {
            StopCountdownTimer();
            currentCallCts = null;
            activeRequestId = null;
            running = false;
            appliedSnapshotKey = null;
            lastUnappliedState = false;
            if (!appClosing)
            {
                if (!failed && !cancelRequested)
                {
                    StartEstimate(initialDraft.KeepWarmSeconds);
                    if (stopReason.Length == 0)
                        status = $"Stopped. Generated {runGeneratedCount} image(s).";
                }
                try
                {
                    if (!cancelRequested && (failed || runGeneratedCount > 0))
                    {
                        string detail = failed
                            ? status
                            : $"{requestedGpu} · {runGeneratedCount} image(s) · {runClock.Elapsed.TotalSeconds:F1}s · Keep warm {initialDraft.KeepWarmSeconds}s";
                        notificationStatus += await notifications.ShowRunResultAsync(
                            notify, includePreview, cancelRequested, !failed, latestPngPath, detail);
                    }
                }
                catch (Exception e) { notificationStatus = $"Notification failed: {e.GetType().Name}"; }
                refresh();
            }
        }
    }

    void OpenPreview(GeneratedImage item)
    {
        var key = WindowKey.Of($"preview-{item.RequestId:N}");
        if (ReactorApp.FindWindow(key) is { } existing)
        {
            if (existing.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            existing.Activate();
            return;
        }
        var win = ReactorApp.OpenWindow(
            new WindowSpec
            {
                Key = key,
                Title = $"Anima Preview #{item.Number} · Seed {item.Parameters.Seed}",
                Width = 960,
                Height = 900,
                MinWidth = 400,
                MinHeight = 360
            },
            () => new PreviewWindow(item, run));
        win.Activate();
    }

    async Task CompleteCloseAsync(ReactorWindow primary)
    {
        try
        {
            try { currentCallCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            if (activeRunTask is { } runTask)
                await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(6)));
            await worker.DisposeAsync();
        }
        catch (Exception) { }
        finally
        {
            imageStore?.Dispose();
            closeCleanupCompleted = true;
            primary.Close();
        }
    }

    void CleanupOnClose()
    {
        if (closeCleanupCompleted) return;
        closeCleanupCompleted = true;
        appClosing = true;
        StopEstimate();
        StopCountdownTimer();
        try { currentCallCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        worker.Dispose();
        imageStore?.Dispose();
    }

    async Task SetNotifyAsync(bool value, Action refresh)
    {
        notify = value;
        refresh();
        if (value)
        {
            try { await notifications.ResetAsync(true); }
            catch (Exception e)
            {
                notificationStatus = $"Notification setup failed: {e.GetType().Name}";
                refresh();
            }
        }
    }

    public override Element Render()
    {
#if ANIMA_STUB
        int renderSeq = StudioStubHost.NextRenderSeq();
        Debug.WriteLine($"[stub] Studio.Render #{renderSeq} running={running} charIdx={characterIndex} status='{status}' callId='{callId}' images={images.Count}");
#endif
        var (_, update) = UseReducer(0, threadSafe: true);
        bool twoColumn = UseBreakpoint(880);
        void Refresh() => update(n => n + 1);

        UseEffect(() =>
        {
            if (ReactorApp.PrimaryWindow is not { } primary) return () => { };
            void OnClosing(object? sender, WindowClosingEventArgs args)
            {
                if (closeCleanupCompleted) return;
                if (!running && activeRunTask is not { IsCompleted: false })
                {
                    CleanupOnClose();
                    return;
                }
                args.Cancel = true;
                if (closeCleanupStarted) return;
                closeCleanupStarted = true;
                appClosing = true;
                stopAfterCurrent = true;
                cancelRequested = true;
                StopEstimate();
                StopCountdownTimer();
                status = "Closing: requesting remote cancellation…";
                Refresh();
                _ = CompleteCloseAsync(primary);
            }
            void OnClosed(object? sender, EventArgs args) => CleanupOnClose();
            primary.Closing += OnClosing;
            primary.Closed += OnClosed;
            return () =>
            {
                primary.Closing -= OnClosing;
                primary.Closed -= OnClosed;
            };
        }, ReactorApp.PrimaryWindow);

#if ANIMA_STUB
        UseEffect(() =>
        {
            if (ReactorApp.PrimaryWindow?.NativeWindow.Content is not Microsoft.UI.Xaml.DependencyObject root) return () => { };
            static Microsoft.UI.Xaml.Controls.ComboBox? FindCharacterCombo(Microsoft.UI.Xaml.DependencyObject node)
            {
                if (node is Microsoft.UI.Xaml.Controls.ComboBox cb && Equals(cb.Header, "Character")) return cb;
                int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    var found = FindCharacterCombo(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i));
                    if (found is not null) return found;
                }
                return null;
            }
            static void FindAllScrollViewers(Microsoft.UI.Xaml.DependencyObject node, List<Microsoft.UI.Xaml.Controls.ScrollViewer> list)
            {
                if (node is Microsoft.UI.Xaml.Controls.ScrollViewer sv) list.Add(sv);
                int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                    FindAllScrollViewers(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(node, i), list);
            }
            var dq = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                var cb = FindCharacterCombo(root);
                if (cb is null)
                {
                    Debug.WriteLine("[stub] Observer: Character ComboBox not found");
                    return;
                }
                Debug.WriteLine($"[stub] Observer attached hash={cb.GetHashCode()} selected={cb.SelectedIndex} boxItem='{cb.SelectionBoxItem}' items={cb.Items.Count}");
                cb.SelectionChanged += (_, _) => Debug.WriteLine($"[stub] WinUI.SelectionChanged selected={cb.SelectedIndex} boxItem='{cb.SelectionBoxItem}'");
                cb.DropDownOpened += (_, _) =>
                {
                    Debug.WriteLine($"[stub] WinUI.DropDownOpened selected={cb.SelectedIndex} boxItem='{cb.SelectionBoxItem}'");
                    if (cb.XamlRoot is not null && Environment.GetEnvironmentVariable("ANIMA_STUB_SCROLL_POPUP") == "1")
                    {
                        cb.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                        {
                            var popups = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(cb.XamlRoot);
                            Debug.WriteLine($"[stub] OpenPopups count={popups.Count}");
                            int pi = 0;
                            foreach (var popup in popups)
                            {
                                var svs = new List<Microsoft.UI.Xaml.Controls.ScrollViewer>();
                                if (popup.Child is not null) FindAllScrollViewers(popup.Child, svs);
                                for (int si = 0; si < svs.Count; si++)
                                {
                                    var sv = svs[si];
                                    bool ok = sv.ChangeView(null, 350, null, true);
                                    Debug.WriteLine($"[stub] Popup[{pi}].SV[{si}] name='{sv.Name}' init ok={ok} off={sv.VerticalOffset:F1}/{sv.ScrollableHeight:F1} vh={sv.ViewportHeight:F1} eh={sv.ExtentHeight:F1}");
                                }
                                pi++;
                            }
                        });
                    }
                };
                cb.DropDownClosed += (_, _) => Debug.WriteLine($"[stub] WinUI.DropDownClosed selected={cb.SelectedIndex} boxItem='{cb.SelectionBoxItem}'");
                cb.Items.VectorChanged += (_, args) => Debug.WriteLine($"[stub] WinUI.Items.VectorChanged change={args.CollectionChange} index={args.Index} count={cb.Items.Count}");
                cb.LayoutUpdated += (_, _) =>
                {
                    if (cb.IsDropDownOpen && cb.XamlRoot is not null)
                    {
                        foreach (var popup in Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(cb.XamlRoot))
                        {
                            if (popup.Child is null) continue;
                            var svs = new List<Microsoft.UI.Xaml.Controls.ScrollViewer>();
                            FindAllScrollViewers(popup.Child, svs);
                            for (int si = 0; si < svs.Count; si++)
                            {
                                var sv = svs[si];
                                double off = sv.VerticalOffset;
                                if (si == 0 && Math.Abs(off - StudioStubHost.LastPopupOffset) > 0.5)
                                {
                                    var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(cb.XamlRoot);
                                    var pos = cb.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                                    Debug.WriteLine($"[stub] PopupSV[{si}] changed {StudioStubHost.LastPopupOffset:F1} -> {off:F1} cbPos=({pos.X:F1},{pos.Y:F1}) cbSize=({cb.ActualWidth:F1},{cb.ActualHeight:F1}) cbFocus={cb.FocusState} focused={focused?.GetType().Name} isOpen={cb.IsDropDownOpen} sel={cb.SelectedIndex}");
                                    StudioStubHost.LastPopupOffset = off;
                                }
                            }
                        }
                    }
                };
            });
            return () => { };
        }, ReactorApp.PrimaryWindow);
#endif

        // IME 変換中に毎文字再描画しないよう、未適用フラグが反転したときだけ更新する。
        void UpdateDraft(Action assign)
        {
            assign();
            if (!running) return;
            bool unapplied = HasUnappliedChanges();
            if (unapplied != lastUnappliedState)
            {
                lastUnappliedState = unapplied;
                Refresh();
            }
        }

        void SelectGpu(int index)
        {
            if (running || index < 0 || index >= Gpu.Options.Length || index == gpuIndex) return;
            try
            {
                run.SaveGpu(index);
                if (gpuIndex < 0) status = "Ready";
                gpuIndex = index;
            }
            catch (Exception e) { Fail("gpu", e); }
            Refresh();
        }

        void SelectModel(int index)
        {
            if (index < 0 || index >= models.Length || index == modelIndex) return;
            modelIndex = index;
            presetLabels = models[index].Presets.Select(p => p.Name).ToArray();
            presetIndex = -1;
            SelectPreset(0);
        }

        void SelectPreset(int index)
        {
            if (index < 0 || index >= presetLabels.Length || index == presetIndex) return;
            presetIndex = index;
            SetSampling(SamplingDraft.FromPreset(models[modelIndex], index));
        }

        void SetSampling(SamplingDraft value)
        {
            if (value == sampling) return;
            if (sampling.SamplerIndex < 0 && value.SamplerIndex >= 0) status = "Ready";
            sampling = value;
            if (running) lastUnappliedState = HasUnappliedChanges();
            Refresh();
        }

        void SelectCharacter(int index)
        {
#if ANIMA_STUB
            Debug.WriteLine($"[stub] SelectCharacter old={characterIndex} new={index}");
#endif
            if (index < 0 || index >= characterLabels.Length || index == characterIndex) return;
            characterIndex = index;
            if (index == 0) characterWeight = CharacterPresets.DefaultWeightInput;
            if (running) lastUnappliedState = HasUnappliedChanges();
            Refresh();
        }

        void OpenDashboard()
        {
            try { Process.Start(new ProcessStartInfo(target.Dashboard.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Exception e) { Fail("dashboard", e); Refresh(); }
        }

        async Task LoadPromptFromPngAsync()
        {
            if (importing) return;
            var owner = ReactorApp.PrimaryWindow;
            if (owner is null)
            {
                importStatus = "Main window is unavailable.";
                Refresh();
                return;
            }
            importing = true;
            importStatus = "";
            Refresh();
            try
            {
                var picker = new FileOpenPicker(owner.AppWindow.Id)
                {
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add(".png");
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                var (found, extractedPrompt, includedCharCaptions) = await PngMetadata.ReadPromptFromFileAsync(file.Path);
                if (!found)
                {
                    importStatus = "No prompt metadata found in this PNG.";
                    return;
                }
                prompt = extractedPrompt;
                if (running) lastUnappliedState = HasUnappliedChanges();
                string fileName = Path.GetFileName(file.Path);
                importStatus = includedCharCaptions
                    ? $"Loaded prompt (including character captions) from {fileName}."
                    : $"Loaded prompt from {fileName}.";
            }
            catch (Exception e)
            {
                importStatus = $"Failed to read PNG metadata: {e.GetType().Name}";
                try { run.Log("import", $"Failed:{e.GetType().Name}:0x{e.HResult:X8}"); }
                catch (Exception) { }
            }
            finally
            {
                importing = false;
                Refresh();
            }
        }

        void CopyDiagnostics()
        {
            if (diagnostics is not { } text) return;
            try
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                copyStatus = "Diagnostics copied.";
            }
            catch (Exception)
            {
                copyStatus = "Clipboard unavailable. Select and copy the diagnostics text.";
            }
            Refresh();
        }

        static Element PromptBox(string label, string value, Action<string> change, double minHeight, double maxHeight) =>
            TextBox(value, change).Header(label).AcceptsReturn(true).TextWrapping().MinHeight(minHeight).MaxHeight(maxHeight)
                .Set(box =>
                {
                    Controls.ScrollViewer.SetHorizontalScrollBarVisibility(box, Controls.ScrollBarVisibility.Disabled);
                    Controls.ScrollViewer.SetVerticalScrollBarVisibility(box, Controls.ScrollBarVisibility.Auto);
                })
                .OnSizeChanged(RemeasurePrompt);

        static Element VerticalScroller(Element content) =>
            ScrollViewer(content) with
            {
                HorizontalScrollMode = Controls.ScrollMode.Disabled,
                HorizontalScrollBarVisibility = Controls.ScrollBarVisibility.Disabled
            };

        // WinUI が変更前の幅で算出した行数を使い続けないよう、配置後に再測定する。
        static void RemeasurePrompt(object sender, Microsoft.UI.Xaml.SizeChangedEventArgs args)
        {
            if (args.NewSize.Width != args.PreviousSize.Width && sender is Controls.TextBox box)
            {
                box.DispatcherQueue.TryEnqueue(() =>
                {
                    if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(box) > 0 &&
                        Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(box, 0) is Microsoft.UI.Xaml.FrameworkElement root &&
                        root.FindName("ContentElement") is Controls.ScrollViewer { Content: Microsoft.UI.Xaml.UIElement view })
                        view.InvalidateMeasure();
                });
            }
        }

        bool unappliedNow = HasUnappliedChanges();
        string activeSummary = running
            ? (unappliedNow
                ? $"Unapplied edits — click 'Apply to Next' to update. Active: {FormatAppliedSummary()}"
                : $"Active for next image: {FormatAppliedSummary()}")
            : "Edits apply when you click Start.";

        var feedbackLine = string.Join("   ", new[] { notificationStatus, copyStatus }.Where(s => s.Length > 0));
        Element[] feedbackItems = new Element?[]
        {
            keepWarmEstimate is null ? null : Component<KeepWarmEstimate, KeepWarmEstimateProps>(keepWarmEstimate),
            feedbackLine.Length > 0
                ? Caption(feedbackLine).Foreground(Theme.SecondaryText).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                : null
        }.OfType<Element>().ToArray();
        bool canResetTimer = GenerationTimer.CanReset(running, stopAfterCurrent, countdownClock.IsExpired);

        void OnCountdownExpired(int generation)
        {
            if (HandleCountdownExpired(generation)) Refresh();
        }

        string targetSummary = callId is null
            ? $"Modal app: {target.App}"
            : $"Modal app: {target.App} | Call ID: {callId}";

        Element statusLine = Grid(
            columns: [GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            BodyStrong(status).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap).Grid(row: 0, column: 0),
            Caption(targetSummary).Foreground(Theme.SecondaryText)
                .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                .MaxWidth(twoColumn ? 420 : 196)
                .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center)
                .Margin(12, 0, 0, 0)
                .Grid(row: 0, column: 1));

        Element controlBar = Border(
            VStack(8,
                StudioUi.WrappingRow(8,
                    Button("Start", () => StartContinuous(Refresh)).AccentButton()
                        .IsEnabled(!running && sampling.SamplerIndex >= 0 && gpuIndex >= 0)
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    Button("Apply to Next", () => ApplyDraft(Refresh))
                        .IsEnabled(running && unappliedNow)
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    HStack(8,
                        Caption("Time limit [min or MM:SS]").VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                        TextBox(timeLimit, v => timeLimit = v)
                            .AutomationName("Time limit [min or MM:SS]")
                            .Width(76)
                            .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center))
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    VStack(0,
                        Caption("Remaining").Foreground(Theme.SecondaryText),
                        Component<CountdownDisplay, CountdownDisplayProps>(new CountdownDisplayProps(
                            countdownClock,
                            remainingDisplay,
                            countdownGeneration,
                            countdownActive && running && !appClosing,
                            OnCountdownExpired)))
                        .Padding(4, 0)
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    Button("Reset Timer", () => ResetTimer(Refresh))
                        .IsEnabled(canResetTimer)
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    Button("Stop after current", () => StopAfterCurrent(Refresh))
                        .IsEnabled(running && !stopAfterCurrent)
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    Button("Cancel now", () => CancelNow(Refresh))
                        .IsEnabled(running)
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center),
                    CheckBox(terminateOnCancel, v => { terminateOnCancel = v; Refresh(); }, "Terminate container on cancel")
                        .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center)),
                VStack(4,
                    statusLine,
                    Caption(activeSummary)
                        .Foreground(unappliedNow ? Theme.SystemCaution : Theme.SecondaryText)
                        .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
                    applyNotice.Length > 0
                        ? Caption(applyNotice)
                            .Foreground(applyNotice.StartsWith("Apply failed", StringComparison.Ordinal) ? Theme.SystemCritical : Theme.SecondaryText)
                            .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                        : null,
                    timerNotice.Length > 0
                        ? Caption(timerNotice).Foreground(Theme.SystemCritical).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                        : null,
                    feedbackItems.Length > 0 ? StudioUi.WrappingRow(18, feedbackItems) : null))
        )
        .AutomationName("Control Bar")
        .Background(Theme.LayerFill)
        .BorderBrush(Theme.DividerStroke)
        .BorderThickness(bottom: 1)
        .Padding(twoColumn ? 20 : 12, 8);

        Element modelRow = UseMemo(
            () => StudioUi.WrappingRow(8,
                Component<StableComboBox, StableComboBoxProps>(new StableComboBoxProps(
                    modelLabels, modelIndex, "Model", 240, double.NaN, true, SelectModel)),
                Component<StableComboBox, StableComboBoxProps>(new StableComboBoxProps(
                    presetLabels, presetIndex, "Preset", 180, double.NaN, true, SelectPreset))
                    .WithKey(modelIndex.ToString())),
            modelLabels, modelIndex, presetLabels, presetIndex);

        Element characterRow = UseMemo(
            () => StudioUi.WrappingRow(8,
                Component<StableComboBox, StableComboBoxProps>(new StableComboBoxProps(
                    characterLabels, characterIndex, "Character", 280, double.NaN, true, SelectCharacter)),
                TextBox(characterWeight, v => UpdateDraft(() => characterWeight = v))
                    .Header("Character weight").Width(132).IsEnabled(SelectedCharacter is not null)),
            characterLabels, characterIndex, characterWeight, SelectedCharacter is not null);

        Element samplerRow = UseMemo(
            () => StudioUi.WrappingRow(8,
                Component<StableComboBox, StableComboBoxProps>(new StableComboBoxProps(
                    Samplers.Names, sampling.SamplerIndex, "Sampler", double.NaN, 180, true, i =>
                    {
                        if (i >= 0 && i < Samplers.Names.Length) SetSampling(sampling with { SamplerIndex = i });
                    })),
                Component<StableComboBox, StableComboBoxProps>(new StableComboBoxProps(
                    Samplers.Schedulers, sampling.SchedulerIndex, "Scheduler", double.NaN, 180, true, i =>
                    {
                        if (i >= 0 && i < Samplers.Schedulers.Length) SetSampling(sampling with { SchedulerIndex = i });
                    }))),
            sampling.SamplerIndex, sampling.SchedulerIndex);

        Element gpuRow = UseMemo(
            () => StudioUi.WrappingRow(12,
                Component<StableComboBox, StableComboBoxProps>(new StableComboBoxProps(
                    Gpu.Labels, gpuIndex, "GPU (estimated USD, GPU only)", 280, double.NaN, !running, SelectGpu)),
                TextBox(keepWarm, v => keepWarm = v).Header("Keep warm [sec]").Width(144).IsEnabled(!running)),
            gpuIndex, keepWarm, running);

        Element editPane = VStack(12,
            modelRow,
            characterRow,
            PromptBox("Prompt", prompt, v => UpdateDraft(() => prompt = v), 96, 260),
            PromptBox("Negative prompt", negative, v => UpdateDraft(() => negative = v), 72, 200),
            StudioUi.WrappingRow(8,
                TextBox(width, v => UpdateDraft(() => width = v)).Header("Width").Width(92),
                TextBox(height, v => UpdateDraft(() => height = v)).Header("Height").Width(92),
                TextBox(sampling.Steps, v => UpdateDraft(() => sampling = sampling with { Steps = v })).Header("Steps").Width(92),
                TextBox(sampling.Cfg, v => UpdateDraft(() => sampling = sampling with { Cfg = v })).Header("CFG").Width(92)),
            StudioUi.WrappingRow(8,
                TextBox(seed, v => UpdateDraft(() => seed = v)).Header("Seed (-1: random)").Width(180),
                TextBox(sampling.Shift, v => UpdateDraft(() => sampling = sampling with { Shift = v })).Header("Shift").Width(92)),
            samplerRow,
            StudioUi.WrappingRow(8,
                Button("Load Prompt from PNG…", () => { _ = LoadPromptFromPngAsync(); })
                    .IsEnabled(!importing)
                    .VAlign(Microsoft.UI.Xaml.VerticalAlignment.Center)),
            importStatus.Length > 0
                ? Caption(importStatus)
                    .Foreground(importStatus.StartsWith("Loaded ", StringComparison.Ordinal) ? Theme.SecondaryText : Theme.SystemCritical)
                    .TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap)
                : null,
            Border(Empty()).Height(1).Background(Theme.DividerStroke).Margin(0, 4),
            BodyStrong("Session & Diagnostics"),
            gpuRow,
            StudioUi.WrappingRow(12,
                CheckBox(notify, v => { _ = SetNotifyAsync(v, Refresh); }, "Notify when in background"),
                CheckBox(includePreview, v => { includePreview = v; Refresh(); }, "Include image preview").IsEnabled(notify)),
            StudioUi.WrappingRow(12,
                Button("Open Modal Dashboard", OpenDashboard),
                Button("Copy Diagnostics", CopyDiagnostics).IsEnabled(diagnostics is not null)),
            diagnostics is null ? null : TextBox(diagnostics).Header("Diagnostics")
                .IsReadOnly(true).AcceptsReturn(true).TextWrapping().Height(180)
        ).Padding(20);

        Element RenderThumbnailCard(GeneratedImage item) =>
            Card(VStack(8,
                Border(TextBlock(""))
                    .Background(new Microsoft.UI.Xaml.Media.ImageBrush
                    {
                        ImageSource = item.Thumbnail,
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform
                    })
                    .AutomationName($"Thumbnail #{item.Number}")
                    .Height(168)
                    .IsTabStop(true)
                    .OnTapped((_, _) => OpenPreview(item))
                    .OnKeyDown((_, e) =>
                    {
                        if (e.Key is Windows.System.VirtualKey.Enter or Windows.System.VirtualKey.Space)
                        {
                            e.Handled = true;
                            OpenPreview(item);
                        }
                    }),
                BodyStrong($"#{item.Number} · {item.PixelWidth}×{item.PixelHeight}"),
                Caption($"Seed {item.Parameters.Seed} · {item.ElapsedSeconds:F1}s"),
                Button("Open Preview", () => OpenPreview(item))
            )).Width(200).WithKey(item.RequestId.ToString("N"));

        Element galleryContent = images.Count == 0
            ? Caption("No images generated in this session yet.")
            : StudioUi.WrappingRow(12, images.Select(RenderThumbnailCard).ToArray());

        Element rightPane = VStack(12,
            SubHeading($"Generated Images ({images.Count})"),
            Caption("Select any image to open a modeless preview window for full-size view, side-by-side comparison, and PNG saving.").TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
            galleryContent
        ).Padding(20);

        if (twoColumn)
        {
            return Grid(
                columns: [GridSize.Px(500), GridSize.Star()],
                rows: [GridSize.Auto, GridSize.Star()],
                controlBar.Grid(row: 0, column: 0, columnSpan: 2),
                Border(VerticalScroller(editPane))
                    .BorderBrush(Theme.DividerStroke)
                    .BorderThickness(right: 1)
                    .Grid(row: 1, column: 0),
                VerticalScroller(rightPane).Grid(row: 1, column: 1));
        }

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            controlBar.Grid(row: 0, column: 0),
            VerticalScroller(VStack(16, editPane, rightPane)).Grid(row: 1, column: 0));
    }
}
