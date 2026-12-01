using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace GroqVoice;

/// <summary>
/// WASAPI shared-mode capture. The device is shared with other apps —
/// nothing is held open between recordings, and even during a recording the
/// mic is not exclusive (Discord, Zoom, OBS, etc. can all read the same stream
/// in parallel). Each capture packet is turned into 16 kHz mono int16 as it
/// arrives, so a take only ever holds the audio the engines will be sent — a
/// twelfth of the 48 kHz stereo float most devices deliver — and it stops growing
/// once it reaches the length limit given to <see cref="Start"/>.
/// </summary>
public sealed class Recorder : IDisposable
{
    private readonly object _gate = new();   // capture thread vs Stop()
    private WasapiCapture? _capture;
    private MMDevice? _device;
    private MMDeviceEnumerator? _enumerator;
    private To16kMono? _take;
    private WaveFormat? _nativeFormat;
    private int _peakAbs;
    private int _limitRaised;
    private bool _running;

    /// <summary>
    /// Raised once, on the capture thread, when the take reaches its length limit.
    /// Audio after that point is dropped; the caller is expected to end the take.
    /// </summary>
    public event Action? LimitReached;

    public bool IsRecording => _running;

    /// <summary>True while the current take is full — tells a late <see cref="LimitReached"/> from a fresh take.</summary>
    public bool AtLimit { get { lock (_gate) return _take?.Full == true; } }
    /// <summary>Peak absolute amplitude scaled to 0..32768, computed in native format.</summary>
    public int LastPeakAbs => _peakAbs;

    /// <summary>Logs the available capture devices and which one would be picked given the name filter.</summary>
    public static void LogDevices(string? nameContains)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            var devs = en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            Log.Info($"WASAPI capture devices: count={devs.Count}");
            for (int i = 0; i < devs.Count; i++)
            {
                var d = devs[i];
                Log.Info($"  [{i}] {d.FriendlyName}");
            }
            try
            {
                var def = en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                Log.Info($"  default (communications): {def.FriendlyName}");
            }
            catch { }
            if (!string.IsNullOrWhiteSpace(nameContains))
                Log.Info($"  filter: FriendlyName contains \"{nameContains}\"");
        }
        catch (Exception ex) { Log.Warn($"WASAPI device enum failed: {ex.Message}"); }
    }

    /// <summary>Returns FriendlyNames of all active capture endpoints.</summary>
    public static List<string> ListDeviceNames()
    {
        var names = new List<string>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                names.Add(d.FriendlyName);
        }
        catch (Exception ex) { Log.Warn($"WASAPI list failed: {ex.Message}"); }
        return names;
    }

    /// <summary>
    /// Opens the matching (or default communications) device and starts shared-mode
    /// capture. At most <paramref name="maxDuration"/> of audio is kept.
    /// </summary>
    public void Start(string? nameContains, TimeSpan maxDuration)
    {
        if (_running) return;
        _peakAbs = 0;
        _limitRaised = 0;
        _enumerator = new MMDeviceEnumerator();
        _device = ResolveDevice(_enumerator, nameContains);
        // WasapiCapture defaults to shared mode — what we want.
        _capture = new WasapiCapture(_device, useEventSync: false, audioBufferMillisecondsLength: 100);
        _nativeFormat = _capture.WaveFormat;
        lock (_gate) _take = new To16kMono(_nativeFormat, maxDuration);
        Log.Info($"WASAPI start: {_device.FriendlyName} | {_nativeFormat.SampleRate} Hz, {_nativeFormat.Channels} ch, {_nativeFormat.Encoding}, {_nativeFormat.BitsPerSample}-bit");
        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null) Log.Error("WASAPI stopped with error", e.Exception);
        };
        _capture.StartRecording();
        _running = true;
    }

    private static MMDevice ResolveDevice(MMDeviceEnumerator en, string? nameContains)
    {
        if (!string.IsNullOrWhiteSpace(nameContains))
        {
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                if (d.FriendlyName.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                    return d;
            }
            Log.Warn($"no capture device matched \"{nameContains}\" — falling back to default");
        }
        return en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        bool full;
        lock (_gate)
        {
            var take = _take;
            if (take == null || take.Full) return;   // after Stop(), or past the limit
            UpdatePeak(e.Buffer, e.BytesRecorded);
            take.Add(e.Buffer, e.BytesRecorded);
            full = take.Full;
        }
        if (full && Interlocked.Exchange(ref _limitRaised, 1) == 0)
        {
            try { LimitReached?.Invoke(); }
            catch (Exception ex) { Log.Error("recording limit handler failed", ex); }
        }
    }

    private void UpdatePeak(byte[] buf, int bytes)
    {
        var f = _nativeFormat;
        if (f == null) return;

        if (f.Encoding == WaveFormatEncoding.IeeeFloat && f.BitsPerSample == 32)
        {
            int n = bytes / 4;
            for (int i = 0; i < n; i++)
            {
                float s = BitConverter.ToSingle(buf, i * 4);
                int abs = (int)(MathF.Abs(s) * 32768);
                if (abs > 32768) abs = 32768;
                if (abs > _peakAbs) _peakAbs = abs;
            }
        }
        else if (f.Encoding == WaveFormatEncoding.Pcm && f.BitsPerSample == 16)
        {
            for (int i = 0; i + 1 < bytes; i += 2)
            {
                short s = (short)(buf[i] | (buf[i + 1] << 8));
                int abs = s == short.MinValue ? 32768 : Math.Abs(s);
                if (abs > _peakAbs) _peakAbs = abs;
            }
        }
        // 24-bit / other formats: peak is left at 0 — minor inconvenience, not a blocker.
    }

    /// <summary>Returns a 16 kHz / 16-bit / mono WAV (RIFF) of the captured audio, or null if too short.</summary>
    public byte[]? Stop()
    {
        if (!_running) return null;
        _running = false;
        try { _capture?.StopRecording(); } catch { }
        _capture?.Dispose(); _capture = null;
        _device?.Dispose(); _device = null;
        _enumerator?.Dispose(); _enumerator = null;

        To16kMono? take;
        lock (_gate) { take = _take; _take = null; }
        _nativeFormat = null;
        if (take == null) return null;

        // ≥ 250 ms of audio
        if (take.Bytes < take.Format.AverageBytesPerSecond / 4) return null;
        return take.ToWav();
    }

    public void Dispose()
    {
        try { _capture?.StopRecording(); } catch { }
        _capture?.Dispose();
        _device?.Dispose();
        _enumerator?.Dispose();
        lock (_gate) _take = null;
    }
}

/// <summary>
/// Converts capture packets from the device's mix format to 16 kHz mono int16 as
/// they arrive — the NAudio chain the whole take used to go through on Stop, now
/// fed one packet at a time — and keeps only the converted audio, up to a limit.
/// </summary>
internal sealed class To16kMono
{
    private readonly BufferedWaveProvider _in;
    private readonly IWaveProvider _out;
    private readonly MemoryStream _pcm = new();
    private readonly byte[] _chunk = new byte[16 * 1024];
    private readonly long _maxBytes;

    public To16kMono(WaveFormat native, TimeSpan maxDuration)
    {
        // Holds one packet at a time: every Add drains it straight away. ReadFully
        // must be off, or an empty buffer reads as an endless stream of silence.
        _in = new BufferedWaveProvider(native) { ReadFully = false, DiscardOnBufferOverflow = true };
        ISampleProvider sp = _in.ToSampleProvider();
        if (native.Channels > 1) sp = sp.ToMono();
        if (sp.WaveFormat.SampleRate != 16000)
            sp = new WdlResamplingSampleProvider(sp, 16000);
        _out = new SampleToWaveProvider16(sp);

        long max = (long)(maxDuration.TotalSeconds * _out.WaveFormat.AverageBytesPerSecond);
        _maxBytes = Math.Clamp(max, 0, int.MaxValue / 2) & ~1L;   // whole samples
    }

    public WaveFormat Format => _out.WaveFormat;
    public long Bytes => _pcm.Length;
    public bool Full => _pcm.Length >= _maxBytes;

    /// <summary>Converts one capture packet; whatever lies past the limit is dropped.</summary>
    public void Add(byte[] buffer, int count)
    {
        _in.AddSamples(buffer, 0, count);
        int n;
        while ((n = _out.Read(_chunk, 0, _chunk.Length)) > 0)
        {
            int room = (int)Math.Min(n, _maxBytes - _pcm.Length);
            if (room > 0) _pcm.Write(_chunk, 0, room);
        }
    }

    public byte[] ToWav()
    {
        var fmt = Format;
        int len = (int)_pcm.Length;
        var wav = new byte[44 + len];
        using (var bw = new BinaryWriter(new MemoryStream(wav), System.Text.Encoding.ASCII))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            bw.Write(36 + len);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
            bw.Write(16);
            bw.Write((short)1);                // PCM
            bw.Write((short)fmt.Channels);
            bw.Write(fmt.SampleRate);
            bw.Write(fmt.AverageBytesPerSecond);
            bw.Write((short)fmt.BlockAlign);
            bw.Write((short)fmt.BitsPerSample);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            bw.Write(len);
        }
        Buffer.BlockCopy(_pcm.GetBuffer(), 0, wav, 44, len);
        return wav;
    }
}
