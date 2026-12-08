using System.Diagnostics;
using System.IO;
using System.Text;
using ClassIsland.AISmartClass.Services.Telemetry;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Enums;
using SoundFlow.Exceptions;
using SoundFlow.Structs;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Cross-platform miniaudio input, opened only after an explicit record action.</summary>
public sealed class SoundFlowAssistantRecorder : IAssistantRecorder
{
    public const int SampleRate = 16000;
    public const int MaximumSeconds = 60;

    public async Task<RecordedAudio> RecordAsync(Action<RecordingMeter> onMeter, Task stop, CancellationToken ct)
    {
        try
        {
            return await RecordDeviceAsync(onMeter, stop, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is BackendException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            TelemetryService.Current?.ReportError(ex, "岛上助手录音");
            throw;
        }
    }

    private static async Task<RecordedAudio> RecordDeviceAsync(Action<RecordingMeter> onMeter, Task stop, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var samples = new short[SampleRate * MaximumSeconds];
        var gate = new object();
        var count = 0;
        var peak = 0.0;
        using var engine = new MiniAudioEngine();
        using var device = engine.InitializeCaptureDevice(null, new AudioFormat
        {
            Format = SampleFormat.F32, Channels = 1, SampleRate = SampleRate
        });
        void Capture(Span<float> buffer, Capability capability)
        {
            lock (gate)
            {
                peak = 0;
                foreach (var sample in buffer)
                {
                    if (count == samples.Length) break;
                    var value = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0;
                    samples[count++] = (short)(value * short.MaxValue);
                    peak = Math.Max(peak, Math.Abs(value));
                }
            }
        }
        device.OnAudioProcessed += Capture;
        try
        {
            device.Start();
            onMeter(new(0, 0)); // Never report recording before opening the real device succeeds.
            var clock = Stopwatch.StartNew();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (stop.IsCompleted) break;
                await Task.WhenAny(stop, Task.Delay(100, ct)).ConfigureAwait(false);
                RecordingMeter meter;
                lock (gate) meter = new(clock.Elapsed.TotalSeconds, peak);
                onMeter(meter);
                if (meter.Seconds >= MaximumSeconds) break;
                if (!device.IsRunning) throw new InvalidOperationException("麦克风已断开，请重新录音。");
            }
        }
        finally
        {
            try { device.Stop(); }
            finally { device.OnAudioProcessed -= Capture; }
        }
        ct.ThrowIfCancellationRequested();
        lock (gate) return new(EncodeWave(samples.AsSpan(0, count)), count / (double)SampleRate);
    }

    internal static byte[] EncodeWave(ReadOnlySpan<short> samples)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + samples.Length * 2);
        writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16);
        writer.Write((short)1); writer.Write((short)1);
        writer.Write(SampleRate); writer.Write(SampleRate * 2);
        writer.Write((short)2); writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples.Length * 2);
        foreach (var sample in samples) writer.Write(sample);
        return stream.ToArray();
    }
}
