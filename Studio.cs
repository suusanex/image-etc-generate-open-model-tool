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
using Microsoft.UI.Xaml.Media.Imaging;
using Controls = Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using System.Globalization;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

ReactorApp.Run<Studio>(new WindowSpec { Title = "Anima Studio", Width = 880, Height = 870, MinWidth = 400 });

sealed class Studio : Component
{
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnimaStudio");
    Session run = new(Root);
    readonly GenerationNotifications notifications = new(Root);
    string keepWarm;
    bool notify = true, includePreview = true;
    string notificationStatus = "";
    string estimate = "";
    Microsoft.UI.Dispatching.DispatcherQueueTimer? timer;
    string prompt, negative, width, height, seed, steps, cfg;
    int samplerIndex;
    int gpuIndex;
    string requestedGpu = "Default";
    CancellationTokenSource? cancellation;
    string status = "Ready";
    string? callId;
    string? diagnostics;
    string copyStatus = "";
    string saveStatus = "";
    ModalTarget target = ModalTarget.FromEnvironment();
    byte[]? png;
    BitmapImage? preview;
    bool busy;
    bool saving;

    public Studio()
    {
        try
        {
            var settings = run.LoadSettings() ?? new();
            target = ModalTarget.FromEnvironment(settings);
            notify = settings.NotifyOnCompletion;
            includePreview = settings.IncludePreview;
        }
        catch (Exception e) { notify = includePreview = false; Fail("config", e); }
        Parameters p;
        try { p = run.Load(); }
        catch (Exception e) { Fail("settings", e); p = new(); }
        prompt = p.Prompt ?? "";
        keepWarm = p.KeepWarmSeconds.ToString();
        negative = p.Negative ?? "";
        width = p.Width.ToString();
        height = p.Height.ToString();
        seed = p.Seed.ToString();
        steps = p.Steps.ToString();
        cfg = p.Cfg.ToString(CultureInfo.InvariantCulture);
        samplerIndex = Array.IndexOf(Samplers.Names, p.Sampler);
        if (samplerIndex < 0) status = "Unsupported sampler in generation.json. Select a sampler.";
        try
        {
            gpuIndex = run.LoadGpu();
            if (gpuIndex < 0) status = "Unknown saved GPU. Select a GPU.";
        }
        catch (Exception e) { gpuIndex = -1; Fail("gpu", e); }
    }

    void ReportFailure(string summary, string code)
    {
        status = summary;
        diagnostics = GenerationDiagnostics.Format(summary, code, run.Id, DateTimeOffset.UtcNow,
            target.App, target.Environment, target.Workspace, callId, requestedGpu);
        copyStatus = "";
    }

    void Fail(string stage, Exception error)
    {
        string code = $"{stage}:{error.GetType().Name}:0x{error.HResult:X8}";
        string summary = $"Operation failed: {stage}.";
        try { run.Log(stage, code); }
        catch (Exception) { summary += " (log unavailable)"; }
        ReportFailure(summary, code);
    }

    void StartEstimate(int seconds, Action refresh)
    {
        var clock = Stopwatch.StartNew();
        var ticker = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer = ticker;
        ticker.Interval = TimeSpan.FromSeconds(1);
        estimate = $"GPU keep-warm estimate: {seconds}s remaining";
        ticker.Tick += (_, _) =>
        {
            if (ticker != timer) return;
            int left = GenerationFeedback.Remaining(seconds, clock.Elapsed);
            estimate = left > 0 ? $"GPU keep-warm estimate: {left}s remaining" : "Keep-warm estimate elapsed";
            if (left == 0) ticker.Stop();
            refresh();
        };
        ticker.Start();
    }

    async Task Generate(Action refresh)
    {
        if (busy || saving || samplerIndex < 0 || gpuIndex < 0) return;
        if (!int.TryParse(keepWarm, out int seconds) || seconds is < 2 or > 3600)
        {
            status = "Keep warm must be an integer from 2 to 3600 seconds.";
            refresh();
            return;
        }
        timer?.Stop();
        timer = null;
        estimate = notificationStatus = "";
        var elapsed = Stopwatch.StartNew();
        requestedGpu = Gpu.Options[gpuIndex].Id;
        using var cancel = new CancellationTokenSource();
        busy = true;
        callId = null;
        diagnostics = null;
        copyStatus = "";
        saveStatus = "";
        png = null;
        preview = null;
        run = new(Root);
        string stage = "input";
        try
        {
            var p = new Parameters(prompt, negative, int.Parse(width), int.Parse(height),
                long.Parse(seed), int.Parse(steps), double.Parse(cfg, NumberStyles.Float, CultureInfo.InvariantCulture),
                Samplers.Names[samplerIndex], seconds).Resolve();
            status = $"Submitting to Modal… Seed: {p.Seed}";
            refresh();
            stage = "generate";
            try { await notifications.ResetAsync(notify); }
            catch (Exception e) { notificationStatus = $"Notification setup failed: {e.GetType().Name}"; }
            var bytes = await run.Generate(p, onCall: id =>
            {
                callId = id;
                cancellation = cancel;
                status = $"Accepted by Modal; waiting for result. GPU request: {requestedGpu} | Seed: {p.Seed}";
                refresh();
            }, gpu: requestedGpu, cancel: cancel.Token, target: target);
            cancellation = null;
            stage = "preview";
            StartEstimate(seconds, refresh);
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
                throw new InvalidDataException("The PNG could not be decoded.");
            preview = bitmap;
            png = bytes;
            status = $"Seed: {p.Seed} | Sampler: {p.Sampler} | GPU request: {requestedGpu}";
            run.Log(stage, "Ready");
        }
        catch (BridgeFailure e) when (e.Code == "remote:WaitTimeoutCancelRequested")
        {
            ReportFailure("Wait timed out. Cancellation requested, not confirmed. Check Modal before retrying.", e.Code);
        }
        catch (OperationCanceledException)
        {
            ReportFailure("Local wait timed out. Remote state unknown. Check Modal before retrying.", "bridge:LocalWaitTimeout");
        }
        catch (BridgeFailure e)
        {
            ReportFailure(GenerationDiagnostics.Guidance(e.Code), e.Code);
        }
        catch (Exception e) { Fail(stage, e); }
        finally
        {
            cancellation = null;
            try
            {
                if (stage != "input")
                    notificationStatus += await notifications.ShowAsync(notify, includePreview, cancel.IsCancellationRequested,
                        png, png is null ? status : $"{requestedGpu} · {elapsed.Elapsed.TotalSeconds:F1}s · Keep warm {seconds}s");
            }
            catch (Exception e) { notificationStatus = $"Notification failed: {e.GetType().Name}"; }
            busy = false;
            refresh();
        }
    }

    public override Element Render()
    {
        var (_, update) = UseReducer(0, threadSafe: true);
        void Refresh() => update(n => n + 1);
        void SelectGpu(int index)
        {
            if (busy || index < 0 || index >= Gpu.Options.Length || index == gpuIndex) return;
            try
            {
                run.SaveGpu(index);
                if (gpuIndex < 0) status = "Ready";
                gpuIndex = index;
            }
            catch (Exception e) { Fail("gpu", e); }
            Refresh();
        }
        void Cancel()
        {
            if (cancellation is not { IsCancellationRequested: false } source) return;
            status = "Requesting cancellation…";
            source.Cancel();
            Refresh();
        }
        void SelectSampler(int index)
        {
            if (index < 0 || index >= Samplers.Names.Length || index == samplerIndex) return;
            if (samplerIndex < 0) status = "Ready";
            samplerIndex = index;
            Refresh();
        }
        void OpenDashboard()
        {
            try { Process.Start(new ProcessStartInfo(target.Dashboard.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Exception e) { Fail("dashboard", e); Refresh(); }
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
        async Task Save()
        {
            if (png is not { } bytes || busy || saving) return;
            saving = true;
            saveStatus = "";
            Refresh();
            try
            {
                var window = ReactorApp.PrimaryWindow ?? throw new InvalidOperationException("The main window is unavailable.");
                var picker = new FileSavePicker(window.AppWindow.Id)
                {
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                    SuggestedFileName = $"Anima-{DateTime.Now:yyyyMMdd-HHmmss}",
                    DefaultFileExtension = ".png",
                    ShowOverwritePrompt = true
                };
                picker.FileTypeChoices.Add("PNG", new List<string> { ".png" });
                var result = await picker.PickSaveFileAsync();
                if (result is null) return;
                await run.SaveAsync(bytes, result.Path);
                saveStatus = $"Saved: {result.Path}";
            }
            catch (Exception e) { Fail("save", e); }
            finally { saving = false; Refresh(); }
        }
        static Element PromptBox(string label, string value, Action<string> change, double minHeight) =>
            TextBox(value, change).Header(label).AcceptsReturn(true).TextWrapping().MinHeight(minHeight)
                .Set(box => Controls.ScrollViewer.SetHorizontalScrollBarVisibility(box, Controls.ScrollBarVisibility.Disabled))
                .OnSizeChanged(RemeasurePrompt);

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

        static Element WrappingRow(double spacing, params Element[] children) =>
            FlexRow(children) with
            {
                Wrap = Microsoft.UI.Reactor.Layout.FlexWrap.Wrap,
                ColumnGap = spacing,
                RowGap = spacing
            };

        return ScrollViewer(VStack(10,
            TextBlock("Anima Aesthetic 1.1"),
            PromptBox("Prompt", prompt, v => prompt = v, 96),
            PromptBox("Negative prompt", negative, v => negative = v, 72),
            WrappingRow(8,
                TextBox(width, v => width = v).Header("Width").Width(95),
                TextBox(height, v => height = v).Header("Height").Width(95),
                TextBox(steps, v => steps = v).Header("Steps").Width(95),
                TextBox(cfg, v => cfg = v).Header("CFG").Width(95),
                TextBox(seed, v => seed = v).Header("Seed (-1: random)").Width(220)),
            WrappingRow(10,
                ComboBox(Samplers.Names, samplerIndex, SelectSampler).Header("Sampler").IsEnabled(!busy),
                ComboBox(Gpu.Labels, gpuIndex, SelectGpu).Header("GPU (estimated USD, GPU only)").Width(320).IsEnabled(!busy),
                TextBox(keepWarm, v => keepWarm = v).Header("Keep warm [sec]").Width(155).IsEnabled(!busy)),
            WrappingRow(12,
                CheckBox(notify, v => { notify = v; Refresh(); }, "Notify when in background").IsEnabled(!busy),
                CheckBox(includePreview, v => { includePreview = v; Refresh(); }, "Include image preview").IsEnabled(notify && !busy)),
            WrappingRow(10, Button("Generate", () => { _ = Generate(Refresh); }).IsEnabled(!busy && !saving && samplerIndex >= 0 && gpuIndex >= 0),
                Button("Cancel", Cancel).IsEnabled(cancellation is { IsCancellationRequested: false }),
                Button("Open Modal Dashboard", OpenDashboard),
                Button("Copy Diagnostics", CopyDiagnostics).IsEnabled(diagnostics is not null)),
            TextBlock(string.Join("   ", new[] { estimate, notificationStatus, copyStatus }.Where(s => s.Length > 0))).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
            TextBlock(status).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
            TextBlock(callId is null ? $"Modal app: {target.App}" : $"Modal app: {target.App} | Call ID: {callId}").TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
            diagnostics is null ? TextBlock("") : TextBox(diagnostics).Header("Diagnostics")
                .IsReadOnly(true).AcceptsReturn(true).TextWrapping().Height(185),
            preview is null ? TextBlock("") : VStack(8,
                Button("Save PNG As…", () => { _ = Save(); }).IsEnabled(!busy && !saving),
                TextBlock(saveStatus).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
                Border(TextBlock("")).Background(new Microsoft.UI.Xaml.Media.ImageBrush { ImageSource = preview, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform }).AutomationName("Preview").Height(420))
        ).Padding(20)) with
        {
            // 子要素の測定幅を表示領域に制限し、長文は縦方向に伸ばす。
            HorizontalScrollMode = Controls.ScrollMode.Disabled,
            HorizontalScrollBarVisibility = Controls.ScrollBarVisibility.Disabled
        };
    }
}
