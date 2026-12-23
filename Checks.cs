#!/usr/bin/env dotnet
#:include ClientCore.cs

using System.Text.Json;

string root = Directory.CreateTempSubdirectory().FullName;
try
{
    var run = new Session(root);
    if (run.LoadSettings() is not null) throw new Exception("Missing settings.json");
    var defaultTarget = ModalTarget.Resolve(null, null, null, null);
    if (defaultTarget != new ModalTarget("anima-studio", "main", null)) throw new Exception("Default modal target");
    string settingsPath = Path.Combine(root, "settings.json");
    File.Copy("settings.example.json", settingsPath);
    if (ModalTarget.Resolve(run.LoadSettings(), null, null, null) != defaultTarget) throw new Exception("Settings template");
    File.WriteAllText(settingsPath, """{"modalApp":" config-app ","modalEnvironment":" config-env ","modalWorkspace":" sample "}""");
    var loadedTarget = ModalTarget.Resolve(run.LoadSettings(), null, null, null);
    if (loadedTarget != new ModalTarget("config-app", "config-env", "sample") ||
        loadedTarget.Dashboard.AbsoluteUri != "https://modal.com/apps/sample/config-env/deployed/config-app")
        throw new Exception("Modal target from settings");
    if (ModalTarget.Resolve(run.LoadSettings(), "override-app", " ", "") !=
        new ModalTarget("override-app", "config-env", "sample"))
        throw new Exception("Environment override precedence");
    if (run.LoadGpu() != 0) throw new Exception("Deployment default");
    int a10 = Array.FindIndex(Gpu.Options, g => g.Id == "A10");
    run.SaveGpu(a10);
    if (new Session(root).LoadGpu() != a10) throw new Exception("GPU persistence");
    var p = run.Load();
    if (p.KeepWarmSeconds != 60 || run.LoadSettings() is not { NotifyOnCompletion: true, IncludePreview: true })
        throw new Exception("Feedback defaults");
    File.WriteAllText(settingsPath, """{"notifyOnCompletion":false,"includePreview":false}""");
    if (run.LoadSettings() is not { NotifyOnCompletion: false, IncludePreview: false })
        throw new Exception("Feedback settings");
    if (GenerationFeedback.Remaining(60, TimeSpan.FromSeconds(12.5)) != 48 ||
        GenerationFeedback.Remaining(60, TimeSpan.FromSeconds(65)) != 0 ||
        !GenerationFeedback.ShouldNotify(true, false, false) || GenerationFeedback.ShouldNotify(true, true, false) ||
        GenerationFeedback.ShouldNotify(true, false, true) || GenerationFeedback.ShouldNotify(false, false, false))
        throw new Exception("Generation feedback");
    if (p.Width != 1024 || p.Seed != -1 || p.Sampler != "euler_ancestral") throw new Exception("Defaults");
    File.Copy("generation.example.json", Path.Combine(root, "generation.json"));
    if (run.Load() != p) throw new Exception("Template");
    foreach (var bad in new[] { p, p with { Prompt = "x", Width = 65 }, p with { Prompt = "x", Cfg = double.NaN },
        p with { Prompt = "x", KeepWarmSeconds = 1 }, p with { Prompt = "x", KeepWarmSeconds = 3601 },
        p with { Prompt = "x", Sampler = "unsupported" } })
    {
        try { bad.Resolve(); throw new Exception("Accepted invalid input"); }
        catch (ArgumentException) { }
    }
    string config = Path.Combine(root, "generation.json");
    File.WriteAllText(config, """{"keepWarmSeconds":73}""");
    if (run.Load().KeepWarmSeconds != 73) throw new Exception("Keep warm settings");
    File.WriteAllText(config, """{"prompt":"synthetic-検査","negative":"exclude-test"}""");
    if (run.Load().Sampler != "euler_ancestral") throw new Exception("Default for existing settings");
    File.WriteAllText(config, """{"prompt":"synthetic-検査","negative":"exclude-test","sampler":"er_sde"}""");
    p = run.Load();
    if (p.Sampler != "er_sde") throw new Exception("Sampler from settings");
    string? call = null;
    var bytes = await run.Generate(p, "fixture.py", id => call = id);
    if (call != "fc-fixture0123") throw new Exception("Live call ID");
    await run.Generate(p with { Seed = 46, KeepWarmSeconds = 73 }, "fixture.py", target: loadedTarget);
    if (ModalDashboard.Address("sample", "main", "test-app").AbsoluteUri !=
        "https://modal.com/apps/sample/main/deployed/test-app" ||
        ModalDashboard.Address("sample", "main", "../test-app").AbsoluteUri != "https://modal.com/apps")
        throw new Exception("Dashboard target");
    var path = Path.Combine(root, "選んだ名前.PNG");
    await run.SaveAsync(bytes, path);
    if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new Exception("Save to chosen path");
    File.WriteAllBytes(path, new byte[bytes.Length + 1]);
    await run.SaveAsync(bytes, path);
    if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new Exception("Overwrite PNG");
    var wrongExtension = Path.Combine(root, "image.jpg");
    try { await run.SaveAsync(bytes, wrongExtension); throw new Exception("Accepted a non-PNG path"); }
    catch (ArgumentException) { }
    if (File.Exists(wrongExtension)) throw new Exception("Wrote to a non-PNG path");
    try { await run.Generate(p with { Seed = 42 }, "fixture.py"); throw new Exception("Expected failure"); }
    catch (BridgeFailure e) when (e.Code == "execute:node7.OutOfMemoryError") { }
    try { await run.Generate(p with { Seed = 43 }, "fixture.py"); throw new Exception("Expected timeout"); }
    catch (BridgeFailure e) when (e.Code == "remote:WaitTimeoutCancelRequested") { }
    call = null;
    try { await run.Generate(p with { Seed = 44 }, "fixture.py", id => call = id); throw new Exception("Expected lookup failure"); }
    catch (BridgeFailure e) when (e.Code == "lookup:AppNotFound")
    {
        string summary = GenerationDiagnostics.Guidance(e.Code);
        string report = GenerationDiagnostics.Format(summary, e.Code, run.Id, DateTimeOffset.UnixEpoch,
            "test-app", "main", "sample", call, "A10");
        if (call is not null || !summary.Contains("No generation was submitted.") ||
            !report.Contains("lookup:AppNotFound") || !report.Contains("Modal app: test-app") ||
            !report.Contains("Modal environment: main") || !report.Contains(run.Id.ToString("N")) ||
            !report.Contains("Requested GPU: A10") || !report.Contains("Modal Call ID: (not recorded)") || report.Contains(p.Prompt))
            throw new Exception("Copyable lookup diagnostics");
    }
    using var cancel = new CancellationTokenSource();
    try
    {
        await run.Generate(p with { Seed = 45 }, "fixture.py", _ => cancel.Cancel(), "A10", cancel.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));
        throw new Exception("Expected cancellation");
    }
    catch (BridgeFailure e) when (e.Code == "cancel:Terminated") { }
    var log = File.ReadAllText(run.LogPath);
    if (log.Contains("synthetic") || log.Contains("exclude-test") ||
        !log.Contains("execute:node7.OutOfMemoryError") || !log.Contains("fc-fixture0123"))
        throw new Exception("Diagnostics");
    foreach (string line in File.ReadLines(run.LogPath)) using (JsonDocument.Parse(line)) { }
    Console.WriteLine("Client checks passed");
}
finally { Directory.Delete(root, true); }
