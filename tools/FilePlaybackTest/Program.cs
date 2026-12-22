using System.Diagnostics;
using Usb3Video.Core.Models;
using Usb3Video.FilePlayback;
using FilePlaybackTest;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var root = Environment.CurrentDirectory;
var runtime = Path.Combine(root, "third_party", "libvlc", "win-x64");
var fixtures = Path.Combine(root, "artifacts", "media-fixtures");
var outputDir = Path.Combine(root, "artifacts", "fileplayback-test");
Directory.CreateDirectory(outputDir);
var log = new ConsoleAppLog(outputDir) { Echo = false };
var passed = 0;
var failed = 0;

void Check(string name, bool condition, string detail)
{
    if (condition) { passed++; Console.WriteLine($"PASS {name}: {detail}"); }
    else { failed++; Console.WriteLine($"FAIL {name}: {detail}"); }
}

VlcFilePlaybackEngine NewEngine() => new(log, runtime);

foreach (var (file, expectedW, expectedH) in new[]
{
    ("test_60fps_1080p_h264.mp4", 1920, 1080),
    ("test_30fps_720p_h264.mkv", 1280, 720),
    ("test_24fps_640x480_vp9.webm", 640, 480),
    ("test_25fps_854x480_mpeg4.avi", 854, 480),
})
{
    var source = Path.Combine(fixtures, file);
    foreach (var decoder in new[] { DecoderPreference.Auto, DecoderPreference.SoftwareOnly })
    {
        using var engine = NewEngine();
        using var observer = new EngineObserver(engine);
        var clock = Stopwatch.StartNew();
        var sink = new TestFrameSink(file, clock);
        var ok = engine.Play(source, new FilePlaybackOptions(decoder, Loop: false, Mute: true, Volume: 0), sink);
        var opened = Wait.Until(() => observer.Opened.Length > 0, 6000);
        Wait.Until(() => sink.FrameCount >= 20, 5000);
        var info = observer.Opened.LastOrDefault();
        var frames = sink.FrameCount;
        var first = sink.FirstInfo;
        var detail = $"decoder={decoder} frames={frames} info={info?.Width}x{info?.Height} sar={info?.SarNumerator}:{info?.SarDenominator} fps={info?.SourceFrameRate:0.###} codec={info?.CodecLabel} decoderLabel={info?.DecoderLabel} hw={info?.IsHardwareDecoding} failed=[{string.Join(";", observer.FailedMessages)}]";
        Check($"play {file} [{decoder}]", ok && opened && frames > 0 && first is { Width: var w, Height: var h } && w == expectedW && h == expectedH, detail);
        if (file.EndsWith("test_60fps_1080p_h264.mp4") && decoder == DecoderPreference.Auto)
            sink.SaveFirstPng(Path.Combine(outputDir, "first_1080p.png"));
        engine.Stop();
    }
}

// Pure colour check: red video must come out BGRA with R high, B low.
{
    using var engine = NewEngine();
    using var observer = new EngineObserver(engine);
    var clock = Stopwatch.StartNew();
    var sink = new TestFrameSink("red", clock);
    var source = Path.Combine(root, "tools", "FilePlaybackTest", "fixtures", "pure_red.mp4");
    var ok = engine.Play(source, new FilePlaybackOptions(DecoderPreference.SoftwareOnly, false, true, 0), sink);
    Wait.Until(() => sink.FrameCount > 0, 5000);
    var px = sink.FirstInfo is not null ? sink.SampleFirst(100, 100) : default;
    Check("BGRA colour order (red stays red)", ok && px.R > 180 && px.B < 70 && px.G < 80, $"B={px.B} G={px.G} R={px.R} A={px.A} frames={sink.FrameCount}");
    engine.Stop();
}

// Natural end (Loop=false) -> Ended event.
{
    using var engine = NewEngine();
    using var observer = new EngineObserver(engine);
    var clock = Stopwatch.StartNew();
    var sink = new TestFrameSink("end", clock);
    var ok = engine.Play(Path.Combine(fixtures, "standby_loop.mp4"), new FilePlaybackOptions(DecoderPreference.Auto, Loop: false, Mute: true, Volume: 0), sink);
    var ended = Wait.Until(() => observer.EndedCount > 0, 9000);
    Check("natural end raises Ended", ok && ended && sink.FrameCount > 20, $"ended={observer.EndedCount} frames={sink.FrameCount} elapsedMs={clock.ElapsedMilliseconds}");
    engine.Stop();
}

// Loop=true -> still producing frames after crossing the clip's own duration.
{
    using var engine = NewEngine();
    using var observer = new EngineObserver(engine);
    var clock = Stopwatch.StartNew();
    var sink = new TestFrameSink("loop", clock);
    var ok = engine.Play(Path.Combine(fixtures, "standby_loop.mp4"), new FilePlaybackOptions(DecoderPreference.Auto, Loop: true, Mute: true, Volume: 0), sink);
    Wait.Until(() => sink.FrameCount > 20, 5000);
    var before = sink.FrameCount;
    Thread.Sleep(2500);
    var after = sink.FrameCount;
    Check("Loop=true keeps producing frames", ok && after > before + 20 && observer.EndedCount == 0, $"frames={before}->{after} ended={observer.EndedCount} failed=[{string.Join(";", observer.FailedMessages)}]");
    engine.Stop();
}

// Invalid file -> Failed or Play false.
{
    using var engine = NewEngine();
    using var observer = new EngineObserver(engine);
    var clock = Stopwatch.StartNew();
    var sink = new TestFrameSink("bad", clock);
    var ok = engine.Play(Path.Combine(outputDir, "missing.mp4"), new FilePlaybackOptions(DecoderPreference.Auto, false, true, 0), sink);
    var failedFast = Wait.Until(() => observer.FailedMessages.Length > 0, 4000);
    Check("invalid file reports failure", !ok || failedFast, $"playReturned={ok} failed={failedFast} msg=[{string.Join(";", observer.FailedMessages)}]");
    engine.Stop();
}

Console.WriteLine($"FilePlaybackTest: {passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
