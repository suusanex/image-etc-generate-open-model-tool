using System.Diagnostics;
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
}

record Parameters(string Prompt = "", string Negative = "", int Width = 1024,
    int Height = 1024, long Seed = -1, int Steps = 30, double Cfg = 4, string Sampler = Samplers.Default,
    int KeepWarmSeconds = 60)
{
    public Parameters Resolve()
    {
        static bool Size(int n) => n is >= 64 and <= 2048 && n % 8 == 0;
        if (KeepWarmSeconds is < 2 or > 3600 || string.IsNullOrWhiteSpace(Prompt) || Negative is null ||
            !Size(Width) || !Size(Height) || Seed < -1 || Steps is < 1 or > 100 ||
            !double.IsFinite(Cfg) || Cfg is < 0 or > 100)
            throw new ArgumentException();
        if (!Samplers.Names.Contains(Sampler))
            throw new ArgumentException("Unsupported sampler.", nameof(Sampler));
        return Seed == -1 ? this with { Seed = Random.Shared.NextInt64() } : this;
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

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Parameters))]
[JsonSerializable(typeof(ModalSettings))]
[JsonSerializable(typeof(Entry))]
partial class Wire : JsonSerializerContext;

class Session(string root)
{
    public string LogPath => Path.Combine(root, "events.jsonl");
    public Guid Id { get; } = Guid.NewGuid();
    readonly Stopwatch elapsed = Stopwatch.StartNew();

    public void Log(string stage, string result)
    {
        Directory.CreateDirectory(root);
        var entry = new Entry(DateTimeOffset.UtcNow, Id, stage, elapsed.ElapsedMilliseconds, result);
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
            string code = System.Text.Encoding.ASCII.GetString(bytes);
            code = Regex.IsMatch(code, @"\A(input|lookup|method|enqueue|remote|cancel|setup|startup|submit|history|execute|read):[A-Za-z0-9_.-]{1,120}\z")
                ? code : "Unknown";
            Log("bridge", $"Exit{child.ExitCode}:{code}");
            throw new BridgeFailure(code);
        }
        if (!bytes.AsSpan().StartsWith(new byte[] {137, 80, 78, 71, 13, 10, 26, 10}))
        {
            Log("bridge", "InvalidPngSignature");
            throw new InvalidDataException();
        }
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
}
