using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Usb3Video.Audio;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Models;

Console.OutputEncoding = Encoding.UTF8;
Console.WriteLine("=== Usb3Video.Audio verification harness ===");

if (args.Contains("--probe"))
{
    using var probeEnumerator = new MMDeviceEnumerator();
    foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
    {
        Console.WriteLine($"--- {flow} ---");
        foreach (var d in probeEnumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            try
            {
                using var c = d.AudioClient;
                var mf = c.MixFormat;
                string sub = mf is WaveFormatExtensible ext ? ext.SubFormat.ToString() : "-";
                Console.WriteLine($"  {d.FriendlyName} | {d.ID} | enc={mf.Encoding} sub={sub} | {AudioFormatUtils.Describe(mf)} | blockAlign={mf.BlockAlign}");
            }
            catch (Exception ex)
            {
                Console.WriteLine("  ERROR " + ex.Message);
            }
            finally
            {
                d.Dispose();
            }
        }
    }
    return 0;
}

int passes = 0, failures = 0;
void Check(string name, bool ok, string? detail = null)
{
    if (ok) passes++; else failures++;
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}" + (detail is null ? "" : $" — {detail}"));
}

bool WaitUntil(Func<bool> condition, int timeoutMs)
{
    var sw = Stopwatch.StartNew();
    while (sw.ElapsedMilliseconds < timeoutMs)
    {
        if (condition()) return true;
        Thread.Sleep(20);
    }
    return condition();
}

static byte[] Shorts(params short[] samples)
{
    var bytes = new byte[samples.Length * 2];
    for (int i = 0; i < samples.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
    return bytes;
}

static short[] ReadShorts(byte[] buffer, int length)
{
    var result = new short[length / 2];
    for (int i = 0; i < result.Length; i++) result[i] = BinaryPrimitives.ReadInt16LittleEndian(buffer.AsSpan(i * 2));
    return result;
}

static void Write24(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); }
static int Read24(byte[] b, int o) { int v = b[o] | (b[o + 1] << 8) | (b[o + 2] << 16); if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000); return v; }

static byte[] MakeTone(WaveFormat fmt, int frames, double frequency, double amplitude = 0.5)
{
    var data = new byte[frames * fmt.BlockAlign];
    var kind = AudioFormatUtils.GetSampleKind(fmt);
    int bytesPerSample = fmt.BitsPerSample / 8;
    for (int i = 0; i < frames; i++)
    {
        double value = amplitude * Math.Sin(2 * Math.PI * frequency * i / fmt.SampleRate);
        for (int c = 0; c < fmt.Channels; c++)
        {
            int off = i * fmt.BlockAlign + c * bytesPerSample;
            if (kind == PcmSampleKind.Float && fmt.BitsPerSample == 32)
                BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(off, 4), (float)value);
            else if (kind == PcmSampleKind.Pcm && fmt.BitsPerSample == 16)
                BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(off, 2), (short)(value * short.MaxValue));
            else if (kind == PcmSampleKind.Pcm && fmt.BitsPerSample == 24)
                Write24(data, off, (int)(value * 8388607));
        }
    }
    return data;
}

static double MeasureRms(byte[] data, WaveFormat fmt, int startFrame, int frames)
{
    double sum = 0;
    int count = 0;
    int bytesPerSample = fmt.BitsPerSample / 8;
    int totalFrames = data.Length / fmt.BlockAlign;
    var kind = AudioFormatUtils.GetSampleKind(fmt);
    for (int i = startFrame; i < startFrame + frames && i < totalFrames; i++)
    {
        for (int c = 0; c < fmt.Channels; c++)
        {
            int off = i * fmt.BlockAlign + c * bytesPerSample;
            double value;
            if (kind == PcmSampleKind.Float && fmt.BitsPerSample == 32)
                value = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(off, 4));
            else if (fmt.BitsPerSample == 16)
                value = BinaryPrimitives.ReadInt16LittleEndian(data.AsSpan(off, 2)) / 32768.0;
            else if (fmt.BitsPerSample == 24)
                value = Read24(data, off) / 8388608.0;
            else
                value = 0;
            sum += value * value;
            count++;
        }
    }
    return count > 0 ? Math.Sqrt(sum / count) : 0;
}

static (bool ok, string detail) RunResampleCase(WaveFormat inFormat, WaveFormat outFormat, int milliseconds = 1000)
{
    try
    {
        int inFrames = inFormat.SampleRate * milliseconds / 1000;
        var ring = new CaptureRingBuffer(inFormat, Math.Max(inFormat.AverageBytesPerSecond * 2, 65536));
        var tone = MakeTone(inFormat, inFrames, 440, 0.5);
        ring.Write(tone, 0, tone.Length);

        var feed = new ResamplerInputWaveProvider(ring, 10);
        using var resampler = new MediaFoundationResampler(feed, outFormat) { ResamplerQuality = 60 };
        var frames = new FrameCounter();
        var provider = new OutputWaveProvider(resampler, outFormat, frames, 0.5);

        int totalBytes = outFormat.AverageBytesPerSecond * milliseconds / 1000;
        var output = new byte[totalBytes];
        int done = 0;
        int chunkBytes = Math.Max(1, outFormat.SampleRate * 60 / 1000) * outFormat.BlockAlign;
        while (done < totalBytes)
        {
            int want = Math.Min(totalBytes - done, chunkBytes);
            done += provider.Read(output, done, want);
        }

        double rms = MeasureRms(output, outFormat, outFormat.SampleRate / 10, outFormat.SampleRate / 2);
        return (rms > 0.05 && frames.Value > 0, $"rms={rms:F3}, frames={frames.Value}");
    }
    catch (Exception ex)
    {
        return (false, ex.GetType().Name + ": " + ex.Message);
    }
}

// =====================================================================================
// 1. Pure (non-hardware) helper checks
// =====================================================================================
Console.WriteLine("\n--- 1. Latency mapping ---");
Check("LowLatency = 60 ms", WasapiAudioEngine.GetLatencyMilliseconds(AudioBufferProfile.LowLatency) == 60);
Check("Balanced = 120 ms", WasapiAudioEngine.GetLatencyMilliseconds(AudioBufferProfile.Balanced) == 120);
Check("Smooth = 250 ms", WasapiAudioEngine.GetLatencyMilliseconds(AudioBufferProfile.Smooth) == 250);

Console.WriteLine("\n--- 2. Format equivalence (standard vs WAVE_FORMAT_EXTENSIBLE) ---");
var fmtFloatStd = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
var fmtFloatExt = new WaveFormatExtensible(48000, 32, 2);
var fmtPcm16Std = new WaveFormat(48000, 16, 2);
var fmtPcm16Ext = new WaveFormatExtensible(48000, 16, 2);
Check("float32 standard == float32 extensible", AudioFormatUtils.AreEquivalent(fmtFloatStd, fmtFloatExt));
Check("pcm16 standard == pcm16 extensible", AudioFormatUtils.AreEquivalent(fmtPcm16Std, fmtPcm16Ext));
Check("pcm16 vs float32 not equivalent", !AudioFormatUtils.AreEquivalent(fmtPcm16Std, fmtFloatStd));
Check("different sample rate not equivalent", !AudioFormatUtils.AreEquivalent(fmtPcm16Std, new WaveFormat(44100, 16, 2)));
Check("different channel count not equivalent", !AudioFormatUtils.AreEquivalent(fmtPcm16Std, new WaveFormat(48000, 16, 1)));
Check("kind of extensible float is Float", AudioFormatUtils.GetSampleKind(fmtFloatExt) == PcmSampleKind.Float);
Check("kind of extensible pcm is Pcm", AudioFormatUtils.GetSampleKind(fmtPcm16Ext) == PcmSampleKind.Pcm);

Console.WriteLine("\n--- 2b. Capture endpoint name selection ---");
Check("preferred fragment match wins", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone (Realtek)", "数字音频接口 (USB3 Digital Audio)", "USB3 Camera" }, "USB3") == 1);
Check("preferred match that also carries the hint is preferred", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "USB3 Camera", "数字音频接口 (USB3 Digital Audio)" }, "USB3") == 1);
Check("preferred-only match accepted when no hint match exists", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "USB3 Camera", "Microphone" }, "USB3") == 0);
Check("PreferredInputName match is case-insensitive", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone", "数字音频接口 (USB3 Digital Audio)" }, "usb3 digital") == 1);
Check("fallback tier matches USB3 Digital Audio", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone", "数字音频接口 (USB3 Digital Audio)" }, "DoesNotExist") == 1);
Check("empty preferred name still uses the fallback tier", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone", "USB3 Digital Audio" }, "") == 1);
Check("no match returns -1", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone", "Line In" }, "USB3") == -1);
Check("no devices returns -1", WasapiAudioEngine.SelectCaptureDeviceIndex(Array.Empty<string>(), "USB3") == -1);
Check("null names are ignored", WasapiAudioEngine.SelectCaptureDeviceIndex(new string[] { null!, "USB3 Digital Audio" }, "USB3") == 1);
Check("experimental generic fallback matches HDMI capture audio", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone (Realtek)", "HDMI Capture Audio" }, "USB3") == 1);
Check("experimental fallback skips USB microphones", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone (USB Audio Device)", "Line In" }, "USB3") == -1);
Check("experimental fallback picks non-microphone USB endpoint", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone (USB Audio Device)", "USB Digital Audio Interface" }, "USB3") == 1);
Check("experimental fallback prefers capture hint over plain USB", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "USB Audio Device", "Camera HDMI Audio" }, "USB3") == 1);
Check("experimental fallback picks generic non-microphone USB endpoint last", WasapiAudioEngine.SelectCaptureDeviceIndex(new[] { "Microphone (USB Audio Device)", "USB Audio Device" }, "USB3") == 1);

Console.WriteLine("\n--- 3. CaptureRingBuffer ---");
{
    var fmt = new WaveFormat(1000, 16, 1); // block align = 2
    var ring = new CaptureRingBuffer(fmt, 8); // 4 frames
    Check("capacity is frame-aligned", ring.CapacityBytes == 8, $"capacity={ring.CapacityBytes}");

    var data = Shorts(1, 2, 3);
    Check("write 3 frames returns no drop", ring.Write(data, 0, data.Length) == 0);
    var readBuffer = new byte[16];
    int n = ring.Read(readBuffer, 0, 16);
    Check("read returns 6 bytes", n == 6, $"n={n}");
    Check("FIFO order", string.Join(",", ReadShorts(readBuffer, n)) == "1,2,3", string.Join(",", ReadShorts(readBuffer, n)));
    Check("empty ring read returns 0", ring.Read(readBuffer, 0, 16) == 0);

    var fill = Shorts(1, 2, 3, 4, 5);
    long dropped = ring.Write(fill, 0, fill.Length); // 5 frames (10 bytes) > 4-frame capacity
    Check("oversized packet drops 1 oldest frame", dropped == 2, $"dropped={dropped}");
    n = ring.Read(readBuffer, 0, 16);
    Check("newest frames kept", string.Join(",", ReadShorts(readBuffer, n)) == "2,3,4,5", string.Join(",", ReadShorts(readBuffer, n)));

    ring.Write(Shorts(10, 20, 30), 0, 6);
    long drop2 = ring.Write(Shorts(40, 50), 0, 4);
    Check("partial overflow drops oldest frame", drop2 == 2 && ring.DroppedBytes == 4, $"drop2={drop2}, total={ring.DroppedBytes}");
    n = ring.Read(readBuffer, 0, 16);
    Check("wrap-around FIFO order", string.Join(",", ReadShorts(readBuffer, n)) == "20,30,40,50", string.Join(",", ReadShorts(readBuffer, n)));

    ring.Write(new byte[] { 0x7F, 0x00, 0x01 }, 0, 3); // only one complete frame must be kept
    n = ring.Read(readBuffer, 0, 16);
    Check("only complete frames kept", n == 2 && ReadShorts(readBuffer, n).SequenceEqual(new short[] { 0x7F }), $"n={n}");
}

Console.WriteLine("\n--- 4. OutputWaveProvider (silence fill, volume, frame counting) ---");
{
    var fmt = new WaveFormat(48000, 16, 1);
    var src = new TestWaveProvider(fmt, Shorts(1000, -1000, 2000));
    var frames = new FrameCounter();
    var provider = new OutputWaveProvider(src, fmt, frames, 0.5);
    var buffer = new byte[16]; // 8 frames
    int n = provider.Read(buffer, 0, buffer.Length);
    var vals = ReadShorts(buffer, 16);
    Check("always returns the full requested byte count", n == 16, $"n={n}");
    Check("16-bit PCM volume 0.5 applied", vals[0] == 500 && vals[1] == -500 && vals[2] == 1000, string.Join(",", vals));
    Check("underrun padded with silence", vals[3] == 0 && vals[7] == 0);
    Check("frames counted from real data only", frames.Value == 3, $"frames={frames.Value}");

    n = provider.Read(buffer, 0, buffer.Length);
    Check("stalled source still yields full silence buffer", n == 16 && buffer.All(b => b == 0) && frames.Value == 3);

    var f2 = new FrameCounter();
    var provider2 = new OutputWaveProvider(new TestWaveProvider(fmt, Shorts(1234, -1234)), fmt, f2, 0.0);
    var p2buffer = new byte[8];
    provider2.Read(p2buffer, 0, p2buffer.Length);
    Check("volume 0 mutes output but still counts frames", p2buffer.All(b => b == 0) && f2.Value == 2);

    var volumeProvider = new OutputWaveProvider(new TestWaveProvider(fmt, Shorts(1234, -1234)), fmt, new FrameCounter(), 1.0);
    var p3 = new byte[8];
    volumeProvider.Read(p3, 0, 8);
    Check("volume 1 passes samples through",
        ReadShorts(p3, 4).SequenceEqual(new short[] { 1234, -1234 }) && p3.Skip(4).All(b => b == 0));

    // 24-bit PCM scaling
    var fmt24 = new WaveFormat(48000, 24, 1);
    var s24 = new byte[9];
    Write24(s24, 0, 8388607); Write24(s24, 3, -8388608); Write24(s24, 6, 0x400000);
    var p24 = new OutputWaveProvider(new TestWaveProvider(fmt24, s24), fmt24, new FrameCounter(), 0.5);
    var b24 = new byte[12];
    p24.Read(b24, 0, b24.Length);
    Check("24-bit PCM volume 0.5 applied",
        Read24(b24, 0) == 4194304 && Read24(b24, 3) == -4194304 && Read24(b24, 6) == 2097152,
        $"{Read24(b24, 0)},{Read24(b24, 3)},{Read24(b24, 6)}");

    // 32-bit PCM scaling
    var fmt32 = new WaveFormat(48000, 32, 1);
    var s32 = new byte[8];
    BinaryPrimitives.WriteInt32LittleEndian(s32.AsSpan(0), int.MaxValue);
    BinaryPrimitives.WriteInt32LittleEndian(s32.AsSpan(4), int.MinValue);
    var p32 = new OutputWaveProvider(new TestWaveProvider(fmt32, s32), fmt32, new FrameCounter(), 0.5);
    var b32 = new byte[8];
    p32.Read(b32, 0, 8);
    Check("32-bit PCM volume 0.5 applied",
        BinaryPrimitives.ReadInt32LittleEndian(b32.AsSpan(0)) == 1073741824 &&
        BinaryPrimitives.ReadInt32LittleEndian(b32.AsSpan(4)) == -1073741824,
        $"{BinaryPrimitives.ReadInt32LittleEndian(b32.AsSpan(0))},{BinaryPrimitives.ReadInt32LittleEndian(b32.AsSpan(4))}");

    // 32-bit float stereo
    var fmtF = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    var sf = new byte[16];
    BinaryPrimitives.WriteSingleLittleEndian(sf.AsSpan(0), 1.0f);
    BinaryPrimitives.WriteSingleLittleEndian(sf.AsSpan(4), -0.5f);
    BinaryPrimitives.WriteSingleLittleEndian(sf.AsSpan(8), 0.25f);
    BinaryPrimitives.WriteSingleLittleEndian(sf.AsSpan(12), 0f);
    var pf = new OutputWaveProvider(new TestWaveProvider(fmtF, sf), fmtF, new FrameCounter(), 0.25);
    pf.Read(sf, 0, sf.Length);
    Check("32-bit float volume applied",
        Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(sf.AsSpan(0)) - 0.25f) < 1e-6 &&
        Math.Abs(BinaryPrimitives.ReadSingleLittleEndian(sf.AsSpan(4)) + 0.125f) < 1e-6,
        $"{BinaryPrimitives.ReadSingleLittleEndian(sf.AsSpan(0))},{BinaryPrimitives.ReadSingleLittleEndian(sf.AsSpan(4))}");
}

Console.WriteLine("\n--- 5. ResamplerInputWaveProvider (never returns 0, pads silence) ---");
{
    var fmt = new WaveFormat(48000, 16, 2); // 10 ms = 480 frames * 4 bytes = 1920
    var ring = new CaptureRingBuffer(fmt, 48000);
    var feed = new ResamplerInputWaveProvider(ring, 10);
    var big = new byte[20000];
    int n = feed.Read(big, 0, big.Length);
    Check("empty ring yields one chunk of silence", n == 1920 && big.Take(1920).All(b => b == 0), $"n={n}");

    var payload = Shorts(11, 22, 33, 44);
    ring.Write(payload, 0, payload.Length);
    Array.Clear(big);
    n = feed.Read(big, 0, big.Length);
    Check("chunk size respected and partial data padded",
        n == 1920 && ReadShorts(big, 8).SequenceEqual(new short[] { 11, 22, 33, 44 }) && big.Skip(8).Take(1912).All(b => b == 0),
        $"n={n}");

    var small = new byte[8];
    n = feed.Read(small, 0, small.Length);
    Check("respects a smaller caller buffer", n == 8 && small.All(b => b == 0), $"n={n}");
}

Console.WriteLine("\n--- 5b. MediaFoundationResampler integration (format/rate/channel conversion) ---");
{
    var inFloat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    var inPcm16 = new WaveFormat(44100, 16, 2);
    var inPcm24 = new WaveFormat(48000, 24, 2);
    var outPcm16Ext = new WaveFormatExtensible(48000, 16, 2);
    var outFloatExt = new WaveFormatExtensible(48000, 32, 2);

    (bool ok, string detail)[] cases =
    {
        RunResampleCase(inFloat, outPcm16Ext),
        RunResampleCase(inFloat, new WaveFormatExtensible(44100, 16, 2)),
        RunResampleCase(inFloat, new WaveFormatExtensible(48000, 16, 1)),
        RunResampleCase(inFloat, WaveFormat.CreateIeeeFloatWaveFormat(44100, 2)),
        RunResampleCase(inPcm16, outFloatExt),
        RunResampleCase(inPcm24, outPcm16Ext),
    };
    string[] labels =
    {
        "float32 48k stereo -> PCM16 48k stereo (extensible)",
        "float32 48k stereo -> PCM16 44.1k stereo (extensible)",
        "float32 48k stereo -> PCM16 48k mono (extensible)",
        "float32 48k stereo -> float32 44.1k stereo (standard)",
        "PCM16 44.1k stereo -> float32 48k stereo (extensible)",
        "PCM24 48k stereo -> PCM16 48k stereo (extensible)",
    };
    for (int i = 0; i < cases.Length; i++) Check(labels[i], cases[i].ok, cases[i].detail);
}

// =====================================================================================
// 2. Real endpoint checks
// =====================================================================================
Console.WriteLine("\n--- 6. Real endpoints ---");
var log = new ConsoleLog();
using var engine = new WasapiAudioEngine(log);

Console.WriteLine($"  initial status: running={engine.Status.IsRunning}, message={engine.Status.Message}");
Check("new WasapiAudioEngine(log) does not auto-start", !engine.Status.IsRunning);

var outputs = engine.GetOutputDevices();
Console.WriteLine($"  output devices: {outputs.Count}");
foreach (var o in outputs) Console.WriteLine($"    {(o.IsDefault ? "*" : " ")} {o.Name} | {o.Id}");
Check("GetOutputDevices returns active render endpoints", outputs.Count >= 1, $"count={outputs.Count}");
Check("GetOutputDevices marks one default multimedia endpoint", outputs.Count(x => x.IsDefault) == 1);
Check("output device info is populated", outputs.All(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name)));
var inputs = engine.GetInputDevices();
Console.WriteLine($"  input devices: {inputs.Count}");
foreach (var i in inputs) Console.WriteLine($"    input: {i.Name} | {i.Id}");
Check("GetInputDevices returns active capture endpoints", inputs.Count >= 1, $"count={inputs.Count}");
Check("input device info is populated", inputs.All(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name)));

var events = new List<AudioStatus>();
var eventsLock = new object();
engine.StatusChanged += (_, s) =>
{
    lock (eventsLock) events.Add(s);
    Console.WriteLine($"    event: running={s.IsRunning} frames={s.FramesCaptured} rate={s.SampleRate} ch={s.Channels} msg={s.Message}");
};
AudioStatus[] SnapshotEvents() { lock (eventsLock) return events.ToArray(); }

var settings = new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = "", Volume = 0.0, Buffering = AudioBufferProfile.Balanced };
engine.ApplySettings(settings);
bool started = WaitUntil(() => engine.Status.IsRunning, 5000);
var st = engine.Status;
Console.WriteLine($"  after ApplySettings: running={st.IsRunning}, message={st.Message}, in={st.InputName}, out={st.OutputName}, rate={st.SampleRate}, ch={st.Channels}, frames={st.FramesCaptured}");
Check("ApplySettings starts the real pipeline", started && st.IsRunning, st.Message);
Check("input matched the USB3 capture endpoint", st.InputName is not null && st.InputName.Contains("USB3", StringComparison.OrdinalIgnoreCase), st.InputName);
Check("output name is set", !string.IsNullOrWhiteSpace(st.OutputName), st.OutputName);
Check("running status reports PCM format", st.SampleRate > 0 && st.Channels > 0, $"{st.SampleRate} Hz / {st.Channels} ch");
Check("running status message", st.Message == "音频正常", st.Message);

bool framesGrew = WaitUntil(() => engine.Status.FramesCaptured > 0, 3000);
long frames1 = engine.Status.FramesCaptured;
Thread.Sleep(1100);
long frames2 = engine.Status.FramesCaptured;
Console.WriteLine($"  frames: {frames1} -> {frames2}");
Check("FramesCaptured advances (output PCM frames)", framesGrew && frames2 > frames1, $"{frames1} -> {frames2}");
var ev = SnapshotEvents();
Check("StatusChanged fired while running", ev.Any(e => e.IsRunning));
Check("status events carry frame counts", ev.Count(e => e.IsRunning) >= 2 && ev.Where(e => e.IsRunning).Max(e => e.FramesCaptured) >= frames1);
Check("Status getter is current rather than stale", st.FramesCaptured <= frames2);

// --- idempotent ApplySettings (same values, new object) ---
Console.WriteLine("\n--- 7. Idempotence & live volume ---");
int evBefore = SnapshotEvents().Length;
long peakBefore = SnapshotEvents().Where(e => e.IsRunning).Select(e => e.FramesCaptured).DefaultIfEmpty(0).Max();
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = "", Volume = 0.0, Buffering = AudioBufferProfile.Balanced });
Thread.Sleep(800);
var afterIdem = SnapshotEvents();
long framesAfterIdem = engine.Status.FramesCaptured;
Console.WriteLine($"  frames after idempotent ApplySettings: {framesAfterIdem} (peak before {peakBefore}), events {evBefore} -> {afterIdem.Length}");
Check("same settings: still running", engine.Status.IsRunning);
Check("same settings: pipeline was not restarted (frames not reset)",
    framesAfterIdem >= peakBefore + 1000 && afterIdem.Skip(evBefore).Where(e => e.IsRunning).All(e => e.FramesCaptured >= peakBefore),
    $"frames={framesAfterIdem}, peakBefore={peakBefore}");

// volume-only change must not restart
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = "", Volume = 0.2, Buffering = AudioBufferProfile.Balanced });
long framesAtVolumeChange = engine.Status.FramesCaptured;
Thread.Sleep(800);
long framesAfterVolume = engine.Status.FramesCaptured;
Check("volume-only change kept the pipeline running without reset",
    engine.Status.IsRunning && framesAtVolumeChange > 0 && framesAfterVolume > framesAtVolumeChange,
    $"{framesAtVolumeChange} -> {framesAfterVolume}");
Console.WriteLine("  (output volume was raised to 0.2 for ~0.8 s to exercise the software gain path)");

// --- buffer profile change restarts with the new latency ---
Console.WriteLine("\n--- 8. Buffer profile change ---");
int evBeforeBuffering = SnapshotEvents().Length;
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = "", Volume = 0.0, Buffering = AudioBufferProfile.LowLatency });
Check("LowLatency profile restarts and runs", WaitUntil(() => engine.Status.IsRunning, 5000) && engine.Status.IsRunning, engine.Status.Message);
Thread.Sleep(500);
var lowLatencyEvents = SnapshotEvents().Skip(evBeforeBuffering).Where(e => e.IsRunning).ToArray();
Check("restart resets frame counter and emits new running status",
    lowLatencyEvents.Length >= 1 && lowLatencyEvents[0].FramesCaptured < framesAfterVolume,
    string.Join(",", lowLatencyEvents.Select(e => e.FramesCaptured).Take(5)));

foreach (var profile in new[] { AudioBufferProfile.Smooth, AudioBufferProfile.Balanced })
{
    engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = "", Volume = 0.0, Buffering = profile });
    bool ok = WaitUntil(() => engine.Status.IsRunning, 5000);
    Check($"{profile} profile runs", ok, engine.Status.Message);
    Thread.Sleep(300);
}

// --- unmatched preferred name falls back to the USB3 Digital Audio hint ---
Console.WriteLine("\n--- 9. Preferred name fallback ---");
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "__NoSuchUsb3Device__", Volume = 0.0 });
bool fallback = WaitUntil(() => engine.Status.IsRunning, 5000);
Check("unmatched PreferredInputName falls back to the USB3 Digital Audio endpoint",
    fallback && engine.Status.IsRunning && engine.Status.InputName is not null &&
    engine.Status.InputName.Contains("USB3 Digital Audio", StringComparison.OrdinalIgnoreCase),
    $"{engine.Status.Message} / {engine.Status.InputName}");
Thread.Sleep(300);
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "usb3 digital", Volume = 0.0 });
Check("PreferredInputName match is case-insensitive",
    WaitUntil(() => engine.Status.IsRunning, 3000) && engine.Status.InputName?.Contains("USB3 Digital Audio", StringComparison.OrdinalIgnoreCase) == true,
    engine.Status.Message);
Thread.Sleep(250);

// --- invalid OutputDeviceId falls back to default ---
Console.WriteLine("\n--- 10. Output device selection ---");
var defaultOutput = outputs.FirstOrDefault(o => o.IsDefault);
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = "{00000000-0000-0000-0000-000000000000}", Volume = 0.0 });
bool fallbackRan = WaitUntil(() => engine.Status.IsRunning, 5000);
Check("unknown OutputDeviceId falls back to default endpoint",
    fallbackRan && engine.Status.IsRunning && string.Equals(engine.Status.OutputName, defaultOutput?.Name, StringComparison.Ordinal),
    $"out={engine.Status.OutputName} default={defaultOutput?.Name}");
Thread.Sleep(250);

if (defaultOutput is not null)
{
    engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", OutputDeviceId = defaultOutput.Id, Volume = 0.0 });
    bool byId = WaitUntil(() => engine.Status.IsRunning, 5000);
    Check("explicit OutputDeviceId selects that endpoint",
        byId && engine.Status.IsRunning && string.Equals(engine.Status.OutputName, defaultOutput.Name, StringComparison.Ordinal),
        engine.Status.OutputName);
    Thread.Sleep(250);
}

// --- disable / enable / Stop ---
Console.WriteLine("\n--- 11. Disable / enable / Stop ---");
engine.ApplySettings(new AudioSettings { Enabled = false, PreferredInputName = "USB3", Volume = 0.0 });
var disabled = engine.Status;
Console.WriteLine($"  disabled status: running={disabled.IsRunning}, message={disabled.Message}");
Check("Enabled=false stops and reports disabled", !disabled.IsRunning && disabled.Message == "音频已关闭", disabled.Message);
Thread.Sleep(250);
int evAfterDisable = SnapshotEvents().Length;
Thread.Sleep(700);
Check("no status ticks after disabling", SnapshotEvents().Length == evAfterDisable, $"{evAfterDisable} -> {SnapshotEvents().Length}");
engine.ApplySettings(new AudioSettings { Enabled = false, PreferredInputName = "USB3", Volume = 0.0 });
Thread.Sleep(250);
Check("disabled ApplySettings is idempotent (no new events)", SnapshotEvents().Length == evAfterDisable);

engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0 });
bool reenabled = WaitUntil(() => engine.Status.IsRunning, 5000);
Check("re-enabling starts audio again", reenabled && engine.Status.IsRunning, engine.Status.Message);
Thread.Sleep(500);

engine.Stop();
var stopped = engine.Status;
Console.WriteLine($"  after Stop: running={stopped.IsRunning}, message={stopped.Message}");
Check("Stop stops the pipeline", !stopped.IsRunning && stopped.Message == "音频已停止", stopped.Message);
Thread.Sleep(250);
int evAfterStop = SnapshotEvents().Length;
Thread.Sleep(700);
Check("no status ticks after Stop", SnapshotEvents().Length == evAfterStop, $"{evAfterStop} -> {SnapshotEvents().Length}");

engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0 });
Check("ApplySettings restarts after Stop", WaitUntil(() => engine.Status.IsRunning, 5000), engine.Status.Message);
Thread.Sleep(500);

// --- simulated unexpected stop event (same handler path as device removal) ---
Console.WriteLine("\n--- 12. Unexpected stop handling (simulated Stopped event) ---");
var pipelineField = typeof(WasapiAudioEngine).GetField("_pipeline", BindingFlags.Instance | BindingFlags.NonPublic)!;
var onStopped = typeof(WasapiAudioEngine).GetMethod("OnPipelineStopped", BindingFlags.Instance | BindingFlags.NonPublic)!;
var p = pipelineField.GetValue(engine)!;
onStopped.Invoke(engine, new object?[] { p, true, new InvalidOperationException("simulated output failure") });
bool faulted = WaitUntil(() => !engine.Status.IsRunning && engine.Status.Message.Contains("simulated"), 2000);
Console.WriteLine($"  output fault status: running={engine.Status.IsRunning}, message={engine.Status.Message}");
Check("unexpected output stop updates status without throwing", faulted, engine.Status.Message);
Thread.Sleep(400);
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0, Buffering = AudioBufferProfile.Balanced });
Check("next ApplySettings reconnects after output fault", WaitUntil(() => engine.Status.IsRunning, 5000), engine.Status.Message);
Thread.Sleep(500);
Check("frames advance after output fault reconnect", engine.Status.FramesCaptured > 0, $"frames={engine.Status.FramesCaptured}");

var p2 = pipelineField.GetValue(engine)!;
onStopped.Invoke(engine, new object?[] { p2, false, new InvalidOperationException("simulated capture failure") });
bool captureFaulted = WaitUntil(() => !engine.Status.IsRunning && engine.Status.Message.Contains("simulated"), 2000);
Console.WriteLine($"  capture fault status: running={engine.Status.IsRunning}, message={engine.Status.Message}");
Check("unexpected capture stop updates status without throwing", captureFaulted, engine.Status.Message);
Thread.Sleep(400);
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0, Buffering = AudioBufferProfile.Balanced });
Check("next ApplySettings reconnects after capture fault", WaitUntil(() => engine.Status.IsRunning, 5000), engine.Status.Message);
Thread.Sleep(500);

// --- subscriber exception isolation ---
Console.WriteLine("\n--- 13. Subscriber exception isolation ---");
int throwingCalls = 0;
bool throwNow = false;
EventHandler<AudioStatus> badHandler = (_, s) =>
{
    if (Volatile.Read(ref throwNow) && s.IsRunning)
    {
        Interlocked.Increment(ref throwingCalls);
        throw new InvalidOperationException("subscriber boom");
    }
};
engine.StatusChanged += badHandler;
Volatile.Write(ref throwNow, true);
int evBeforeThrow = SnapshotEvents().Length;
bool gotThrow = WaitUntil(() => Volatile.Read(ref throwingCalls) > 0, 2500);
Thread.Sleep(1200);
Volatile.Write(ref throwNow, false);
engine.StatusChanged -= badHandler;
Check("a throwing StatusChanged subscriber is isolated", gotThrow && engine.Status.IsRunning && SnapshotEvents().Length > evBeforeThrow,
    $"throws={throwingCalls}, events={evBeforeThrow}->{SnapshotEvents().Length}");

// --- concurrency stress ---
Console.WriteLine("\n--- 14. Concurrent ApplySettings / Stop stress ---");
var errors = new ConcurrentBag<Exception>();
var cts = new CancellationTokenSource();
var workers = new List<Task>();
for (int i = 0; i < 3; i++)
{
    int id = i;
    workers.Add(Task.Run(() =>
    {
        int n = 0;
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var s = new AudioSettings
                {
                    Enabled = (n + id) % 4 != 0,
                    PreferredInputName = "USB3",
                    OutputDeviceId = "",
                    Volume = 0.0,
                    Buffering = (AudioBufferProfile)((n + id) % 3),
                };
                engine.ApplySettings(s);
                if (n % 5 == 0) engine.Stop();
                _ = engine.Status;
                _ = engine.GetOutputDevices();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
            n++;
            Thread.Sleep(25);
        }
    }));
}
Thread.Sleep(3000);
cts.Cancel();
bool workersDone = Task.WaitAll(workers.ToArray(), 8000);
Console.WriteLine($"  concurrent workers done={workersDone}, errors={errors.Count}");
foreach (var e in errors.Take(3)) Console.WriteLine("    " + e.GetType().Name + ": " + e.Message);
Check("concurrent ApplySettings/Stop/Status produced no exceptions", errors.IsEmpty);
Check("stress workers finished (no deadlock)", workersDone);
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0, Buffering = AudioBufferProfile.Balanced });
bool recovered = WaitUntil(() => engine.Status.IsRunning, 6000);
Check("engine recovers to running after stress", recovered, engine.Status.Message);
Thread.Sleep(500);
Check("frames advance after stress", engine.Status.FramesCaptured > 0, $"frames={engine.Status.FramesCaptured}");

// --- initial settings constructor & disposal ---
Console.WriteLine("\n--- 15. initialSettings constructor & Dispose ---");
var e2 = new WasapiAudioEngine(log, new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0 });
Check("initialSettings constructor starts audio", WaitUntil(() => e2.Status.IsRunning, 5000), e2.Status.Message);
Thread.Sleep(600);
e2.Dispose();
e2.Dispose();
Check("Dispose is idempotent and stops status", !e2.Status.IsRunning);
e2.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0 });
Thread.Sleep(400);
Check("ApplySettings after Dispose is a no-op", !e2.Status.IsRunning);

engine.Dispose();
var disposedStatus = engine.Status;
engine.Dispose();
Console.WriteLine($"  after Dispose: running={disposedStatus.IsRunning}, message={disposedStatus.Message}");
Check("Dispose stops a running engine", !disposedStatus.IsRunning && disposedStatus.Message == "音频已停止", disposedStatus.Message);
engine.ApplySettings(new AudioSettings { Enabled = true, PreferredInputName = "USB3", Volume = 0.0 });
Thread.Sleep(400);
Check("ApplySettings after Dispose does not restart", !engine.Status.IsRunning);
engine.Stop();

Console.WriteLine($"\n=== RESULT: {passes} passed, {failures} failed ===");
return failures == 0 ? 0 : 1;

sealed class ConsoleLog : IAppLog
{
    private readonly object _sync = new();
    public string LogDirectory => Path.Combine(Path.GetTempPath(), "Usb3Video.AudioTest");
    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message, Exception? exception = null) =>
        Write("ERROR", message + (exception is null ? "" : " | " + exception.GetType().Name + ": " + exception.Message));

    private void Write(string level, string message)
    {
        lock (_sync)
        {
            Console.WriteLine($"    log {level}: {message}");
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(Path.Combine(LogDirectory, "audiotest.log"), $"{DateTime.Now:HH:mm:ss.fff} {level} {message}\n");
            }
            catch
            {
                // Ignore logging failures in the harness.
            }
        }
    }
}

sealed class TestWaveProvider : IWaveProvider
{
    private readonly byte[] _data;
    private int _position;

    public TestWaveProvider(WaveFormat format, byte[] data)
    {
        WaveFormat = format;
        _data = data;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(byte[] buffer, int offset, int count)
    {
        int n = Math.Min(count, _data.Length - _position);
        if (n <= 0) return 0;
        Buffer.BlockCopy(_data, _position, buffer, offset, n);
        _position += n;
        return n;
    }
}
