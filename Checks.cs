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
    if (p.KeepWarmSeconds != 15 || run.LoadSettings() is not { NotifyOnCompletion: true, IncludePreview: true })
        throw new Exception("Feedback defaults");
    File.WriteAllText(settingsPath, """{"notifyOnCompletion":false,"includePreview":false}""");
    if (run.LoadSettings() is not { NotifyOnCompletion: false, IncludePreview: false })
        throw new Exception("Feedback settings");
    if (GenerationFeedback.Remaining(60, TimeSpan.FromSeconds(12.5)) != 48 ||
        GenerationFeedback.Remaining(60, TimeSpan.FromSeconds(65)) != 0 ||
        !GenerationFeedback.ShouldNotify(true, false, false) || GenerationFeedback.ShouldNotify(true, true, false) ||
        GenerationFeedback.ShouldNotify(true, false, true) || GenerationFeedback.ShouldNotify(false, false, false))
        throw new Exception("Generation feedback");

    // Draft parsing & random seed preservation for continuous apply
    if (!Parameters.TryParseDraft("synthetic-検査", "exclude-test", "1024", "768", "-1", new("20", "4.5", 3), 15,
            out var draft, out var draftErr) || draftErr.Length != 0)
        throw new Exception($"Valid draft failed: {draftErr}");
    if (draft.Seed != -1) throw new Exception("Draft should keep Seed=-1 unresolved");
    var seedA = draft.Resolve().Seed;
    var seedB = draft.Resolve().Seed;
    if (seedA < 0 || seedB < 0 || seedA == seedB) throw new Exception("Random seed resolution");
    var sampling = new SamplingDraft("20", "4", 0);
    if (Parameters.TryParseDraft("   ", "", "1024", "1024", "-1", sampling, 15, out _, out _) ||
        Parameters.TryParseDraft("x", "", "65", "1024", "-1", sampling, 15, out _, out _) ||
        Parameters.TryParseDraft("x", "", "1024", "1024", "-2", sampling, 15, out _, out _) ||
        Parameters.TryParseDraft("x", "", "1024", "1024", "-1", sampling, 1, out _, out _))
        throw new Exception("Accepted invalid draft");
    foreach (var bad in new[] { sampling with { Steps = "0" }, sampling with { Cfg = "NaN" },
        sampling with { SamplerIndex = -1 }, sampling with { SchedulerIndex = -1 }, sampling with { Shift = "0" },
        sampling with { Shift = "NaN" }, sampling with { Shift = "101" }, sampling with { UnetName = @"..\x.safetensors" } })
        if (Parameters.TryParseDraft("x", "", "1024", "1024", "-1", bad, 15, out _, out _))
            throw new Exception($"Accepted invalid sampling: {bad}");

    // Character presets loading, weight parsing, and prefix prompt composition
    if (run.LoadCharacters().Length != 0) throw new Exception("Missing characters.json");
    if (!CharacterPresets.BuildLabels([]).SequenceEqual(["(None)"])) throw new Exception("Empty character labels");
    string charactersPath = Path.Combine(root, "characters.json");
    File.Copy("characters.example.json", charactersPath);
    var exampleChars = run.LoadCharacters();
    if (exampleChars.Length != 1 ||
        exampleChars[0] != new CharacterPreset("Sample Character (Series)", @"sample_character \(series\)"))
        throw new Exception("Characters template");
    if (!CharacterPresets.BuildLabels(exampleChars).SequenceEqual(["(None)", "Sample Character (Series)"]))
        throw new Exception("Character labels");
    File.WriteAllText(charactersPath, "{}");
    if (run.LoadCharacters().Length != 0) throw new Exception("Empty object characters.json");
    File.WriteAllText(charactersPath, """{"characters":[]}""");
    if (run.LoadCharacters().Length != 0) throw new Exception("Empty array characters.json");
    File.WriteAllText(charactersPath,
        """{"version":1,"defaultSort":"manual","characters":[{"id":"char-1","group":"Series A","sortOrder":10,"name":" Test Char (A) ","tag":" test_char \\(a\\) "}]}""");
    var loadedChars = run.LoadCharacters();
    if (loadedChars.Length != 1 ||
        loadedChars[0] != new CharacterPreset("Test Char (A)", @"test_char \(a\)"))
        throw new Exception("Future-extensible characters.json");
    foreach (var badChars in new[]
    {
        "null",
        "[]",
        "{invalid",
        """{"characters":[null]}""",
        """{"characters":[{"name":"","tag":"x"}]}""",
        """{"characters":[{"name":"x","tag":"   "}]}"""
    })
    {
        File.WriteAllText(charactersPath, badChars);
        try { run.LoadCharacters(); throw new Exception($"Accepted invalid characters.json: {badChars}"); }
        catch (JsonException) { }
    }
    var charA = loadedChars[0];
    foreach (var neutralWeight in new[] { "1", "1.0", "1.00" })
    {
        if (!Parameters.TryParseDraft("synthetic-検査", "exclude-test", "1024", "768", "-1", new("20", "4.5", 0), 15,
                out var cDraft, out var cErr, charA, neutralWeight) ||
            cErr.Length != 0 ||
            cDraft.Prompt != @"test_char \(a\), synthetic-検査")
            throw new Exception($"Neutral weight '{neutralWeight}' failed: {cErr} / {cDraft?.Prompt}");
    }
    foreach (var (weightInput, expected) in new[]
    {
        ("1.2", @"(test_char \(a\):1.2), synthetic-検査"),
        ("1.20", @"(test_char \(a\):1.2), synthetic-検査"),
        ("0.85", @"(test_char \(a\):0.85), synthetic-検査"),
        ("10", @"(test_char \(a\):10), synthetic-検査")
    })
    {
        if (!Parameters.TryParseDraft("synthetic-検査", "exclude-test", "1024", "768", "-1", new("20", "4.5", 0), 15,
                out var wDraft, out var wErr, charA, weightInput) ||
            wErr.Length != 0 ||
            wDraft.Prompt != expected)
            throw new Exception($"Weight '{weightInput}' failed: {wErr} / {wDraft?.Prompt}");
    }
    if (!Parameters.TryParseDraft("  synthetic-検査", "exclude-test", "1024", "768", "-1", new("20", "4.5", 0), 15,
            out var trimmedDraft, out _, charA, "1") ||
        trimmedDraft.Prompt != @"test_char \(a\), synthetic-検査")
        throw new Exception($"Leading whitespace trim failed: {trimmedDraft?.Prompt}");
    foreach (var emptyPrompt in new[] { "", "   " })
    {
        if (Parameters.TryParseDraft(emptyPrompt, "", "1024", "1024", "-1", sampling, 15,
                out _, out var reqErr, charA, "1.2") || reqErr != "Prompt is required.")
            throw new Exception($"Character selection must still require positive prompt: '{emptyPrompt}' / '{reqErr}'");
    }
    foreach (var badWeight in new[] { "", "   ", "0", "-1", "10.01", "1,2", "NaN", "1e2", "abc" })
    {
        if (Parameters.TryParseDraft("synthetic-検査", "", "1024", "1024", "-1", sampling, 15,
                out _, out _, charA, badWeight))
            throw new Exception($"Accepted invalid character weight: '{badWeight}'");
    }
    if (!Parameters.TryParseDraft("synthetic-検査", "", "1024", "1024", "-1", sampling, 15,
            out var noneDraft, out var noneErr, null, "abc") ||
        noneErr.Length != 0 || noneDraft.Prompt != "synthetic-検査")
        throw new Exception($"Unselected character should ignore weight field: {noneErr} / {noneDraft?.Prompt}");

    // Timer parsing, countdown reset, and PUR-001 post-expiry lockout
    if (!GenerationTimer.TryParseLimit("5", out int lim5, out _) || lim5 != 300 ||
        GenerationTimer.FormatRemaining(lim5) != "05:00" ||
        !GenerationTimer.TryParseLimit("0:30", out int lim30, out _) || lim30 != 30 ||
        GenerationTimer.FormatRemaining(lim30) != "00:30" ||
        !GenerationTimer.TryParseLimit("120:00", out int limMax, out _) || limMax != 7200)
        throw new Exception("Timer limit parsing");
    foreach (var badLimit in new[] { "", "0", "-1", "121", "0:09", "1:60", "120:01", "5:5", "abc" })
    {
        if (GenerationTimer.TryParseLimit(badLimit, out _, out _))
            throw new Exception($"Accepted invalid time limit: {badLimit}");
    }
    TimeSpan fakeNow = TimeSpan.Zero;
    var clock = new CountdownClock(() => fakeNow);
    clock.StartOrReset(60);
    fakeNow = TimeSpan.FromSeconds(45);
    if (clock.RemainingSeconds != 15 || clock.IsExpired) throw new Exception("Clock midpoint");
    if (!GenerationTimer.CanReset(running: true, stopAfterCurrent: false, isExpired: clock.IsExpired))
        throw new Exception("CanReset should allow active countdown");
    clock.StartOrReset(120);
    if (clock.RemainingSeconds != 120 || clock.IsExpired) throw new Exception("Clock reset");
    fakeNow = TimeSpan.FromSeconds(165);
    if (clock.RemainingSeconds != 0 || !clock.IsExpired) throw new Exception("Clock expiry");
    if (GenerationTimer.CanReset(running: true, stopAfterCurrent: false, isExpired: clock.IsExpired) ||
        GenerationTimer.CanReset(running: true, stopAfterCurrent: true, isExpired: false) ||
        GenerationTimer.CanReset(running: false, stopAfterCurrent: false, isExpired: false))
        throw new Exception("PUR-001: CanReset must reject expired, stopping, or stopped state");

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

    var modelsPath = Path.Combine(root, "models.json");
    var problems = new List<string>();
    var legacy = run.LoadModels(p, problems.Add).Single();
    if (legacy.Presets.Single().Sampler != "er_sde") throw new Exception("Legacy sampler lost");
    File.Copy("models.example.json", modelsPath);
    var models = run.LoadModels(p, problems.Add);
    if (problems.Count != 0 || models.Length < 2 || models.Any(m => m.Presets.Length < 2) ||
        models[0].Presets[0].Sampler != "euler_ancestral") throw new Exception("Model template or priority");
    File.WriteAllText(modelsPath, """
        {"models":[null,{"name":"bad","unetName":"../bad.safetensors","presets":[{}]},
          {"name":"別モデル","unetName":"custom.safetensors","presets":[
            {"name":"標準","sampler":"er_sde","steps":30,"cfg":4},
            {"name":"bad","sampler":"euler","steps":"bad","cfg":5},
            {"name":"bad2","sampler":"euler","steps":20,"cfg":5,"scheduler":"unsupported"},
            {"name":"比較","sampler":"dpmpp_2m","steps":16,"cfg":3,"shift":1.5}]}]}
        """);
    var other = run.LoadModels(p, problems.Add).Single();
    var standard = SamplingDraft.FromPreset(other, 0);
    if (problems.Count != 4 || other.Presets.Length != 2 || standard.Shift != "3" ||
        Samplers.Schedulers[standard.SchedulerIndex] != "simple") throw new Exception("Partial model config");
    var edited = SamplingDraft.FromPreset(other, 1) with
    {
        Steps = "23", Cfg = "5.5", Shift = "2.75", SamplerIndex = Array.IndexOf(Samplers.Names, "euler"),
        SchedulerIndex = Array.IndexOf(Samplers.Schedulers, "sgm_uniform")
    };
    if (!Parameters.TryParseDraft("synthetic-更新後", p.Negative, "832", "1216", "10", edited, 15,
            out var applied, out var applyError) || applied is not { Width: 832, Height: 1216, Seed: 10,
            Negative: "exclude-test", Model: "別モデル", Preset: "比較", UnetName: "custom.safetensors" })
        throw new Exception($"Edited preset: {applyError}");

    // Existing single-shot bridge checks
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
    using (var cancel = new CancellationTokenSource())
    {
        try
        {
            await run.Generate(p with { Seed = 45 }, "fixture.py", _ => cancel.Cancel(), "A10", cancel.Token)
                .WaitAsync(TimeSpan.FromSeconds(10));
            throw new Exception("Expected cancellation");
        }
        catch (BridgeFailure e) when (e.Code == "cancel:Terminated") { }
    }

    // SessionImageStore & SaveFileAsync checks
    var staleDir = Path.Combine(root, "sessions", "stale-crash-session");
    Directory.CreateDirectory(staleDir);
    File.WriteAllBytes(Path.Combine(staleDir, "leftover.png"), bytes);
    using (var store = new SessionImageStore(root, "active-session"))
    {
        SessionImageStore.CleanupStaleSessions(root);
        if (Directory.Exists(staleDir)) throw new Exception("Stale unlocked session was not cleaned");
        if (!Directory.Exists(store.SessionDirectory)) throw new Exception("Active locked session was deleted");
        var dims = SessionImageStore.ReadPngDimensions(bytes);
        if (dims != (1, 1)) throw new Exception($"Unexpected PNG dimensions: {dims}");
        try { SessionImageStore.ReadPngDimensions("not-a-png"u8); throw new Exception("Accepted invalid PNG"); }
        catch (InvalidDataException) { }
        var tempPng = await store.WriteTempPngAsync(1, Guid.NewGuid(), bytes);
        var savedFromFile = Path.Combine(root, "コピー保存.PNG");
        await run.SaveFileAsync(tempPng, savedFromFile);
        if (!File.ReadAllBytes(savedFromFile).SequenceEqual(bytes)) throw new Exception("SaveFileAsync copy mismatch");
        File.WriteAllBytes(savedFromFile, new byte[bytes.Length + 3]);
        await run.SaveFileAsync(tempPng, savedFromFile);
        if (!File.ReadAllBytes(savedFromFile).SequenceEqual(bytes)) throw new Exception("SaveFileAsync overwrite mismatch");
        try { await run.SaveFileAsync(tempPng, wrongExtension); throw new Exception("SaveFileAsync accepted .jpg"); }
        catch (ArgumentException) { }

        // PNG metadata embedding checks (NovelAI-style tEXt/iTXt chunks + CRC32 + Comment JSON)
        static Dictionary<string, (string Type, string Value)> ReadTextChunks(byte[] pngBytes)
        {
            static uint Crc32(ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> chunkData)
            {
                uint crc = 0xFFFFFFFFu;
                foreach (byte b in chunkType.ToArray().Concat(chunkData.ToArray()))
                {
                    crc ^= b;
                    for (int k = 0; k < 8; k++)
                        crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
                }
                return ~crc;
            }
            var result = new Dictionary<string, (string Type, string Value)>();
            int off = 8;
            bool sawIhdr = false, sawIend = false;
            while (off < pngBytes.Length)
            {
                int len = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(off, 4));
                var typeSpan = pngBytes.AsSpan(off + 4, 4);
                string type = System.Text.Encoding.ASCII.GetString(typeSpan);
                var dataSpan = pngBytes.AsSpan(off + 8, len);
                uint expectedCrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(off + 8 + len, 4));
                if (Crc32(typeSpan, dataSpan) != expectedCrc)
                    throw new Exception($"CRC32 mismatch in chunk {type}");
                if (type == "IHDR") sawIhdr = true;
                else if (type == "IEND") sawIend = true;
                else if (type == "tEXt")
                {
                    int nul = dataSpan.IndexOf((byte)0);
                    string key = System.Text.Encoding.ASCII.GetString(dataSpan[..nul]);
                    string val = System.Text.Encoding.ASCII.GetString(dataSpan[(nul + 1)..]);
                    result[key] = (type, val);
                }
                else if (type == "iTXt")
                {
                    int nul1 = dataSpan.IndexOf((byte)0);
                    string key = System.Text.Encoding.ASCII.GetString(dataSpan[..nul1]);
                    if (dataSpan[nul1 + 1] != 0 || dataSpan[nul1 + 2] != 0)
                        throw new Exception("Expected uncompressed iTXt chunk");
                    int nul2 = nul1 + 3 + dataSpan[(nul1 + 3)..].IndexOf((byte)0);
                    int nul3 = nul2 + 1 + dataSpan[(nul2 + 1)..].IndexOf((byte)0);
                    string val = System.Text.Encoding.UTF8.GetString(dataSpan[(nul3 + 1)..]);
                    result[key] = (type, val);
                }
                off += 12 + len;
            }
            if (!sawIhdr || !sawIend || off != pngBytes.Length)
                throw new Exception("Malformed PNG chunk framing");
            return result;
        }

        var asciiParams = new Parameters("{super quality}+, {ultra-detailed}+, sample_tag", "lowres, worst quality", 832, 1216, 1807047695, 28, 5.5, "euler_ancestral", 15);
        var savedWithMeta = Path.Combine(root, "with-meta.png");
        await run.SaveFileAsync(tempPng, savedWithMeta, Guid.NewGuid(), asciiParams, 12.3456);
        var metaBytes = File.ReadAllBytes(savedWithMeta);
        if (SessionImageStore.ReadPngDimensions(metaBytes) != (1, 1)) throw new Exception("Metadata broke PNG dimensions");
        var metaChunks = ReadTextChunks(metaBytes);
        if (metaChunks["Title"] != ("tEXt", "Anima Studio generated image") ||
            metaChunks["Description"] != ("tEXt", asciiParams.Prompt) ||
            metaChunks["Software"] != ("tEXt", "Anima Studio") ||
            metaChunks["Source"] != ("tEXt", "Anima Aesthetic 1.1") ||
            metaChunks["Generation time"] != ("tEXt", "12.346") ||
            metaChunks["Comment"].Type != "tEXt")
            throw new Exception("Unexpected ASCII PNG metadata chunks");
        if (metaChunks["Comment"].Value.Contains(@"\u002B"))
            throw new Exception("Plus sign should not be escaped in Comment JSON");
        using (var commentDoc = JsonDocument.Parse(metaChunks["Comment"].Value))
        {
            var r = commentDoc.RootElement;
            if (r.GetProperty("prompt").GetString() != asciiParams.Prompt ||
                r.GetProperty("uc").GetString() != asciiParams.Negative ||
                r.GetProperty("steps").GetInt32() != 28 ||
                r.GetProperty("width").GetInt32() != 832 ||
                r.GetProperty("height").GetInt32() != 1216 ||
                r.GetProperty("scale").GetDouble() != 5.5 ||
                r.GetProperty("seed").GetInt64() != 1807047695 ||
                r.GetProperty("sampler").GetString() != "euler_ancestral" ||
                r.GetProperty("scheduler").GetString() != "simple")
                throw new Exception("Unexpected Comment JSON values");
        }

        // Non-ASCII prompt uses uncompressed UTF-8 iTXt without mojibake
        var utf8Params = applied.Resolve() with { Prompt = "テスト画像, {super quality}+" };
        var utf8Chunks = ReadTextChunks(PngMetadata.Embed(bytes, utf8Params, null));
        if (utf8Chunks.ContainsKey("Generation time"))
            throw new Exception("Generation time should be omitted when null");
        if (utf8Chunks["Source"] != ("iTXt", "別モデル") || utf8Chunks["Description"] != ("iTXt", utf8Params.Prompt) ||
            utf8Chunks["Comment"].Type != "iTXt")
            throw new Exception("Non-ASCII prompt should use iTXt chunks");
        using (var commentDoc = JsonDocument.Parse(utf8Chunks["Comment"].Value))
        {
            var r = commentDoc.RootElement;
            if (r.GetProperty("prompt").GetString() != utf8Params.Prompt || r.GetProperty("model").GetString() != "別モデル" ||
                r.GetProperty("unet_name").GetString() != "custom.safetensors" || r.GetProperty("preset").GetString() != "比較" ||
                r.GetProperty("sampler").GetString() != "euler" || r.GetProperty("scheduler").GetString() != "sgm_uniform" ||
                r.GetProperty("steps").GetInt32() != 23 || r.GetProperty("scale").GetDouble() != 5.5 ||
                r.GetProperty("shift").GetDouble() != 2.75 || r.GetProperty("seed").GetInt64() != 10)
                throw new Exception("UTF-8 Comment JSON round-trip mismatch");
        }

        // Prompt extraction checks (Anima Studio PNG, UTF-8 iTXt, NovelAI V4 char_captions, Description-only, missing)
        var (foundAscii, extractedAscii, asciiHasChars) = await PngMetadata.ReadPromptFromFileAsync(savedWithMeta);
        if (!foundAscii || asciiHasChars || extractedAscii != asciiParams.Prompt)
            throw new Exception($"ReadPromptFromFileAsync ASCII mismatch: {foundAscii} / {asciiHasChars} / {extractedAscii}");

        var savedUtf8Meta = Path.Combine(root, "with-utf8-meta.png");
        await File.WriteAllBytesAsync(savedUtf8Meta, PngMetadata.Embed(bytes, utf8Params, null));
        var (foundUtf8, extractedUtf8, utf8HasChars) = await PngMetadata.ReadPromptFromFileAsync(savedUtf8Meta);
        if (!foundUtf8 || utf8HasChars || extractedUtf8 != utf8Params.Prompt)
            throw new Exception($"ReadPromptFromFileAsync UTF-8 mismatch: {foundUtf8} / {utf8HasChars} / {extractedUtf8}");

        static byte[] BuildCustomTextPng(byte[] basePng, params (string Key, string Value)[] entries)
        {
            static uint Crc32(ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> chunkData)
            {
                uint crc = 0xFFFFFFFFu;
                foreach (byte b in chunkType.ToArray().Concat(chunkData.ToArray()))
                {
                    crc ^= b;
                    for (int k = 0; k < 8; k++)
                        crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
                }
                return ~crc;
            }
            const int ihdrEnd = 8 + 4 + 4 + 13 + 4;
            using var ms = new MemoryStream();
            ms.Write(basePng, 0, ihdrEnd);
            Span<byte> lenBuf = stackalloc byte[4];
            Span<byte> crcBuf = stackalloc byte[4];
            foreach (var (key, value) in entries)
            {
                var data = System.Text.Encoding.UTF8.GetBytes(key + "\0" + value);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
                ms.Write(lenBuf);
                ms.Write("tEXt"u8);
                ms.Write(data);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crcBuf, Crc32("tEXt"u8, data));
                ms.Write(crcBuf);
            }
            ms.Write(basePng, ihdrEnd, basePng.Length - ihdrEnd);
            return ms.ToArray();
        }

        // NovelAI V4.5 style: base_caption + non-empty char_captions (empty entries skipped)
        var naiV4Png = BuildCustomTextPng(bytes,
            ("Description", "base desc"),
            ("Comment", """{"prompt":"base prompt","v4_prompt":{"caption":{"base_caption":"{super quality}+, base","char_captions":[{"char_caption":"char_tag,\nindoor scene"},{"char_caption":"  "}]}}}"""));
        if (!PngMetadata.TryExtractPrompt(naiV4Png, out var v4Prompt, out var v4HasChars) ||
            !v4HasChars || v4Prompt != "{super quality}+, base\nchar_tag,\nindoor scene")
            throw new Exception($"NovelAI V4 prompt extraction mismatch: {v4HasChars} / '{v4Prompt}'");

        // Description-only fallback + non-JSON Comment fallback
        var descOnlyPng = BuildCustomTextPng(bytes, ("Description", "only description"), ("Comment", "not-json"));
        if (!PngMetadata.TryExtractPrompt(descOnlyPng, out var descPrompt, out var descHasChars) ||
            descHasChars || descPrompt != "only description")
            throw new Exception($"Description fallback mismatch: {descHasChars} / '{descPrompt}'");

        // No metadata returns false
        if (PngMetadata.TryExtractPrompt(bytes, out _, out _))
            throw new Exception("Plain PNG should report no prompt metadata");

        // Wrong extension rejected
        try { await PngMetadata.ReadPromptFromFileAsync(wrongExtension); throw new Exception("ReadPromptFromFileAsync accepted .jpg"); }
        catch (ArgumentException) { }

        string liveDir = store.SessionDirectory;
        store.Dispose();
        if (Directory.Exists(liveDir)) throw new Exception("Disposed session directory still exists");
    }

    // Persistent BridgeWorker checks (same process reuse, apply update, errors, cancel false/true)
    await using (var worker = new BridgeWorker(run, "fixture.py", loadedTarget))
    {
        string? wCall1 = null, wCall2 = null, wCall3 = null, wCallLookup = null;
        var wBytes1 = await worker.GenerateAsync(Guid.NewGuid(), p with { Seed = 46, KeepWarmSeconds = 73 }, id => wCall1 = id);
        if (wCall1 != "fc-worker0001" || !wBytes1.SequenceEqual(bytes)) throw new Exception("Worker call 1");
        var wBytes2 = await worker.GenerateAsync(Guid.NewGuid(), applied, id => wCall2 = id);
        if (wCall2 != "fc-worker0002" || !wBytes2.SequenceEqual(bytes)) throw new Exception("Worker call 2 (reuse + apply)");

        try { await worker.GenerateAsync(Guid.NewGuid(), p with { Seed = 44 }, id => wCallLookup = id); throw new Exception("Expected worker lookup error"); }
        catch (BridgeFailure e) when (e.Code == "lookup:AppNotFound") { }
        if (wCallLookup is not null) throw new Exception("Worker lookup error emitted call ID");

        try { await worker.GenerateAsync(Guid.NewGuid(), p with { Seed = 42 }); throw new Exception("Expected worker execute error"); }
        catch (BridgeFailure e) when (e.Code == "execute:node7.OutOfMemoryError") { }

        using (var c1 = new CancellationTokenSource())
        {
            try
            {
                await worker.GenerateAsync(Guid.NewGuid(), p with { Seed = 45 }, _ => c1.Cancel(), "A10",
                    () => false, c1.Token).WaitAsync(TimeSpan.FromSeconds(10));
                throw new Exception("Expected worker cancel (keep container)");
            }
            catch (BridgeFailure e) when (e.Code == "cancel:Terminated") { }
        }

        using (var c2 = new CancellationTokenSource())
        {
            try
            {
                await worker.GenerateAsync(Guid.NewGuid(), p with { Seed = 47 }, _ => c2.Cancel(), "L40S",
                    () => true, c2.Token).WaitAsync(TimeSpan.FromSeconds(10));
                throw new Exception("Expected worker cancel (terminate container)");
            }
            catch (BridgeFailure e) when (e.Code == "cancel:Terminated") { }
        }

        var wBytesAfter = await worker.GenerateAsync(Guid.NewGuid(), p with { Seed = 11 }, id => wCall3 = id);
        if (wCall3 != "fc-worker0006" || !wBytesAfter.SequenceEqual(bytes))
            throw new Exception($"Worker failed to reuse after errors/cancels: {wCall3}");
    }

    // Verify graceful close-style cancel waits for cancel:Terminated before DisposeAsync tears down the worker
    await using (var closeWorker = new BridgeWorker(run, "fixture.py", loadedTarget))
    {
        using var closeCts = new CancellationTokenSource();
        var closeTask = closeWorker.GenerateAsync(Guid.NewGuid(), p with { Seed = 45 }, _ => closeCts.Cancel(), "A10",
            () => false, closeCts.Token);
        try
        {
            await closeTask.WaitAsync(TimeSpan.FromSeconds(10));
            throw new Exception("Expected graceful close cancellation");
        }
        catch (BridgeFailure e) when (e.Code == "cancel:Terminated") { }
        await closeWorker.DisposeAsync();
    }

    var log = File.ReadAllText(run.LogPath);
    if (log.Contains("synthetic") || log.Contains("exclude-test") ||
        log.Contains("test_char") || log.Contains("Test Char") ||
        !log.Contains("execute:node7.OutOfMemoryError") || !log.Contains("fc-fixture0123") ||
        !log.Contains("fc-worker0001") || !log.Contains("fc-worker0006"))
        throw new Exception("Diagnostics");
    foreach (string line in File.ReadLines(run.LogPath)) using (JsonDocument.Parse(line)) { }
    Console.WriteLine("Client checks passed");
}
finally { Directory.Delete(root, true); }
