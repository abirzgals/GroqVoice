using System.Diagnostics;
using System.Runtime.InteropServices;
using SherpaOnnx;

namespace GroqVoice;

/// <summary>
/// On-device recognition with NVIDIA Parakeet TDT v3 (sherpa-onnx / ONNX Runtime,
/// CPU). Offline, no API key, 25 languages including Russian and English mixed
/// inside one phrase — measured here at ~0.35 s for 4.4 s of speech.
///
/// Loading the model costs ~2.4 s and ~700 MB of RAM, so it is loaded once and kept
/// warm; <see cref="Config.LocalUnloadAfterMinutes"/> drops it again after an idle
/// stretch for people who would rather have the memory back.
/// </summary>
public sealed class LocalStt : IDisposable
{
    private readonly object _gate = new();
    private OfflineRecognizer? _rec;
    private System.Threading.Timer? _unloadTimer;
    private double _unloadAfterMinutes;

    /// <summary>Set once at startup and whenever the setting changes.</summary>
    public void SetUnloadAfterMinutes(double minutes)
    {
        _unloadAfterMinutes = minutes;
        if (minutes <= 0) { _unloadTimer?.Dispose(); _unloadTimer = null; }
    }

    public bool IsModelInstalled => ModelDownload.IsInstalled;
    public bool IsLoaded { get { lock (_gate) return _rec != null; } }

    /// <summary>Loads the model if it isn't loaded yet. Blocking; call off the UI thread.</summary>
    public void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_rec != null) return;
            if (!ModelDownload.IsInstalled)
                throw new InvalidOperationException(
                    "local model is not downloaded — pick \"Download model…\" in the tray menu");

            EnsureNativeRuntime();

            var sw = Stopwatch.StartNew();
            var cfg = new OfflineRecognizerConfig();
            cfg.ModelConfig.Transducer.Encoder = ModelDownload.PathOf("encoder.int8.onnx");
            cfg.ModelConfig.Transducer.Decoder = ModelDownload.PathOf("decoder.int8.onnx");
            cfg.ModelConfig.Transducer.Joiner = ModelDownload.PathOf("joiner.int8.onnx");
            cfg.ModelConfig.Tokens = ModelDownload.PathOf("tokens.txt");
            cfg.ModelConfig.ModelType = "nemo_transducer";
            // Past four threads the encoder gains nothing and starts competing
            // with whatever the user is actually doing.
            cfg.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
            cfg.ModelConfig.Debug = 0;
            cfg.DecodingMethod = "greedy_search";

            _rec = new OfflineRecognizer(cfg);
            Log.Info($"local STT: Parakeet v3 loaded in {sw.ElapsedMilliseconds} ms " +
                     $"({cfg.ModelConfig.NumThreads} threads)");
        }
    }

    /// <summary>
    /// Checks that the native sherpa-onnx runtime can be loaded before any
    /// <see cref="OfflineRecognizer"/> is constructed. If the DLL is missing the
    /// constructor throws, but the half-built object is still finalized later and its
    /// finalizer calls into the same missing DLL — an exception on the finalizer
    /// thread that kills the whole process. Failing here keeps it an ordinary error.
    /// </summary>
    private static void EnsureNativeRuntime()
    {
        const string Lib = "sherpa-onnx-c-api";
        if (!System.Runtime.InteropServices.NativeLibrary.TryLoad(
                Lib, typeof(OfflineRecognizer).Assembly, null, out _))
            throw new InvalidOperationException(
                $"local recognition unavailable: {Lib}.dll (or onnxruntime.dll) is missing next to " +
                $"{Path.GetFileName(Environment.ProcessPath)} — reinstall GroqVoice");
    }

    /// <summary>Loads the model in the background so the first dictation isn't slow.</summary>
    public void WarmUpInBackground()
    {
        if (IsLoaded || !ModelDownload.IsInstalled) return;
        Task.Run(() =>
        {
            try { EnsureLoaded(); }
            catch (Exception ex) { Log.Warn($"local STT warm-up failed: {ex.Message}"); }
        });
    }

    private const int SampleRate = 16000;

    /// <summary>
    /// The longest stretch the recognizer is ever handed at once. ONNX Runtime keeps
    /// all the working memory it has ever needed and never gives it back, and the
    /// encoder's attention grows with the square of the input. Measured on this
    /// model: after 30 s of audio the process sits at ~1 GB, after 4 minutes at
    /// ~3.9 GB, and 8 minutes fails outright having taken 8.2 GB that stay taken —
    /// which is how one 30-minute take left on by accident grew the tray app to
    /// 35 GB of commit. Longer audio is recognized piece by piece instead, so the
    /// memory is bounded by this, not by the longest take of the app's lifetime.
    /// </summary>
    private const int MaxPieceSeconds = 30;

    /// <summary>How far back from a piece's limit to look for a pause to cut at.</summary>
    private const int CutSearchSeconds = 8;

    /// <summary>
    /// Transcribes a 16 kHz mono 16-bit WAV as produced by <see cref="Recorder"/>.
    /// A fixed language would only filter tokens by script, which is exactly wrong
    /// for mixed Russian/English speech, so the language setting is not applied here.
    /// </summary>
    public string Transcribe(byte[] wav, CancellationToken ct = default)
    {
        EnsureLoaded();
        ct.ThrowIfCancellationRequested();

        const int HeaderBytes = 44;
        int total = Math.Max(0, (wav.Length - HeaderBytes) / 2);
        var pcm = MemoryMarshal.Cast<byte, short>(wav.AsSpan(HeaderBytes, total * 2));

        var sw = Stopwatch.StartNew();
        var parts = new List<string>();
        int pieces = 0;
        for (int start = 0; start < total; pieces++)
        {
            ct.ThrowIfCancellationRequested();
            int end = CutPoint(pcm, start);
            var text = Recognize(pcm[start..end]);
            if (text.Length > 0) parts.Add(text);
            start = end;
        }
        Log.Info($"local STT: {total / (double)SampleRate:0.00}s of audio in {sw.ElapsedMilliseconds} ms" +
                 (pieces > 1 ? $" ({pieces} pieces)" : ""));

        ScheduleUnload();
        return string.Join(" ", parts);
    }

    /// <summary>Recognizes one piece of at most <see cref="MaxPieceSeconds"/>.</summary>
    private string Recognize(ReadOnlySpan<short> pcm)
    {
        var samples = new float[pcm.Length];
        for (int i = 0; i < pcm.Length; i++) samples[i] = pcm[i] / 32768f;

        lock (_gate)
        {
            var rec = _rec ?? throw new InvalidOperationException("recognizer unloaded mid-flight");
            using var stream = rec.CreateStream();
            stream.AcceptWaveform(SampleRate, samples);
            rec.Decode(stream);
            return (stream.Result.Text ?? "").Trim();
        }
    }

    /// <summary>
    /// Where the piece starting at <paramref name="start"/> ends: the end of the
    /// audio when it fits, otherwise the middle of the quietest 100 ms in the last
    /// few seconds before the limit — a pause between phrases, not the middle of a word.
    /// </summary>
    private static int CutPoint(ReadOnlySpan<short> pcm, int start)
    {
        int limit = start + MaxPieceSeconds * SampleRate;
        if (limit >= pcm.Length) return pcm.Length;

        const int Window = SampleRate / 10;
        int best = limit;
        long quietest = long.MaxValue;
        for (int w = limit - CutSearchSeconds * SampleRate; w + Window <= limit; w += Window / 2)
        {
            long energy = 0;
            foreach (var s in pcm.Slice(w, Window)) energy += s * s;
            if (energy < quietest) { quietest = energy; best = w + Window / 2; }
        }
        return best;
    }

    private void ScheduleUnload()
    {
        if (_unloadAfterMinutes <= 0) return;
        var due = TimeSpan.FromMinutes(_unloadAfterMinutes);
        if (_unloadTimer == null)
            _unloadTimer = new System.Threading.Timer(_ => Unload(), null, due, Timeout.InfiniteTimeSpan);
        else
            _unloadTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    public void Unload()
    {
        lock (_gate)
        {
            if (_rec == null) return;
            _rec.Dispose();
            _rec = null;
            Log.Info("local STT: model unloaded (idle)");
        }
        GC.Collect();
    }

    public void Dispose()
    {
        _unloadTimer?.Dispose();
        _unloadTimer = null;
        Unload();
    }
}
