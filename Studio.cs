#!/usr/bin/env dotnet
#:package Microsoft.UI.Reactor@0.1.0-preview.18
#:package Microsoft.WindowsAppSDK@2.2.0
#:property OutputType=WinExe
#:property TargetFramework=net11.0-windows10.0.22621.0
#:property UseWinUI=true
#:property WindowsPackageType=None
#:property PublishAot=false
#:include ClientCore.cs

using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Globalization;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

ReactorApp.Run<Studio>("Anima Studio", width: 880, height: 870);

sealed class Studio : Component
{
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnimaStudio");
    Session run = new(Root);
    string prompt, negative, width, height, seed, steps, cfg;
    string status = "Ready";
    string? callId;
    string? diagnostics;
    string copyStatus = "";
    static readonly string ModalApp = Environment.GetEnvironmentVariable("ANIMA_MODAL_APP") is { Length: > 0 } app
        ? app : "anima-studio";
    static readonly string ModalEnvironment = Environment.GetEnvironmentVariable("ANIMA_MODAL_ENVIRONMENT") is { Length: > 0 } env
        ? env : "main";
    static readonly string? DashboardWorkspace = Environment.GetEnvironmentVariable("ANIMA_MODAL_WORKSPACE");
    static readonly Uri Dashboard = ModalDashboard.Address(DashboardWorkspace, ModalEnvironment, ModalApp);
    byte[]? png;
    BitmapImage? preview;
    bool busy;

    public Studio()
    {
        Parameters p;
        try { p = run.Load(); }
        catch (Exception e) { Fail("settings", e); p = new(); }
        prompt = p.Prompt ?? "";
        negative = p.Negative ?? "";
        width = p.Width.ToString();
        height = p.Height.ToString();
        seed = p.Seed.ToString();
        steps = p.Steps.ToString();
        cfg = p.Cfg.ToString(CultureInfo.InvariantCulture);
    }

    void ReportFailure(string summary, string code)
    {
        status = summary;
        diagnostics = GenerationDiagnostics.Format(summary, code, run.Id, DateTimeOffset.UtcNow,
            ModalApp, ModalEnvironment, DashboardWorkspace, callId);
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

    async Task Generate(Action refresh)
    {
        if (busy) return;
        busy = true;
        callId = null;
        diagnostics = null;
        copyStatus = "";
        png = null;
        preview = null;
        run = new(Root);
        string stage = "input";
        try
        {
            var p = new Parameters(prompt, negative, int.Parse(width), int.Parse(height),
                long.Parse(seed), int.Parse(steps), double.Parse(cfg, NumberStyles.Float, CultureInfo.InvariantCulture)).Resolve();
            status = $"Submitting to Modal… Seed: {p.Seed}";
            refresh();
            stage = "generate";
            var bytes = await run.Generate(p, onCall: id =>
            {
                callId = id;
                status = $"Accepted by Modal; waiting for result. Seed: {p.Seed}";
                refresh();
            });
            stage = "preview";
            using var stream = new MemoryStream(bytes).AsRandomAccessStream();
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            preview = bitmap;
            png = bytes;
            status = $"Seed: {p.Seed}";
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
        finally { busy = false; refresh(); }
    }

    public override Element Render()
    {
        var (_, update) = UseReducer(0, threadSafe: true);
        void Refresh() => update(n => n + 1);
        void OpenDashboard()
        {
            try { Process.Start(new ProcessStartInfo(Dashboard.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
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
        void Save()
        {
            if (png is null) return;
            try
            {
                status = run.Save(png, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "AnimaStudio"));
            }
            catch (Exception e) { Fail("save", e); }
            Refresh();
        }
        return ScrollViewer(VStack(10,
            TextBlock("Anima Aesthetic 1.1"),
            TextBox(prompt, v => prompt = v).Header("Prompt").AcceptsReturn(true).Height(96),
            TextBox(negative, v => negative = v).Header("Negative prompt").AcceptsReturn(true).Height(72),
            HStack(8,
                TextBox(width, v => width = v).Header("Width").Width(95),
                TextBox(height, v => height = v).Header("Height").Width(95),
                TextBox(steps, v => steps = v).Header("Steps").Width(95),
                TextBox(cfg, v => cfg = v).Header("CFG").Width(95),
                TextBox(seed, v => seed = v).Header("Seed (-1: random)").Width(220)),
            HStack(10, Button("Generate", () => { _ = Generate(Refresh); }).IsEnabled(!busy),
                Button("Save PNG", Save).IsEnabled(png != null),
                Button("Open Modal Dashboard", OpenDashboard),
                Button("Copy Diagnostics", CopyDiagnostics).IsEnabled(diagnostics is not null)),
            TextBlock(copyStatus),
            TextBlock(status).TextWrapping(Microsoft.UI.Xaml.TextWrapping.Wrap),
            TextBlock(callId is null ? $"Modal app: {ModalApp}" : $"Modal app: {ModalApp} | Call ID: {callId}"),
            diagnostics is null ? TextBlock("") : TextBox(diagnostics).Header("Diagnostics")
                .IsReadOnly(true).AcceptsReturn(true).Height(185),
            preview is null ? TextBlock("") : Border(TextBlock("")).Background(new Microsoft.UI.Xaml.Media.ImageBrush { ImageSource = preview, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform }).AutomationName("Preview").Height(420)
        ).Padding(20));
    }
}
