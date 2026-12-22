using System.Diagnostics;
using LibVLCSharp.Shared;

var runtimeArg = args.FirstOrDefault(a => a.StartsWith("--runtime=", StringComparison.OrdinalIgnoreCase));
var runtime = runtimeArg is not null
    ? Path.GetFullPath(runtimeArg["--runtime=".Length..])
    : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "third_party", "libvlc", "win-x64"));
Console.WriteLine("runtime=" + runtime);
Console.WriteLine("exists=" + Directory.Exists(runtime));
var sw = Stopwatch.StartNew();
Core.Initialize(runtime);
Console.WriteLine($"Core.Initialize {sw.ElapsedMilliseconds} ms");
var vlcArgs = args0(args.Where(a => !a.StartsWith("--runtime=", StringComparison.OrdinalIgnoreCase)).ToArray());
for (var i = 1; i <= 3; i++)
{
    sw.Restart();
    var lib = new LibVLC(false, vlcArgs);
    var created = sw.ElapsedMilliseconds;
    lib.Log += (_, e) =>
    {
        if (e.Message.Contains("plugins", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("cache", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("plug-in", StringComparison.OrdinalIgnoreCase) ||
            e.Message.Contains("plugin", StringComparison.OrdinalIgnoreCase))
            Console.WriteLine("  [vlc] " + e.Message);
    };
    // Give the log thread a brief moment to drain startup diagnostics.
    Thread.Sleep(500);
    Console.WriteLine($"new LibVLC #{i}: {created} ms");
    lib.Dispose();
}
return;

static string[] args0(string[] a) => a.Length == 0 ? new[] { "--verbose=2" } : a;
