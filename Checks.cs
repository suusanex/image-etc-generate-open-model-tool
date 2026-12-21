#!/usr/bin/env dotnet
#:include ClientCore.cs

using System.Text.Json;

string root = Directory.CreateTempSubdirectory().FullName;
try
{
    var run = new Session(root);
    var p = run.Load();
    if (p.Width != 1024 || p.Seed != -1) throw new Exception("Defaults");
    File.Copy("generation.example.json", Path.Combine(root, "generation.json"));
    if (run.Load() != p) throw new Exception("Template");
    foreach (var bad in new[] { p, p with { Prompt = "x", Width = 65 }, p with { Prompt = "x", Cfg = double.NaN } })
    {
        try { bad.Resolve(); throw new Exception("Accepted invalid input"); }
        catch (ArgumentException) { }
    }
    p = p with { Prompt = "synthetic-検査", Negative = "exclude-test" };
    var bytes = await run.Generate(p, "fixture.py");
    var path = run.Save(bytes, root);
    if (!File.ReadAllBytes(path).SequenceEqual(bytes) || path == run.Save(bytes, root))
        throw new Exception("Save");
    try { await run.Generate(p with { Seed = 42 }, "fixture.py"); throw new Exception("Expected failure"); }
    catch (IOException) { }
    var log = File.ReadAllText(run.LogPath);
    if (log.Contains("synthetic") || log.Contains("exclude-test") ||
        !log.Contains("execute:node7.OutOfMemoryError") || !log.Contains("fc-fixture0123"))
        throw new Exception("Diagnostics");
    foreach (string line in File.ReadLines(run.LogPath)) using (JsonDocument.Parse(line)) { }
    Console.WriteLine("Client checks passed");
}
finally { Directory.Delete(root, true); }
