#!/usr/bin/env dotnet
#:package Microsoft.UI.Reactor@0.1.0-preview.18
#:package Microsoft.UI.Reactor.Devtools@0.1.0-preview.18
#:package Microsoft.WindowsAppSDK@2.2.0
#:property OutputType=WinExe
#:property TargetFramework=net11.0-windows10.0.22621.0
#:property UseWinUI=true
#:property WindowsPackageType=None
#:property PublishAot=false
#:property Platform=x64
#:property DefineConstants=DEBUG;TRACE;ANIMA_STUB
#:property RuntimeHostConfigurationOptions=Reactor.DevtoolsSupport=true
#:include Studio.cs

using Microsoft.UI.Reactor;
using System.Diagnostics;
using System.IO.Compression;
using System.Buffers.Binary;
using System.Text.Json;

try
{
    ReactorApp.Run<Studio>(new WindowSpec
    {
        Title = "Anima Studio [STUB]",
        Width = 1180,
        Height = 880,
        MinWidth = 420,
        MinHeight = 520
    });
}
finally
{
    StudioStubHost.CleanupRootIfOwned();
}

static class StudioStubHost
{
    static int renderSeq;
    static string? ownedRoot;
    public static double LastPopupOffset = -1;

    public static int NextRenderSeq() => Interlocked.Increment(ref renderSeq);

    public static string PrepareRoot()
    {
        string? custom = Environment.GetEnvironmentVariable("ANIMA_STUB_ROOT");
        string root;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            root = Path.GetFullPath(custom);
        }
        else
        {
            root = Path.Combine(Path.GetTempPath(), $"AnimaStudioStub-{Environment.ProcessId}");
            ownedRoot = root;
        }
        Directory.CreateDirectory(root);

        string settingsPath = Path.Combine(root, "settings.json");
        if (!File.Exists(settingsPath))
        {
            File.WriteAllText(settingsPath,
                """{"modalApp":"stub-app","modalEnvironment":"stub","modalWorkspace":"","notifyOnCompletion":false,"includePreview":false}""");
        }

        string generationPath = Path.Combine(root, "generation.json");
        if (!File.Exists(generationPath))
        {
            File.WriteAllText(generationPath,
                """{"prompt":"1girl, stub test prompt","negative":"lowres","width":512,"height":512,"seed":-1,"steps":4,"cfg":4,"sampler":"euler_ancestral","keepWarmSeconds":15}""");
        }

        string charactersPath = Path.Combine(root, "characters.json");
        if (!File.Exists(charactersPath))
        {
            int count = ReadEnvInt("ANIMA_STUB_CHARACTERS", 25, 1, 200);
            var list = Enumerable.Range(1, count)
                .Select(i => new { name = $"Character {i:D2} (Series {(i - 1) % 5 + 1})", tag = $"char_{i:D2} \\(series\\)" })
                .ToArray();
            File.WriteAllText(charactersPath, JsonSerializer.Serialize(new { characters = list }));
        }

        return root;
    }

    public static void CleanupRootIfOwned()
    {
        if (ownedRoot is null) return;
        try
        {
            if (Directory.Exists(ownedRoot))
                Directory.Delete(ownedRoot, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static IGenerationWorker CreateWorker(Session session, ModalTarget target) =>
        new StubGenerationWorker(session, target);

    public static int ReadEnvInt(string name, int fallback, int min, int max)
    {
        string? raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, out int value) ? Math.Clamp(value, min, max) : fallback;
    }
}

// Modal や Python を一切呼ばず、遅延付きで合成 PNG を返すインプロセススタブ。
sealed class StubGenerationWorker(Session session, ModalTarget target) : IGenerationWorker
{
    int callCounter;

    public async Task<byte[]> GenerateAsync(Guid requestId, Parameters input, Action<string>? onCall = null,
        string gpu = "Default", Func<bool>? terminateContainers = null, CancellationToken cancel = default)
    {
        _ = target;
        int enqueueDelayMs = StudioStubHost.ReadEnvInt("ANIMA_STUB_ENQUEUE_MS", 300, 0, 60_000);
        int generateDelayMs = StudioStubHost.ReadEnvInt("ANIMA_STUB_GENERATE_MS", 2500, 0, 60_000);
        int n = Interlocked.Increment(ref callCounter);
        string callId = $"fc-stub{n:D6}";

        session.Log("bridge", $"StubStart:{gpu}", requestId);
        Debug.WriteLine($"[stub] GenerateAsync #{n} start enqueueDelay={enqueueDelayMs}ms generateDelay={generateDelayMs}ms");

        try
        {
            if (enqueueDelayMs > 0)
                await Task.Delay(enqueueDelayMs, cancel);
            session.Log("enqueue", callId, requestId);
            Debug.WriteLine($"[stub] GenerateAsync #{n} onCall {callId}");
            onCall?.Invoke(callId);

            if (generateDelayMs > 0)
                await Task.Delay(generateDelayMs, cancel);

            byte[] png = CreateSolidPng(input.Width > 0 ? Math.Min(input.Width, 64) : 64,
                                        input.Height > 0 ? Math.Min(input.Height, 64) : 64,
                                        (byte)((n * 67) % 256),
                                        (byte)((n * 113 + 80) % 256),
                                        (byte)((n * 179 + 140) % 256));
            session.Log("bridge", "StubReceived", requestId);
            Debug.WriteLine($"[stub] GenerateAsync #{n} result bytes={png.Length}");
            return png;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            bool terminate = terminateContainers?.Invoke() ?? false;
            session.Log("bridge", $"StubCancelled:terminate={terminate}", requestId);
            Debug.WriteLine($"[stub] GenerateAsync #{n} cancelled terminate={terminate}");
            throw new BridgeFailure("cancel:Terminated");
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public void Dispose() { }

    static byte[] CreateSolidPng(int width, int height, byte r, byte g, byte b)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..8], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 2; // RGB
        WriteChunk(ms, "IHDR"u8, ihdr);

        byte[] raw = new byte[height * (1 + width * 3)];
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * (1 + width * 3);
            raw[rowStart] = 0;
            for (int x = 0; x < width; x++)
            {
                int px = rowStart + 1 + x * 3;
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
            }
        }
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);
        WriteChunk(ms, "IDAT"u8, compressed.ToArray());
        WriteChunk(ms, "IEND"u8, []);
        return ms.ToArray();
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

    static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte bt in type.ToArray().Concat(data.ToArray()))
        {
            crc ^= bt;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }
}
