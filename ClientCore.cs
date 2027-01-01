using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

record Gpu(string Id, string Label)
{
    // Modal の GPU 単体の秒単価を時間換算した目安。デプロイ先の既定値は推測しない。
    public static readonly Gpu[] Options = [
        new("Default", "Default (deployment)"),
        new("L4", "L4 · 24 GB · ~$0.74/h"),
        new("A10", "A10 · 24 GB · ~$0.99/h"),
        new("L40S", "L40S · 48 GB · ~$1.99/h"),
        new("A100-40GB", "A100-40GB · 40 GB · ~$2.19/h"),
        new("A100-80GB", "A100-80GB · 80 GB · ~$2.69/h"),
        new("H100", "H100 · 80 GB · ~$4.29/h")
    ];
    public static readonly string[] Labels = Options.Select(g => g.Label).ToArray();
}

static class Samplers
{
    public const string Default = "euler_ancestral";
    // 固定版 ComfyUI の標準サンプラーから、GUI とサーバーで許可する候補を揃える。
    public static readonly string[] Names = [Default, "euler", "dpmpp_2m", "er_sde"];
    public const string DefaultScheduler = "simple";
    public static readonly string[] Schedulers = [DefaultScheduler, "sgm_uniform", "karras", "exponential", "normal", "beta", "ddim_uniform"];
}

record GenerationPreset(string Name, string Sampler, int Steps, [property: JsonRequired] double Cfg,
    string Scheduler = Samplers.DefaultScheduler, double Shift = 3);

record ModelConfig(JsonElement[] Models);
record ModelEntry(string Name, string UnetName, JsonElement[] Presets);

record ModelDefinition(string Name, string UnetName, GenerationPreset[] Presets)
{
    public const string DefaultName = "Anima Aesthetic 1.1";
    public const string DefaultFile = "anima-aesthetic-v1.1.safetensors";
    public const string DefaultPreset = "generation.json";

    public static ModelDefinition Default(Parameters p) => new(DefaultName, DefaultFile,
        [new(DefaultPreset, p.Sampler, p.Steps, p.Cfg)]);

    public static bool ValidFile(string? name) => name is not null &&
        name.Length > ".safetensors".Length && name.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) &&
        !name.Any(char.IsControl) && name.IndexOfAny(['/', '\\', ':']) < 0;
}

record SamplingDraft(string Steps, string Cfg, int SamplerIndex, int SchedulerIndex = 0, string Shift = "3",
    string Model = ModelDefinition.DefaultName, string UnetName = ModelDefinition.DefaultFile,
    string Preset = ModelDefinition.DefaultPreset)
{
    public static SamplingDraft FromPreset(ModelDefinition model, int index)
    {
        var p = model.Presets[index];
        return new(p.Steps.ToString(CultureInfo.InvariantCulture), p.Cfg.ToString(CultureInfo.InvariantCulture),
            Array.IndexOf(Samplers.Names, p.Sampler), Array.IndexOf(Samplers.Schedulers, p.Scheduler),
            p.Shift.ToString(CultureInfo.InvariantCulture), model.Name, model.UnetName, p.Name);
    }
}

record CharacterPreset(string Name = "", string Tag = "");

record CharacterConfig(CharacterPreset?[]? Characters = null);

static class CharacterPresets
{
    public const string NoneLabel = "(None)";
    public const string DefaultWeightInput = "1";
    public const decimal MaxWeight = 10m;

    public static string[] BuildLabels(IReadOnlyList<CharacterPreset> characters) =>
        [NoneLabel, .. characters.Select(c => c.Name)];

    public static bool TryParseWeight(string? text, out decimal weight, out string error)
    {
        weight = 1m;
        var trimmed = text?.Trim() ?? "";
        if (!decimal.TryParse(trimmed,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out decimal parsed) ||
            parsed <= 0m || parsed > MaxWeight)
        {
            error = "Character weight must be a number greater than 0 and at most 10.";
            return false;
        }
        weight = parsed;
        error = "";
        return true;
    }

    public static string FormatWeight(decimal weight) =>
        weight.ToString("0.############################", CultureInfo.InvariantCulture);

    public static string ComposePrompt(string prompt, CharacterPreset? character, decimal weight = 1m)
    {
        if (character is null)
            return prompt;
        if (string.IsNullOrWhiteSpace(character.Tag))
            throw new ArgumentException("Character tag is required.", nameof(character));
        if (weight <= 0m || weight > MaxWeight)
            throw new ArgumentOutOfRangeException(nameof(weight));
        string prefix = weight == 1m
            ? character.Tag
            : $"({character.Tag}:{FormatWeight(weight)})";
        return $"{prefix}, {prompt.TrimStart()}";
    }
}

record Parameters(string Prompt = "", string Negative = "", int Width = 1024,
    int Height = 1024, long Seed = -1, int Steps = 30, double Cfg = 4, string Sampler = Samplers.Default,
    int KeepWarmSeconds = 15, string UnetName = ModelDefinition.DefaultFile,
    string Scheduler = Samplers.DefaultScheduler, double Shift = 3)
{
    [JsonIgnore] public string Model { get; init; } = ModelDefinition.DefaultName;
    [JsonIgnore] public string Preset { get; init; } = ModelDefinition.DefaultPreset;

    public Parameters Resolve()
    {
        static bool Size(int n) => n is >= 64 and <= 2048 && n % 8 == 0;
        if (KeepWarmSeconds is < 2 or > 3600 || string.IsNullOrWhiteSpace(Prompt) || Negative is null ||
            !Size(Width) || !Size(Height) || Seed < -1 || Steps is < 1 or > 100 ||
            !double.IsFinite(Cfg) || Cfg is < 0 or > 100)
            throw new ArgumentException();
        if (!Samplers.Names.Contains(Sampler))
            throw new ArgumentException("Unsupported sampler.", nameof(Sampler));
        if (!ModelDefinition.ValidFile(UnetName) || !Samplers.Schedulers.Contains(Scheduler) ||
            Shift is not (> 0 and <= 100))
            throw new ArgumentException("Invalid model, scheduler or shift.");
        return Seed == -1 ? this with { Seed = Random.Shared.NextInt64() } : this;
    }

    public static bool TryParseDraft(string? prompt, string? negative, string? widthText, string? heightText,
        string? seedText, SamplingDraft sampling, int keepWarmSeconds,
        out Parameters result, out string error,
        CharacterPreset? character = null, string? characterWeightText = CharacterPresets.DefaultWeightInput)
    {
        result = default!;
        if (sampling.SamplerIndex < 0 || sampling.SamplerIndex >= Samplers.Names.Length)
        {
            error = "Select a supported sampler.";
            return false;
        }
        if (sampling.SchedulerIndex < 0 || sampling.SchedulerIndex >= Samplers.Schedulers.Length)
        {
            error = "Select a supported scheduler.";
            return false;
        }
        if (!double.TryParse(sampling.Shift, NumberStyles.Float, CultureInfo.InvariantCulture, out double shift) ||
            shift is not (> 0 and <= 100))
        {
            error = "Shift must be a number greater than 0 and at most 100.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(prompt))
        {
            error = "Prompt is required.";
            return false;
        }
        decimal characterWeight = 1m;
        if (character is not null &&
            !CharacterPresets.TryParseWeight(characterWeightText, out characterWeight, out error))
        {
            return false;
        }
        static bool Size(int n) => n is >= 64 and <= 2048 && n % 8 == 0;
        if (!int.TryParse(widthText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(heightText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) ||
            !Size(w) || !Size(h))
        {
            error = "Width and Height must be multiples of 8 from 64 to 2048.";
            return false;
        }
        if (!int.TryParse(sampling.Steps, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) ||
            s is < 1 or > 100)
        {
            error = "Steps must be an integer from 1 to 100.";
            return false;
        }
        if (!double.TryParse(sampling.Cfg, NumberStyles.Float, CultureInfo.InvariantCulture, out double c) ||
            !double.IsFinite(c) || c is < 0 or > 100)
        {
            error = "CFG must be a number from 0 to 100.";
            return false;
        }
        if (!long.TryParse(seedText?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long seed) ||
            seed < -1)
        {
            error = "Seed must be -1 or a non-negative integer.";
            return false;
        }
        if (keepWarmSeconds is < 2 or > 3600)
        {
            error = "Keep warm must be an integer from 2 to 3600 seconds.";
            return false;
        }
        string effectivePrompt = character is null
            ? prompt
            : CharacterPresets.ComposePrompt(prompt, character, characterWeight);
        var candidate = new Parameters(effectivePrompt, negative ?? "", w, h, seed, s, c,
            Samplers.Names[sampling.SamplerIndex], keepWarmSeconds, sampling.UnetName,
            Samplers.Schedulers[sampling.SchedulerIndex], shift) { Model = sampling.Model, Preset = sampling.Preset };
        try { _ = candidate.Resolve(); }
        catch (ArgumentException)
        {
            error = "Invalid generation parameters.";
            return false;
        }
        result = candidate;
        error = "";
        return true;
    }
}

record Entry(DateTimeOffset Time, Guid Id, string Stage, long Ms, string Result);

record ModalSettings(string? ModalApp = null, string? ModalEnvironment = null, string? ModalWorkspace = null,
    bool NotifyOnCompletion = true, bool IncludePreview = true);

static class GenerationFeedback
{
    public static int Remaining(int seconds, TimeSpan elapsed) => Math.Max(0, seconds - (int)elapsed.TotalSeconds);
    public static bool ShouldNotify(bool enabled, bool foreground, bool cancelled) =>
        enabled && !foreground && !cancelled;
}

static class GenerationTimer
{
    public const string DefaultInput = "5";
    public const int MinSeconds = 10;
    public const int MaxSeconds = 120 * 60;

    public static bool TryParseLimit(string? text, out int totalSeconds, out string error)
    {
        totalSeconds = 0;
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "Time limit is required (minutes 1–120 or MM:SS).";
            return false;
        }
        if (trimmed.Contains(':'))
        {
            var parts = trimmed.Split(':');
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int mins) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int secs) ||
                parts[1].Length != 2 || secs is < 0 or >= 60 || mins < 0 || mins > 120)
            {
                error = "Time limit MM:SS must be between 00:10 and 120:00.";
                return false;
            }
            int total = mins * 60 + secs;
            if (total is < MinSeconds or > MaxSeconds)
            {
                error = "Time limit MM:SS must be between 00:10 and 120:00.";
                return false;
            }
            totalSeconds = total;
            error = "";
            return true;
        }
        if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) ||
            minutes is < 1 or > 120)
        {
            error = "Time limit must be integer minutes 1–120 or MM:SS (00:10–120:00).";
            return false;
        }
        totalSeconds = minutes * 60;
        error = "";
        return true;
    }

    public static string FormatRemaining(int seconds)
    {
        int clamped = Math.Max(0, seconds);
        return $"{clamped / 60:D2}:{clamped % 60:D2}";
    }

    // PUR-001: カウントダウン途中かつ停止確定前のみリセットを許可し、満了後の停止取消しを防ぐ。
    public static bool CanReset(bool running, bool stopAfterCurrent, bool isExpired) =>
        running && !stopAfterCurrent && !isExpired;
}

sealed class CountdownClock
{
    readonly Func<TimeSpan> elapsedSource;
    readonly Stopwatch? stopwatch;
    TimeSpan origin;

    public CountdownClock(Func<TimeSpan>? elapsedSource = null)
    {
        if (elapsedSource is null)
        {
            stopwatch = Stopwatch.StartNew();
            this.elapsedSource = () => stopwatch.Elapsed;
        }
        else
        {
            this.elapsedSource = elapsedSource;
        }
    }

    public int LimitSeconds { get; private set; }

    public void StartOrReset(int limitSeconds)
    {
        if (limitSeconds is < GenerationTimer.MinSeconds or > GenerationTimer.MaxSeconds)
            throw new ArgumentOutOfRangeException(nameof(limitSeconds));
        LimitSeconds = limitSeconds;
        origin = elapsedSource();
    }

    public int RemainingSeconds => GenerationFeedback.Remaining(LimitSeconds, elapsedSource() - origin);
    public bool IsExpired => LimitSeconds > 0 && RemainingSeconds <= 0;
}

static class PngMetadata
{
    const int IhdrEndOffset = 8 + 4 + 4 + 13 + 4; // signature(8) + len(4) + "IHDR"(4) + data(13) + crc(4)
    static readonly uint[] CrcTable = BuildCrcTable();

    static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in type)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (byte b in data)
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBytes, (uint)data.Length);
        output.Write(lenBytes);
        output.Write(type);
        output.Write(data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ComputeCrc32(type, data));
        output.Write(crcBytes);
    }

    static void WriteTextEntry(Stream output, string keyword, string value)
    {
        if (keyword.Length is 0 or > 79 || keyword.Any(c => c is < ' ' or > '~'))
            throw new ArgumentException("Invalid PNG text keyword.", nameof(keyword));
        if (value.Contains('\0'))
            throw new ArgumentException("PNG text metadata cannot contain NUL characters.", nameof(value));

        byte[] keyBytes = Encoding.ASCII.GetBytes(keyword);
        bool isAscii = value.All(c => c <= 0x7F);
        if (isAscii)
        {
            byte[] valBytes = Encoding.ASCII.GetBytes(value);
            byte[] data = new byte[keyBytes.Length + 1 + valBytes.Length];
            keyBytes.CopyTo(data, 0);
            valBytes.CopyTo(data, keyBytes.Length + 1);
            WriteChunk(output, "tEXt"u8, data);
        }
        else
        {
            // 非 ASCII 文字（日本語など）は文字化けを避けるため、PNG 標準の UTF-8 iTXt（非圧縮）で書き出す。
            byte[] valBytes = Encoding.UTF8.GetBytes(value);
            byte[] data = new byte[keyBytes.Length + 5 + valBytes.Length];
            keyBytes.CopyTo(data, 0);
            // keyword + \0 + compFlag(0) + compMethod(0) + lang("") + \0 + translatedKeyword("") + \0 + text
            valBytes.CopyTo(data, keyBytes.Length + 5);
            WriteChunk(output, "iTXt"u8, data);
        }
    }

    public static string BuildCommentJson(Parameters parameters)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteString("prompt", parameters.Prompt);
            writer.WriteString("uc", parameters.Negative ?? "");
            writer.WriteNumber("steps", parameters.Steps);
            writer.WriteNumber("width", parameters.Width);
            writer.WriteNumber("height", parameters.Height);
            writer.WriteNumber("scale", parameters.Cfg);
            writer.WriteNumber("seed", parameters.Seed);
            writer.WriteString("sampler", parameters.Sampler);
            writer.WriteString("scheduler", parameters.Scheduler);
            writer.WriteNumber("shift", parameters.Shift);
            writer.WriteString("model", parameters.Model);
            writer.WriteString("unet_name", parameters.UnetName);
            writer.WriteString("preset", parameters.Preset);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static byte[] Embed(byte[] png, Parameters parameters, double? generationSeconds = null)
    {
        _ = SessionImageStore.ReadPngDimensions(png);
        int ihdrLen = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(8, 4));
        if (ihdrLen != 13 || png.Length < IhdrEndOffset)
            throw new InvalidDataException("Invalid PNG IHDR chunk.");

        using var output = new MemoryStream(png.Length + 1024);
        output.Write(png, 0, IhdrEndOffset);
        WriteTextEntry(output, "Title", "Anima Studio generated image");
        WriteTextEntry(output, "Description", parameters.Prompt);
        WriteTextEntry(output, "Software", "Anima Studio");
        WriteTextEntry(output, "Source", parameters.Model);
        if (generationSeconds is double seconds && double.IsFinite(seconds) && seconds >= 0)
            WriteTextEntry(output, "Generation time", seconds.ToString("0.###", CultureInfo.InvariantCulture));
        WriteTextEntry(output, "Comment", BuildCommentJson(parameters));
        output.Write(png, IhdrEndOffset, png.Length - IhdrEndOffset);
        return output.ToArray();
    }

    static string DecodeTextBytes(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return utf8Strict.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    static Dictionary<string, string> ReadTextChunks(byte[] png)
    {
        _ = SessionImageStore.ReadPngDimensions(png);
        var chunks = new Dictionary<string, string>(StringComparer.Ordinal);
        int offset = 8;
        while (offset + 12 <= png.Length)
        {
            uint rawLen = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            if (rawLen > int.MaxValue || offset + 12L + rawLen > png.Length)
                throw new InvalidDataException("Truncated or invalid PNG chunk.");
            int len = (int)rawLen;
            var typeSpan = png.AsSpan(offset + 4, 4);
            var dataSpan = png.AsSpan(offset + 8, len);

            if (typeSpan.SequenceEqual("tEXt"u8))
            {
                int nul = dataSpan.IndexOf((byte)0);
                if (nul > 0)
                {
                    string key = Encoding.Latin1.GetString(dataSpan[..nul]);
                    chunks.TryAdd(key, DecodeTextBytes(dataSpan[(nul + 1)..]));
                }
            }
            else if (typeSpan.SequenceEqual("iTXt"u8))
            {
                int nul1 = dataSpan.IndexOf((byte)0);
                if (nul1 > 0 && nul1 + 3 <= dataSpan.Length && dataSpan[nul1 + 1] == 0)
                {
                    string key = Encoding.Latin1.GetString(dataSpan[..nul1]);
                    int restStart = nul1 + 3;
                    int relNul2 = dataSpan[restStart..].IndexOf((byte)0);
                    if (relNul2 >= 0)
                    {
                        int afterLang = restStart + relNul2 + 1;
                        int relNul3 = dataSpan[afterLang..].IndexOf((byte)0);
                        if (relNul3 >= 0)
                        {
                            string value = Encoding.UTF8.GetString(dataSpan[(afterLang + relNul3 + 1)..]);
                            chunks.TryAdd(key, value);
                        }
                    }
                }
            }
            else if (typeSpan.SequenceEqual("IEND"u8))
            {
                break;
            }

            offset += 12 + len;
        }
        return chunks;
    }

    public static bool TryExtractPrompt(byte[] png, out string prompt, out bool includedCharCaptions)
    {
        prompt = "";
        includedCharCaptions = false;
        var chunks = ReadTextChunks(png);
        string? description = chunks.TryGetValue("Description", out var desc) && !string.IsNullOrWhiteSpace(desc)
            ? desc
            : null;

        if (chunks.TryGetValue("Comment", out var comment) && !string.IsNullOrWhiteSpace(comment))
        {
            try
            {
                using var doc = JsonDocument.Parse(comment);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string? basePrompt = null;
                    var charParts = new List<string>();
                    if (doc.RootElement.TryGetProperty("v4_prompt", out var v4) &&
                        v4.ValueKind == JsonValueKind.Object &&
                        v4.TryGetProperty("caption", out var caption) &&
                        caption.ValueKind == JsonValueKind.Object)
                    {
                        if (caption.TryGetProperty("base_caption", out var baseCap) &&
                            baseCap.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(baseCap.GetString()))
                        {
                            basePrompt = baseCap.GetString();
                        }
                        if (caption.TryGetProperty("char_captions", out var charCaps) &&
                            charCaps.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var entry in charCaps.EnumerateArray())
                            {
                                if (entry.ValueKind == JsonValueKind.Object &&
                                    entry.TryGetProperty("char_caption", out var charCap) &&
                                    charCap.ValueKind == JsonValueKind.String &&
                                    charCap.GetString() is { } text &&
                                    !string.IsNullOrWhiteSpace(text))
                                {
                                    charParts.Add(text.Trim());
                                }
                            }
                        }
                    }
                    if (basePrompt is null &&
                        doc.RootElement.TryGetProperty("prompt", out var promptProp) &&
                        promptProp.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(promptProp.GetString()))
                    {
                        basePrompt = promptProp.GetString();
                    }
                    basePrompt ??= description;

                    if (charParts.Count > 0)
                    {
                        includedCharCaptions = true;
                        var sections = new List<string>(1 + charParts.Count);
                        if (!string.IsNullOrWhiteSpace(basePrompt))
                            sections.Add(basePrompt.Trim());
                        sections.AddRange(charParts);
                        prompt = string.Join("\n", sections);
                        return true;
                    }
                    if (!string.IsNullOrWhiteSpace(basePrompt))
                    {
                        prompt = basePrompt;
                        return true;
                    }
                }
            }
            catch (JsonException) { }
        }

        if (description is not null)
        {
            prompt = description;
            return true;
        }
        return false;
    }

    public static async Task<(bool Found, string Prompt, bool IncludedCharCaptions)> ReadPromptFromFileAsync(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute .png path.", nameof(path));
        byte[] bytes = await File.ReadAllBytesAsync(path);
        bool found = TryExtractPrompt(bytes, out string prompt, out bool includedCharCaptions);
        return (found, prompt, includedCharCaptions);
    }
}

sealed class SessionImageStore : IDisposable
{
    static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    readonly FileStream lockStream;
    bool disposed;

    public string SessionId { get; }
    public string SessionDirectory { get; }

    public SessionImageStore(string root, string? sessionId = null)
    {
        SessionId = sessionId ?? Guid.NewGuid().ToString("N");
        SessionDirectory = Path.Combine(root, "sessions", SessionId);
        Directory.CreateDirectory(SessionDirectory);
        var lockPath = Path.Combine(SessionDirectory, ".lock");
        lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public static void CleanupStaleSessions(string root, string? activeSessionId = null)
    {
        var sessionsRoot = Path.Combine(root, "sessions");
        if (!Directory.Exists(sessionsRoot)) return;
        foreach (var dir in Directory.GetDirectories(sessionsRoot))
        {
            var name = Path.GetFileName(dir);
            if (activeSessionId is not null && string.Equals(name, activeSessionId, StringComparison.OrdinalIgnoreCase))
                continue;
            var lockPath = Path.Combine(dir, ".lock");
            try
            {
                using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                Directory.Delete(dir, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static (int Width, int Height) ReadPngDimensions(ReadOnlySpan<byte> png)
    {
        if (png.Length < 24 || !png.StartsWith(PngSignature) ||
            png[12] != (byte)'I' || png[13] != (byte)'H' || png[14] != (byte)'D' || png[15] != (byte)'R')
            throw new InvalidDataException("Invalid PNG header.");
        int width = BinaryPrimitives.ReadInt32BigEndian(png.Slice(16, 4));
        int height = BinaryPrimitives.ReadInt32BigEndian(png.Slice(20, 4));
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("Invalid PNG dimensions.");
        return (width, height);
    }

    public async Task<string> WriteTempPngAsync(int number, Guid requestId, byte[] png)
    {
        _ = ReadPngDimensions(png);
        Directory.CreateDirectory(SessionDirectory);
        var path = Path.Combine(SessionDirectory, $"{number:D4}-{requestId:N}.png");
        await File.WriteAllBytesAsync(path, png);
        return path;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { lockStream.Dispose(); }
        catch (IOException) { }
        try
        {
            if (Directory.Exists(SessionDirectory))
                Directory.Delete(SessionDirectory, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

record ModalTarget(string App = "anima-studio", string Environment = "main", string? Workspace = null)
{
    public static ModalTarget Resolve(ModalSettings? settings,
        string? envApp, string? envEnvironment, string? envWorkspace)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        return new(
            Clean(envApp) ?? Clean(settings?.ModalApp) ?? "anima-studio",
            Clean(envEnvironment) ?? Clean(settings?.ModalEnvironment) ?? "main",
            Clean(envWorkspace) ?? Clean(settings?.ModalWorkspace));
    }

    public static ModalTarget FromEnvironment(ModalSettings? settings = null) =>
        Resolve(settings,
            System.Environment.GetEnvironmentVariable("ANIMA_MODAL_APP"),
            System.Environment.GetEnvironmentVariable("ANIMA_MODAL_ENVIRONMENT"),
            System.Environment.GetEnvironmentVariable("ANIMA_MODAL_WORKSPACE"));

    public Uri Dashboard => ModalDashboard.Address(Workspace, Environment, App);
}

static class ModalDashboard
{
    public static Uri Address(string? workspace, string? environment, string? app)
    {
        const string home = "https://modal.com/apps";
        static bool IsSlug(string? value) =>
            value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z");
        return IsSlug(workspace) && IsSlug(environment) && IsSlug(app)
            ? new Uri($"{home}/{workspace}/{environment}/deployed/{app}")
            : new Uri(home);
    }
}

static class GenerationDiagnostics
{
    public static string Guidance(string code) => code switch
    {
        "cancel:Terminated" => "Modal reported the call terminated. You can change GPU and retry.",
        "cancel:Unconfirmed" => "Cancellation requested, not confirmed. Check Modal before retrying.",
        _ when code.StartsWith("cancel:", StringComparison.Ordinal) =>
            "Cancellation failed. Check Modal before retrying.",
        "lookup:EnvironmentNotFound" => "Modal environment not found for the active credentials. Check the environment and signed-in workspace. No generation was submitted.",
        "lookup:AppNotFound" => "Modal app not found in the target environment for the active credentials. Check the deployed app name and signed-in workspace. No generation was submitted.",
        "lookup:StudioLookupNotFound.AppExists" => "The Modal app exists, but the Studio class or its backing function could not be found. Check the deployment. No generation was submitted.",
        _ when code.StartsWith("lookup:", StringComparison.Ordinal) =>
            "Modal could not resolve the deployment. Check the diagnostic code and target. No generation was submitted.",
        _ when code.StartsWith("method:", StringComparison.Ordinal) =>
            "Modal could not resolve Studio.generate. Check the deployment. No generation was submitted.",
        _ => "Generation failed. Check diagnostics and use the Call ID, if available, to verify the remote state."
    };

    public static string Format(string summary, string code, Guid requestId, DateTimeOffset time,
        string app, string environment, string? dashboardWorkspace, string? callId, string gpu) =>
        string.Join(Environment.NewLine,
            summary,
            $"Error: {code}",
            $"Time (UTC): {time.UtcDateTime:O}",
            $"Request ID: {requestId:N}",
            $"Modal app: {app}",
            $"Requested GPU: {gpu}",
            $"Modal environment: {environment}",
            $"Dashboard workspace: {dashboardWorkspace ?? "(not configured)"}",
            "Modal target: Studio.generate",
            $"Modal Call ID: {callId ?? "(not recorded)"}");
}

sealed class BridgeFailure(string code) : IOException(code)
{
    public string Code { get; } = code;
}

record WorkerGenerateCommand(string Cmd, string RequestId, string Gpu, Parameters Params);
record WorkerCancelCommand(string Cmd, string RequestId, bool TerminateContainers);
record WorkerEvent(string Event, string RequestId, string? CallId = null, int Size = 0, string? Code = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Parameters))]
[JsonSerializable(typeof(ModelConfig))]
[JsonSerializable(typeof(ModelEntry))]
[JsonSerializable(typeof(GenerationPreset))]
[JsonSerializable(typeof(ModalSettings))]
[JsonSerializable(typeof(CharacterPreset))]
[JsonSerializable(typeof(CharacterConfig))]
[JsonSerializable(typeof(Entry))]
[JsonSerializable(typeof(WorkerGenerateCommand))]
[JsonSerializable(typeof(WorkerCancelCommand))]
[JsonSerializable(typeof(WorkerEvent))]
partial class Wire : JsonSerializerContext;

class Session(string root)
{
    public string LogPath => Path.Combine(root, "events.jsonl");
    public Guid Id { get; } = Guid.NewGuid();
    readonly Stopwatch elapsed = Stopwatch.StartNew();

    public void Log(string stage, string result, Guid? requestId = null)
    {
        Directory.CreateDirectory(root);
        var entry = new Entry(DateTimeOffset.UtcNow, requestId ?? Id, stage, elapsed.ElapsedMilliseconds, result);
        File.AppendAllText(LogPath, JsonSerializer.Serialize(entry, Wire.Default.Entry) + Environment.NewLine);
    }

    public ModalSettings? LoadSettings()
    {
        string path = Path.Combine(root, "settings.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), Wire.Default.ModalSettings) ?? throw new JsonException()
            : null;
    }

    public Parameters Load()
    {
        string path = Path.Combine(root, "generation.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), Wire.Default.Parameters) ?? throw new JsonException()
            : new();
    }

    public ModelDefinition[] LoadModels(Parameters defaults, Action<string> report)
    {
        string path = Path.Combine(root, "models.json");
        string json = File.Exists(path) ? File.ReadAllText(path) : "";
        if (string.IsNullOrWhiteSpace(json)) return [ModelDefinition.Default(defaults)];
        var entries = JsonSerializer.Deserialize(json, Wire.Default.ModelConfig)?.Models
            ?? throw new JsonException("Expected a models array.");
        var models = new List<ModelDefinition>();
        for (int i = 0; i < entries.Length; i++)
        {
            ModelEntry? model;
            try { model = entries[i].Deserialize(Wire.Default.ModelEntry); }
            catch (JsonException) { model = null; }
            if (model?.Presets is not { Length: > 0 } || string.IsNullOrWhiteSpace(model.Name) ||
                model.Name.Contains('\0') || !ModelDefinition.ValidFile(model.UnetName) ||
                models.Any(m => m.Name == model.Name.Trim()))
            {
                report($"models[{i}]");
                continue;
            }
            var presets = new List<GenerationPreset>();
            for (int j = 0; j < model.Presets.Length; j++)
            {
                GenerationPreset? preset;
                try { preset = model.Presets[j].Deserialize(Wire.Default.GenerationPreset); }
                catch (JsonException) { preset = null; }
                if (preset is null || string.IsNullOrWhiteSpace(preset.Name) || presets.Any(p => p.Name == preset.Name.Trim()) ||
                    !Samplers.Names.Contains(preset.Sampler) || !Samplers.Schedulers.Contains(preset.Scheduler) ||
                    preset.Steps is < 1 or > 100 || preset.Cfg is not (>= 0 and <= 100) || preset.Shift is not (> 0 and <= 100))
                {
                    report($"models[{i}].presets[{j}]");
                    continue;
                }
                presets.Add(preset with { Name = preset.Name.Trim() });
            }
            if (presets.Count > 0) models.Add(new(model.Name.Trim(), model.UnetName, [.. presets]));
        }
        return models.Count > 0 ? [.. models] : [ModelDefinition.Default(defaults)];
    }

    public CharacterPreset[] LoadCharacters()
    {
        string path = Path.Combine(root, "characters.json");
        if (!File.Exists(path))
            return [];
        var config = JsonSerializer.Deserialize(File.ReadAllBytes(path), Wire.Default.CharacterConfig)
            ?? throw new JsonException("Invalid characters.json.");
        if (config.Characters is null or { Length: 0 })
            return [];
        var list = new CharacterPreset[config.Characters.Length];
        for (int i = 0; i < config.Characters.Length; i++)
        {
            var item = config.Characters[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Tag))
                throw new JsonException("Each character entry requires non-empty name and tag.");
            list[i] = new CharacterPreset(item.Name.Trim(), item.Tag.Trim());
        }
        return list;
    }

    string GpuPath => Path.Combine(root, "gpu.txt");
    public int LoadGpu()
    {
        if (!File.Exists(GpuPath)) return 0;
        string id = File.ReadAllText(GpuPath).Trim();
        return Array.FindIndex(Gpu.Options, g => g.Id == id);
    }

    public void SaveGpu(int index)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(GpuPath, Gpu.Options[index].Id);
    }

    public async Task<byte[]> Generate(Parameters input, string script = "bridge.py", Action<string>? onCall = null,
        string gpu = "Default", CancellationToken cancel = default, ModalTarget? target = null)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(input.Resolve(), Wire.Default.Parameters);
        Log("bridge", $"Start:{gpu}");
        var startInfo = new ProcessStartInfo(@".venv\Scripts\python.exe")
        {
            ArgumentList = { script, Id.ToString("N"), gpu },
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (target is not null)
        {
            startInfo.Environment["ANIMA_MODAL_APP"] = target.App;
            startInfo.Environment["ANIMA_MODAL_ENVIRONMENT"] = target.Environment;
        }
        using var child = Process.Start(startInfo)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var registration = timeout.Token.Register(() =>
        {
            try { child.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        using var buffer = new MemoryStream();
        var output = child.StandardOutput.BaseStream.CopyToAsync(buffer);
        var errors = ReadBridgeDiagnostics(child.StandardError, onCall);
        // 最初の行は JSON。受付後のキャンセルだけを同じパイプで通知する。
        var stream = child.StandardInput.BaseStream;
        await stream.WriteAsync(payload);
        await stream.WriteAsync("\n"u8.ToArray());
        await stream.FlushAsync();
        using var signal = cancel.Register(() =>
        {
            try { stream.WriteByte((byte)'C'); stream.Flush(); }
            catch (IOException) { } // 結果が先に届いた場合は子プロセスの終了結果を優先する。
            catch (ObjectDisposedException) { }
        });
        await Task.WhenAll(child.WaitForExitAsync(), output, errors);
        if (timeout.IsCancellationRequested)
        {
            Log("bridge", "LocalWaitTimeout");
            timeout.Token.ThrowIfCancellationRequested();
        }
        var bytes = buffer.ToArray();
        if (child.ExitCode != 0)
        {
            string code = Encoding.ASCII.GetString(bytes);
            code = BridgeCode.Sanitize(code);
            Log("bridge", $"Exit{child.ExitCode}:{code}");
            throw new BridgeFailure(code);
        }
        _ = SessionImageStore.ReadPngDimensions(bytes);
        Log("bridge", "Received");
        return bytes;
    }

    async Task ReadBridgeDiagnostics(StreamReader reader, Action<string>? onCall)
    {
        // 子プロセスの生ログを捨て、照合用に定義した1行だけ取り込む。
        bool recorded = false;
        while (await reader.ReadLineAsync() is { } line)
        {
            if (!recorded && Regex.IsMatch(line, @"\AANIMA_CALL fc-[A-Za-z0-9]{1,64}\z"))
            {
                string id = line["ANIMA_CALL ".Length..];
                Log("enqueue", id);
                recorded = true;
                onCall?.Invoke(id);
            }
        }
    }

    public async Task SaveAsync(byte[] png, string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute .png path.", nameof(path));
        await File.WriteAllBytesAsync(path, png);
        Log("save", "Saved");
    }

    public async Task SaveFileAsync(string sourcePngPath, string destinationPath, Guid? requestId = null,
        Parameters? parameters = null, double? generationSeconds = null)
    {
        if (!Path.IsPathFullyQualified(destinationPath) || !Path.GetExtension(destinationPath).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute .png path.", nameof(destinationPath));
        if (!File.Exists(sourcePngPath))
            throw new FileNotFoundException("Temporary PNG file not found.", sourcePngPath);
        if (parameters is not null)
        {
            byte[] sourceBytes = await File.ReadAllBytesAsync(sourcePngPath);
            byte[] outputBytes = PngMetadata.Embed(sourceBytes, parameters, generationSeconds);
            await File.WriteAllBytesAsync(destinationPath, outputBytes);
        }
        else
        {
            await using var source = new FileStream(sourcePngPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            await source.CopyToAsync(destination);
        }
        Log("save", "Saved", requestId);
    }
}

static class BridgeCode
{
    public static string Sanitize(string? code) =>
        code is not null && Regex.IsMatch(code, @"\A(input|lookup|method|enqueue|remote|cancel|setup|startup|submit|history|execute|read):[A-Za-z0-9_.-]{1,120}\z")
            ? code : "Unknown";
}

sealed class BridgeWorker(Session session, string script = "bridge.py", ModalTarget? target = null) : IAsyncDisposable, IDisposable
{
    const int MaxHeaderBytes = 64 * 1024;
    readonly Lock writeLock = new();
    Process? child;
    Task? stderrDrain;
    ModalTarget? runningTarget;
    bool disposed;

    void EnsureStarted()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (child is { HasExited: false } && Equals(runningTarget, target)) return;
        KillAndReset();
        var startInfo = new ProcessStartInfo(@".venv\Scripts\python.exe")
        {
            ArgumentList = { script, "--worker" },
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (target is not null)
        {
            startInfo.Environment["ANIMA_MODAL_APP"] = target.App;
            startInfo.Environment["ANIMA_MODAL_ENVIRONMENT"] = target.Environment;
        }
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start bridge worker.");
        child = process;
        runningTarget = target;
        // 生の標準エラー出力は破棄しつつ排出し、パイプ詰まりとログ漏洩を防ぐ。
        stderrDrain = Task.Run(async () =>
        {
            try
            {
                while (await process.StandardError.ReadLineAsync() is not null) { }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        });
    }

    public async Task<byte[]> GenerateAsync(Guid requestId, Parameters input, Action<string>? onCall = null,
        string gpu = "Default", Func<bool>? terminateContainers = null, CancellationToken cancel = default)
    {
        var resolved = input.Resolve();
        string rid = requestId.ToString("N");
        EnsureStarted();
        var process = child!;
        var stdin = process.StandardInput.BaseStream;
        var stdout = process.StandardOutput.BaseStream;

        session.Log("bridge", $"Start:{gpu}", requestId);
        var command = JsonSerializer.SerializeToUtf8Bytes(
            new WorkerGenerateCommand("generate", rid, gpu, resolved), Wire.Default.WorkerGenerateCommand);
        lock (writeLock)
        {
            stdin.Write(command);
            stdin.WriteByte((byte)'\n');
            stdin.Flush();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var timeoutReg = timeout.Token.Register(() => KillAndReset());
        using var cancelReg = cancel.Register(() =>
        {
            bool terminate = terminateContainers?.Invoke() ?? false;
            var cancelBytes = JsonSerializer.SerializeToUtf8Bytes(
                new WorkerCancelCommand("cancel", rid, terminate), Wire.Default.WorkerCancelCommand);
            lock (writeLock)
            {
                try
                {
                    if (child == process && !process.HasExited)
                    {
                        stdin.Write(cancelBytes);
                        stdin.WriteByte((byte)'\n');
                        stdin.Flush();
                    }
                }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        });

        try
        {
            bool callRecorded = false;
            while (true)
            {
                var line = await ReadLineAsciiAsync(stdout, timeout.Token);
                if (line is null)
                    throw new IOException("Bridge worker exited unexpectedly.");
                var evt = JsonSerializer.Deserialize(line, Wire.Default.WorkerEvent)
                    ?? throw new InvalidDataException("Invalid worker event.");
                if (!string.Equals(evt.RequestId, rid, StringComparison.Ordinal))
                    throw new InvalidDataException("Unexpected worker requestId.");
                switch (evt.Event)
                {
                    case "call":
                        if (!callRecorded && evt.CallId is not null && Regex.IsMatch(evt.CallId, @"\Afc-[A-Za-z0-9]{1,64}\z"))
                        {
                            callRecorded = true;
                            session.Log("enqueue", evt.CallId, requestId);
                            onCall?.Invoke(evt.CallId);
                        }
                        break;
                    case "result":
                        if (evt.Size <= 0 || evt.Size > 128 * 1024 * 1024)
                            throw new InvalidDataException("Invalid PNG size from worker.");
                        var bytes = new byte[evt.Size];
                        await stdout.ReadExactlyAsync(bytes, timeout.Token);
                        _ = SessionImageStore.ReadPngDimensions(bytes);
                        session.Log("bridge", "Received", requestId);
                        return bytes;
                    case "error":
                        string code = BridgeCode.Sanitize(evt.Code);
                        session.Log("bridge", $"Error:{code}", requestId);
                        throw new BridgeFailure(code);
                    default:
                        throw new InvalidDataException("Unknown worker event type.");
                }
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            session.Log("bridge", "LocalWaitTimeout", requestId);
            KillAndReset();
            throw;
        }
        catch (BridgeFailure)
        {
            throw;
        }
        catch (Exception)
        {
            KillAndReset();
            throw;
        }
    }

    // StreamReader の先読みで直後の PNG バイナリを消費しないよう、同一ストリームを1バイト単位で読む。
    static async Task<string?> ReadLineAsciiAsync(Stream stream, CancellationToken ct)
    {
        var one = new byte[1];
        using var header = new MemoryStream(128);
        while (true)
        {
            int read = await stream.ReadAsync(one.AsMemory(0, 1), ct);
            if (read == 0)
                return header.Length == 0 ? null : Encoding.ASCII.GetString(header.ToArray());
            byte b = one[0];
            if (b == (byte)'\n')
                return Encoding.ASCII.GetString(header.ToArray());
            if (b != (byte)'\r')
            {
                if (header.Length >= MaxHeaderBytes)
                    throw new InvalidDataException("Worker header line too long.");
                header.WriteByte(b);
            }
        }
    }

    void KillAndReset()
    {
        Process? current;
        lock (writeLock)
        {
            current = child;
            child = null;
            runningTarget = null;
        }
        if (current is null) return;
        try
        {
            if (!current.HasExited)
                current.Kill(true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally { current.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        Process? current;
        lock (writeLock)
        {
            current = child;
            child = null;
            runningTarget = null;
        }
        if (current is not null)
        {
            try
            {
                current.StandardInput.Close();
                using var exitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await current.WaitForExitAsync(exitCts.Token);
            }
            catch (Exception)
            {
                try { if (!current.HasExited) current.Kill(true); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            finally { current.Dispose(); }
        }
        if (stderrDrain is not null)
        {
            try { await stderrDrain; }
            catch (Exception) { }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        KillAndReset();
    }
}
