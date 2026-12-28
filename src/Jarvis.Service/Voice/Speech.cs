using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Core;
using Jarvis.Core.Store;
using Jarvis.Service;
using SherpaOnnx;

namespace Jarvis.Voice;

static class Where
{
    public static string Audio(string f) => Near(Path.Combine("audio", f));
    /// <summary>The small models come with the program. A copy in the models folder is used first.</summary>
    static string Near(string f)
    {
        var own = Path.Combine(Paths.Models, f);
        if (File.Exists(own)) return own;
        var with = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "models", f));
        if (File.Exists(with)) return with;
        var root = RepoFile("models", f);
        return root != null && File.Exists(root) ? root : own;
    }
    public static string Kws(string f) => Near(Path.Combine("audio", "sherpa-onnx-kws-zipformer-gigaspeech-3.3M-2024-01-01", f));
    public static string Kokoro(string f) => Path.Combine(Paths.Models, "audio", "kokoro-multi-lang-v1_0", f);

    public static string? RepoFile(params string[] parts)
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var candidate = Path.Combine([d.FullName, .. parts]);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

/// <summary>
/// Persistent Python helper for Edge-TTS (free neural voices), Faster-Whisper ASR, and OpenWakeWord ("Hey/Hello Jarvis").
/// Runs inside the core Windows job object and shuts down automatically if JARVIS exits.
/// </summary>
public sealed class VoiceBridge : IDisposable
{
    readonly Lock _gate = new();
    readonly SemaphoreSlim _startGate = new(1);
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    Process? _proc;
    StreamWriter? _stdin;
    bool _ready;
    bool _broken;
    long _id;

    static string? ScriptPath => Where.RepoFile("scripts", "voice_bridge.py");
    static string? PythonExe
    {
        get
        {
            foreach (var name in new[] { "python", "py" })
            {
                try
                {
                    using var p = Process.Start(new ProcessStartInfo(name, "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
                    if (p != null && p.WaitForExit(1500) && p.ExitCode == 0) return name;
                }
                catch { }
            }
            return null;
        }
    }

    static readonly Lazy<string?> CachedPython = new(() => PythonExe);
    public bool Available => !_broken && ScriptPath != null && CachedPython.Value != null;

    async Task EnsureStarted(CancellationToken c)
    {
        if (_ready && _proc is { HasExited: false }) return;
        await _startGate.WaitAsync(c);
        try
        {
            if (_ready && _proc is { HasExited: false }) return;
            var script = ScriptPath ?? throw new InvalidOperationException("voice_bridge.py not found.");
            var py = CachedPython.Value ?? throw new InvalidOperationException("Python is not installed.");
            Stop();

            var psi = new ProcessStartInfo(py)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(Path.GetDirectoryName(script)!)!,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(script);
            _proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start voice bridge.");
            Leash.Hold(_proc);
            _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            _proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log.Info("voice-bridge: " + e.Data); };
            _proc.BeginErrorReadLine();

            var init = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    var reader = _proc.StandardOutput;
                    while (await reader.ReadLineAsync() is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        JsonElement doc;
                        try { doc = Json.Read<JsonElement>(line); } catch (JsonException) { continue; }
                        if (doc.Bool("ready") == true) { init.TrySetResult(); continue; }
                        if (doc.Str("id") is { } id && _pending.TryRemove(id, out var tcs))
                            tcs.TrySetResult(doc);
                    }
                }
                catch (Exception e) { Log.Error("voice-bridge read", e); }
                finally
                {
                    _ready = false;
                    init.TrySetException(new IOException("Voice bridge stopped."));
                    foreach (var kv in _pending.Keys)
                        if (_pending.TryRemove(kv, out var tcs)) tcs.TrySetCanceled();
                }
            });

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c);
            timeout.CancelAfter(15000);
            await init.Task.WaitAsync(timeout.Token);
            _ready = true;
        }
        catch (Exception e)
        {
            if (e is InvalidOperationException) _broken = true;
            throw;
        }
        finally { _startGate.Release(); }
    }

    async Task<JsonElement> Call(object payload, int timeoutMs, CancellationToken c)
    {
        await EnsureStarted(c);
        var id = Interlocked.Increment(ref _id).ToString();
        var node = JsonSerializer.SerializeToNode(payload, Json.Options)!.AsObject();
        node["id"] = id;
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        try
        {
            lock (_gate)
            {
                if (_stdin == null || _proc is not { HasExited: false }) throw new IOException("Voice bridge not running.");
                _stdin.WriteLine(node.ToJsonString());
            }
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(c);
            linked.CancelAfter(timeoutMs);
            return await tcs.Task.WaitAsync(linked.Token);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public async Task<float[]> Tts(string text, string voice, string rate, CancellationToken c)
    {
        var r = await Call(new { op = "tts", text, voice, rate }, 25000, c);
        if (r.Bool("ok") != true) throw new InvalidOperationException(r.Str("error") ?? "Edge TTS failed.");
        var b64 = r.Str("pcm_b64") ?? "";
        if (b64.Length == 0) return [];
        var bytes = Convert.FromBase64String(b64);
        var f = new float[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, f, 0, bytes.Length);
        return f;
    }

    public async Task<(string Text, string Lang, List<Jarvis.Service.Line> Segments)> Asr(float[] pcm16k, string lang, string prompt, CancellationToken c)
    {
        var raw = new byte[pcm16k.Length * 4];
        Buffer.BlockCopy(pcm16k, 0, raw, 0, raw.Length);
        var r = await Call(new { op = "asr", pcm_b64 = Convert.ToBase64String(raw), lang, prompt }, 30000, c);
        if (r.Bool("ok") != true) throw new InvalidOperationException(r.Str("error") ?? "ASR failed.");
        var segs = new List<Jarvis.Service.Line>();
        if (r.TryGetProperty("segments", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var s in arr.EnumerateArray())
                segs.Add(new(s.Num("start") ?? 0, s.Num("end") ?? 0, s.Str("text") ?? ""));
        return (r.Str("text") ?? "", r.Str("lang") ?? "en", segs);
    }

    public async Task<(bool Woken, bool Available)> WakeCheck(float[] pcm16k, float threshold, CancellationToken c)
    {
        var raw = new byte[pcm16k.Length * 4];
        Buffer.BlockCopy(pcm16k, 0, raw, 0, raw.Length);
        var r = await Call(new { op = "wake", pcm_b64 = Convert.ToBase64String(raw), threshold }, 4000, c);
        return (r.Bool("woken") == true, r.Bool("available") != false);
    }

    public Task Warm(CancellationToken c = default) => Available ? Call(new { op = "warm" }, 30000, c) : Task.CompletedTask;
    public Task ResetWake(CancellationToken c = default) => Available && _ready ? Call(new { op = "wake", reset = true }, 2000, c) : Task.CompletedTask;

    void Stop()
    {
        _ready = false;
        var p = _proc; _proc = null;
        try { _stdin?.Dispose(); } catch { }
        _stdin = null;
        if (p is { HasExited: false }) { try { p.Kill(true); p.WaitForExit(1500); } catch { } }
        p?.Dispose();
    }

    public void Dispose() => Stop();
}

/// <summary>Cleans, finds and cuts out speech. Runs on one thread, on 32 ms frames. Falls back to adaptive energy VAD if Silero ONNX isn't present.</summary>
public sealed class Ears : IDisposable
{
    readonly VoiceActivityDetector? _vad;
    readonly OnlineSpeechDenoiser? _clean;
    KeywordSpotter? _spot;
    OnlineStream? _wake;
    bool _was;
    readonly List<float> _keep = [];
    int _hot, _quiet;
    readonly float _pause;
    readonly List<float> _past = [];
    int _from = -1;
    float _noiseFloor = 0.004f;
    int _speechHold;

    /// <summary>Started: speech is certain. Paused: a short gap, worth starting recognition on. Resumed: the gap wasn't the end. Finished: the turn is over.</summary>
    public event Action? Started; public event Action<float[]>? Paused; public event Action? Resumed; public event Action<float[]>? Finished; public event Action? Woken; public bool Wake { get; private set; }

    /// <param name="pause">Silence that ends a turn. Shorter feels quicker but cuts people off.</param>
    public Ears(bool denoise, float pause = .55f)
    {
        _pause = pause;
        var vadModel = Where.Audio("silero_vad.onnx");
        if (File.Exists(vadModel))
        {
            try
            {
                var v = new VadModelConfig { SampleRate = Mic.Rate, NumThreads = 1 };
                v.SileroVad.Model = vadModel;
                v.SileroVad.Threshold = .45f;
                v.SileroVad.MinSilenceDuration = .22f;
                v.SileroVad.MinSpeechDuration = .08f;
                v.SileroVad.MaxSpeechDuration = 25;
                v.SileroVad.WindowSize = Mic.Frame;
                _vad = new(v, 40);
            }
            catch (Exception e) { Log.Error("silero vad", e); _vad = null; }
        }
        var dnModel = Where.Audio("gtcrn_simple.onnx");
        if (denoise && File.Exists(dnModel))
        {
            try { var d = new OnlineSpeechDenoiserConfig(); d.Model.Gtcrn.Model = dnModel; d.Model.NumThreads = 1; _clean = new(d); }
            catch (Exception e) { Log.Error("gtcrn", e); _clean = null; }
        }
    }

    /// <summary>How readily the name is heard: tuned to avoid phantom ambient wakes while catching "Hello Jarvis" / "Hey Jarvis" / "Jarvis".</summary>
    public static float Boost = 1.6f, Sure = .22f;

    public void EnableWake(bool on)
    {
        Wake = on;
        if (!on || _spot != null) return;
        var encoder = Where.Kws("encoder-epoch-12-avg-2-chunk-16-left-64.int8.onnx");
        if (!File.Exists(encoder) || !File.Exists(Where.Kws("tokens.txt"))) return;

        var c = new KeywordSpotterConfig { MaxActivePaths = 4, KeywordsScore = Boost, KeywordsThreshold = Sure };
        c.FeatConfig.SampleRate = Mic.Rate; c.FeatConfig.FeatureDim = 80;
        c.ModelConfig.Transducer.Encoder = encoder;
        c.ModelConfig.Transducer.Decoder = Where.Kws("decoder-epoch-12-avg-2-chunk-16-left-64.onnx");
        c.ModelConfig.Transducer.Joiner = Where.Kws("joiner-epoch-12-avg-2-chunk-16-left-64.int8.onnx");
        c.ModelConfig.Tokens = Where.Kws("tokens.txt");
        c.ModelConfig.NumThreads = 1;
        var file = Path.Combine(Path.GetTempPath(), $"jarvis-names-{Guid.NewGuid():n}.txt");
        File.WriteAllText(file, Names(), new UTF8Encoding(false));
        c.KeywordsFile = file;
        try { _spot = new(c); _wake = _spot.CreateStream(); }
        catch (Exception e) { Log.Error("sherpa kws", e); }
        finally { try { File.Delete(file); } catch (IOException) { } }
    }

    /// <summary>Spellings of the name in the spotter's own word pieces, covering "Hello Jarvis", "Hey Jarvis", and "Jarvis".</summary>
    static string Names()
    {
        var known = File.ReadLines(Where.Kws("tokens.txt")).Select(l => l.Split(' ')[0]).ToHashSet();
        string[] say =
        [
            "▁JA V AS", "▁JA R VI S", "▁JA R V IS", "▁JA R V I S", "▁JA V AS T", "▁JA D A VI CE", "▁JE DI VI S", "▁JU D A VI CE",
            "▁HE Y ▁JA V AS", "▁HE Y ▁JA R VI S", "▁HE L LO ▁JA R VI S", "▁HE L LO ▁JA V AS", "▁H E L L O ▁J A R V I S", "▁PA Y ▁JA R VI S",
        ];
        return string.Join('\n', say.Where(s => s.Split(' ').All(known.Contains)).Select(s => s + " @JARVIS"));
    }

    bool DetectSpeechFallback(float[] frame)
    {
        double sum = 0;
        for (int i = 0; i < frame.Length; i++) sum += frame[i] * frame[i];
        var rms = (float)Math.Sqrt(sum / frame.Length);
        if (rms < _noiseFloor * 2.2f) _noiseFloor = _noiseFloor * 0.97f + rms * 0.03f;
        _noiseFloor = Math.Clamp(_noiseFloor, 0.002f, 0.03f);
        var thresh = Math.Max(0.014f, _noiseFloor * 3.1f);
        if (rms > thresh) { _speechHold = 7; return true; }
        if (_speechHold > 0) { _speechHold--; return true; }
        return false;
    }

    public void Hear(float[] frame)
    {
        if (_clean != null)
        {
            _keep.AddRange(_clean.Run(frame, Mic.Rate).Samples ?? []);
            if (_keep.Count < Mic.Frame) return;
            frame = [.. _keep.Take(Mic.Frame)];
            _keep.RemoveRange(0, Mic.Frame);
        }
        if (Wake && _spot != null && _wake != null)
        {
            _wake.AcceptWaveform(Mic.Rate, frame);
            while (_spot.IsReady(_wake))
            {
                _spot.Decode(_wake);
                if (_spot.GetResult(_wake).Keyword.Length > 0) { _spot.Reset(_wake); Woken?.Invoke(); }
            }
        }
        bool now;
        if (_vad != null)
        {
            _vad.AcceptWaveform(frame);
            while (!_vad.IsEmpty()) _vad.Pop();
            now = _vad.IsSpeechDetected();
        }
        else now = DetectSpeechFallback(frame);

        _past.AddRange(frame);
        if (now && !_was) { if (_from < 0) _from = Math.Max(0, _past.Count - Mic.Rate * 55 / 100); else if (_quiet > 0) Resumed?.Invoke(); _quiet = 0; }
        _hot = now ? _hot + 1 : 0; if (_hot == 1) Started?.Invoke();
        if (!now && _was) { _quiet = Mic.Rate * 22 / 100; Paused?.Invoke(Cut()); } else if (!now && _from >= 0) _quiet += frame.Length;
        if (_from >= 0 && (!now && _quiet >= _pause * Mic.Rate || _past.Count - _from > Mic.Rate * 28)) { var s = Cut(); _from = -1; _quiet = 0; _past.Clear(); Finished?.Invoke(s); }
        if (_from < 0 && _past.Count > Mic.Rate * 2) _past.RemoveRange(0, _past.Count - Mic.Rate);
        _was = now;
    }

    float[] Cut() => [.. _past.Skip(_from).SkipLast(Math.Max(0, _quiet - Mic.Rate * 15 / 100))];
    public void Reset() { _vad?.Reset(); _hot = _quiet = _speechHold = 0; _was = false; _from = -1; _keep.Clear(); _past.Clear(); }
    public bool Hearing => _was;
    public void Dispose() { _vad?.Dispose(); _clean?.Dispose(); _wake?.Dispose(); _spot?.Dispose(); }
}

public sealed record Heard(string Text, string Lang, double Ms);

/// <summary>Speech recognition: whisper-server.exe (GPU), Python faster-whisper bridge (CPU/GPU), or Groq/OpenAI Whisper cloud fallback.</summary>
public sealed class Whisper(Settings settings, VoiceBridge? bridge = null, Secrets? secrets = null) : IDisposable
{
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    readonly SemaphoreSlim _gate = new(1);
    Process? _p;
    int _port;
    long _used;

    static string Exe => Path.Combine(Paths.Models, "bin", "whisper", "Release", "whisper-server.exe");
    static string Model => Path.Combine(Paths.Models, "asr", "ggml-large-v3-turbo-q5_0.bin");
    public static bool Installed => File.Exists(Exe) && File.Exists(Model);
    public bool Available => Installed || bridge?.Available == true || HasCloudAsr();
    public bool Speculative => Installed;
    public bool Running => _p is { HasExited: false } || bridge?.Available == true;
    string Hint => "JARVIS, Hello Jarvis, Hey Jarvis, YouTube, Edge, Ludo, GitHub, OBS, Blender, script. " + settings.Get("voice.words", "");

    bool HasCloudAsr() => secrets != null && (secrets.Has("ai.groq") || secrets.Has("ai.openai"));

    public async Task Ready(CancellationToken c = default)
    {
        if (Installed)
        {
            await _gate.WaitAsync(c);
            try
            {
                _used = Environment.TickCount64; if (_p is { HasExited: false }) return;
                var l = new TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); _port = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop();
                var i = new ProcessStartInfo(Exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = Path.GetDirectoryName(Exe)! };
                foreach (var a in new[] { "-m", Model, "--host", "127.0.0.1", "--port", _port.ToString(), "-l", "auto", "-fa", "-t", "4" }) i.ArgumentList.Add(a);
                _p = Process.Start(i)!; Leash.Hold(_p); _p.ErrorDataReceived += (_, _) => { }; _p.OutputDataReceived += (_, _) => { }; _p.BeginErrorReadLine(); _p.BeginOutputReadLine();
                var w = Stopwatch.StartNew();
                while (w.Elapsed < TimeSpan.FromSeconds(120))
                {
                    if (_p.HasExited) throw new InvalidOperationException("The speech recogniser stopped while starting.");
                    try { (await _http.GetAsync($"http://127.0.0.1:{_port}/", c)).Dispose(); _ = await Once(new float[Mic.Rate], "en", c); Log.Info($"speech recogniser ready in {w.ElapsedMilliseconds} ms"); return; }
                    catch (HttpRequestException) { await Task.Delay(60, c); }
                }
                Stop(); throw new TimeoutException("The speech recogniser took too long to start.");
            }
            finally { _gate.Release(); }
        }
        if (bridge?.Available == true) { await bridge.Warm(c); return; }
        if (!HasCloudAsr()) throw new InvalidOperationException("No speech recogniser is available.");
    }

    public async Task<Heard> Read(float[] s, CancellationToken c = default)
    {
        var w = Stopwatch.StartNew();
        if (Installed)
        {
            await Ready(c);
            var (t, l) = await Once(s, "auto", c);
            if (l is not ("en" or "english" or "hi" or "hindi")) (t, l) = await Once(s, "hi", c);
            _used = Environment.TickCount64;
            return new(Tidy(t), l.StartsWith("hi") ? "hi" : "en", w.Elapsed.TotalMilliseconds);
        }
        if (bridge?.Available == true)
        {
            var (t, l, _) = await bridge.Asr(s, "auto", Hint, c);
            return new(Tidy(t), l.StartsWith("hi") ? "hi" : "en", w.Elapsed.TotalMilliseconds);
        }
        if (HasCloudAsr())
        {
            var (t, l) = await CloudAsr(s, c);
            return new(Tidy(t), l.StartsWith("hi") ? "hi" : "en", w.Elapsed.TotalMilliseconds);
        }
        throw new InvalidOperationException("No speech recogniser is available.");
    }

    async Task<(string Text, string Lang)> CloudAsr(float[] s, CancellationToken c)
    {
        var groq = secrets!.Has("ai.groq");
        var key = secrets.Get(groq ? "ai.groq" : "ai.openai")!;
        var url = groq ? "https://api.groq.com/openai/v1/audio/transcriptions" : "https://api.openai.com/v1/audio/transcriptions";
        var model = groq ? "whisper-large-v3-turbo" : "whisper-1";
        using var f = new MultipartFormDataContent();
        var b = new ByteArrayContent(Wav.Bytes(s, Mic.Rate));
        b.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        f.Add(b, "file", "audio.wav");
        f.Add(new StringContent(model), "model");
        f.Add(new StringContent("verbose_json"), "response_format");
        f.Add(new StringContent(Hint), "prompt");
        using var q = new HttpRequestMessage(HttpMethod.Post, url) { Content = f };
        q.Headers.Authorization = new("Bearer", key);
        using var r = await _http.SendAsync(q, c);
        r.EnsureSuccessStatusCode();
        var d = Json.Read<JsonElement>(await r.Content.ReadAsStringAsync(c));
        return (d.Str("text") ?? "", d.Str("language") ?? "en");
    }

    /// <summary>What was said and when, for subtitles.</summary>
    public async Task<List<Jarvis.Service.Line>> Timed(float[] s, CancellationToken c = default)
    {
        if (!Installed && bridge?.Available == true)
        {
            var (_, _, segs) = await bridge.Asr(s, "auto", Hint, c);
            return [.. segs.Select(x => x with { Text = Tidy(x.Text) }).Where(x => x.Text.Length > 0)];
        }
        await Ready(c);
        var d = await Send(s, "auto", c);
        var l = d.Str("detected_language") ?? d.Str("language") ?? "en";
        if (l is not ("en" or "english" or "hi" or "hindi")) d = await Send(s, "hi", c);
        _used = Environment.TickCount64;
        if (!d.TryGetProperty("segments", out var g)) return [];
        var made = new List<Jarvis.Service.Line>();
        foreach (var x in g.EnumerateArray())
        {
            var t = x.Str("text") ?? "";
            if (made.Count > 0 && t.Length > 0 && !char.IsWhiteSpace(t[0])) made[^1] = made[^1] with { To = x.Num("end") ?? made[^1].To, Text = made[^1].Text + t };
            else made.Add(new(x.Num("start") ?? 0, x.Num("end") ?? 0, t));
        }
        return [.. made.Select(x => x with { Text = Tidy(x.Text) }).Where(x => x.Text.Length > 0)];
    }

    async Task<(string, string)> Once(float[] s, string lang, CancellationToken c)
    {
        var d = await Send(s, lang, c);
        return (d.Str("text") ?? "", d.Str("detected_language") ?? d.Str("language") ?? (lang == "auto" ? "en" : lang));
    }

    async Task<JsonElement> Send(float[] s, string lang, CancellationToken c)
    {
        using var f = new MultipartFormDataContent();
        var b = new ByteArrayContent(Wav.Bytes(s, Mic.Rate));
        b.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        f.Add(b, "file", "a.wav");
        f.Add(new StringContent("verbose_json"), "response_format");
        f.Add(new StringContent(lang), "language");
        f.Add(new StringContent("0.0"), "temperature");
        f.Add(new StringContent(Hint), "prompt");
        using var r = await _http.PostAsync($"http://127.0.0.1:{_port}/inference", f, c);
        r.EnsureSuccessStatusCode();
        return Json.Read<JsonElement>(await r.Content.ReadAsStringAsync(c));
    }

    /// <summary>Drops the phrases Whisper invents from silence, and repairs the ways it spells Jarvis.</summary>
    public static string Tidy(string t)
    {
        t = Regex.Replace(t, @"\[[^\]]*\]|\([^)]*\)|♪", "").ReplaceLineEndings(" ");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        if (Regex.IsMatch(t, @"^(thank you( for watching| very much)?|thanks for watching|bye|you|\.+|please subscribe.*|subtitles by.*|धन्यवाद|सब्सक्राइब.*)[.! ।]*$", RegexOptions.IgnoreCase)) return "";
        t = Regex.Replace(t, @"\b(j[aeu]r?[vw][iae]s|jarviz|jarvish|jarvas|javis)\b|जार?्?विस|जार्विस|जारविस|जाविस|जर्विस", "Jarvis", RegexOptions.IgnoreCase);
        return Regex.Replace(t, @"\b(it+[aā]+[ck]?h?[iey]+|etachi|hitachi|a?tachi|ittaki|itatchi)\b|इटाची|इताची|इट्टाची|ईटाची", "JARVIS", RegexOptions.IgnoreCase);
    }

    public void Trim(TimeSpan idle) { if (_p is { HasExited: false } && Environment.TickCount64 - _used > idle.TotalMilliseconds) Stop(); }
    public void Stop() { var p = _p; _p = null; if (p is { HasExited: false }) { p.Kill(); p.WaitForExit(3000); } p?.Dispose(); }
    public void Dispose() { Stop(); _http.Dispose(); }
}

public static class Wav
{
    public static byte[] Bytes(float[] s, int rate)
    {
        var m = new MemoryStream(44 + s.Length * 2); using var b = new BinaryWriter(m); b.Write("RIFF"u8); b.Write(36 + s.Length * 2); b.Write("WAVEfmt "u8); b.Write(16); b.Write((short)1); b.Write((short)1); b.Write(rate); b.Write(rate * 2); b.Write((short)2); b.Write((short)16); b.Write("data"u8); b.Write(s.Length * 2); foreach (var x in s) b.Write((short)(Math.Clamp(x, -1, 1) * 32767)); b.Flush(); return m.ToArray();
    }
    public static (float[] S, int Rate) Read(string f)
    {
        var d = File.ReadAllBytes(f); int i = 12, rate = 0, ch = 1; while (i + 8 <= d.Length) { var id = Encoding.ASCII.GetString(d, i, 4); var n = BitConverter.ToInt32(d, i + 4); if (id == "fmt ") { ch = BitConverter.ToInt16(d, i + 10); rate = BitConverter.ToInt32(d, i + 12); } if (id == "data") { n = Math.Min(n, d.Length - i - 8); var s = new float[n / 2 / ch]; for (int k = 0; k < s.Length; k++) s[k] = BitConverter.ToInt16(d, i + 8 + k * 2 * ch) / 32768f; return (s, rate); } i += 8 + n + (n & 1); }
        throw new InvalidDataException("Not a wave file.");
    }
    public static float[] Resample(float[] s, int from, int to) { if (from == to) return s; var o = new float[(long)s.Length * to / from]; for (int i = 0; i < o.Length; i++) { var x = (double)i * from / to; var k = (int)x; var f = (float)(x - k); o[i] = s[k] * (1 - f) + (k + 1 < s.Length ? s[k + 1] : 0) * f; } return o; }
}

public interface ITalk { string Id { get; } bool Available { get; } IAsyncEnumerable<float[]> Speak(string text, string lang, CancellationToken c); }

/// <summary>Built-in free natural neural voice via native C# Edge-TTS (en-GB-RyanNeural / en-IN-PrabhatNeural / hi-IN-MadhurNeural). Streams sentence-by-sentence with zero Python dependency.</summary>
public sealed class EdgeVoice(Settings settings, VoiceBridge? bridge = null) : ITalk
{
    public string Id => "edge";
    public bool Available => settings.Get("voice.edge", "on") != "off";

    string VoiceFor(string lang) => lang switch
    {
        "hi" => settings.Get("voice.edge.hi", "hi-IN-MadhurNeural"),
        "hinglish" => settings.Get("voice.edge.hinglish", "en-IN-PrabhatNeural"),
        _ => settings.Get("voice.edge.en", "en-GB-RyanNeural"),
    };

    string Rate()
    {
        var sp = Math.Clamp(settings.Number("voice.speed", 1.0), 0.6, 1.6);
        var pct = (int)Math.Round((sp - 1.0) * 100);
        return pct >= 0 ? $"+{pct}%" : $"{pct}%";
    }

    static List<string> SplitSentences(string text)
    {
        var clean = text.Trim();
        if (clean.Length <= 500) return clean.Length > 0 ? [clean] : [];
        var raw = Regex.Split(clean, @"(?<=[.!?।])\s+").Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        var merged = new List<string>();
        foreach (var s in raw)
        {
            if (merged.Count > 0 && merged[^1].Length + s.Length + 1 <= 450) merged[^1] += " " + s;
            else merged.Add(s);
        }
        return merged.Count > 0 ? merged : [clean];
    }

    async Task<float[]> SynthOne(string part, string voice, string rate, CancellationToken c)
    {
        try
        {
            return await EdgeTtsNative.SynthesizePcm(part, voice, rate, c);
        }
        catch (Exception e) when (e is not OperationCanceledException && bridge?.Available == true)
        {
            Log.Info("native edge-tts fallback to bridge: " + e.Message);
            return await bridge.Tts(part, voice, rate, c);
        }
    }

    public async IAsyncEnumerable<float[]> Speak(string text, string lang, [EnumeratorCancellation] CancellationToken c)
    {
        var voice = VoiceFor(lang);
        var rate = Rate();
        var parts = SplitSentences(text);
        Task<float[]>? next = parts.Count > 0 ? SynthOne(parts[0], voice, rate, c) : null;
        for (int i = 0; i < parts.Count; i++)
        {
            c.ThrowIfCancellationRequested();
            var current = next!;
            next = i + 1 < parts.Count ? SynthOne(parts[i + 1], voice, rate, c) : null;
            var pcm = await current;
            if (pcm.Length > 0) yield return pcm;
        }
    }
}

/// <summary>The offline voice: Kokoro on the processor, one sentence at a time, so it starts before it has finished.</summary>
public sealed class LocalVoice(Settings settings) : ITalk, IDisposable
{
    OfflineTts? _t; Phonemes? _p; readonly SemaphoreSlim _gate = new(1); readonly Dictionary<string, float[]> _short = []; long _used;
    public string Id => "kokoro"; public bool Available => File.Exists(Where.Kokoro("model.onnx")); public bool Loaded => _t != null;
    public Phonemes Phonemes { get { Load(); return _p!; } }
    void Load()
    {
        if (_t != null) return; _p = new(Where.Kokoro("lexicon-gb-en.txt"), Where.Kokoro("tokens.txt")); foreach (var l in settings.Get("voice.say", "").Split(['\n', ','], StringSplitOptions.RemoveEmptyEntries)) if (l.Split('=', 2) is [var a, var b]) _p.Learn(a, b);
        var c = new OfflineTtsConfig(); var k = c.Model; k.Kokoro.Model = Where.Kokoro("model.onnx"); k.Kokoro.Voices = Where.Kokoro("voices.bin"); k.Kokoro.Tokens = Where.Kokoro("tokens.txt"); k.Kokoro.Lexicon = Where.Kokoro("lexicon-gb-en.txt"); k.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 4); k.Provider = "cpu"; c.Model = k; c.MaxNumSentences = 1; _t = new(c);
    }
    public async Task Warm() { await _gate.WaitAsync(); try { await Task.Run(() => { Load(); Make("ɛm.", 26); }); } finally { _gate.Release(); } }
    float[] Make(string p, int voice) { var s = _t!.GenerateWithConfig("", new OfflineTtsGenerationConfig { Sid = voice, Speed = (float)settings.Number("voice.speed", 1), PhonemeCodepoints = [[.. p.Select(x => (int)x)]] }, null).Samples ?? []; return Trimmed(s, p[^1] is ',' ? .10 : .24); }
    static float[] Trimmed(float[] s, double tail) { int a = 0, b = s.Length - 1; while (a < b && Math.Abs(s[a]) < .012f) a++; while (b > a && Math.Abs(s[b]) < .012f) b--; a = Math.Max(0, a - 360); b = Math.Min(s.Length - 1, b + 480); var o = new float[b - a + 1 + (int)(Speaker.Rate * tail)]; Array.Copy(s, a, o, 0, b - a + 1); return o; }
    public int VoiceFor(string lang) => (int)(lang is "hi" or "hinglish" ? settings.Number("voice.local.hi", 33) : settings.Number("voice.local.en", 26));

    public async IAsyncEnumerable<float[]> Speak(string text, string lang, [EnumeratorCancellation] CancellationToken c)
    {
        await _gate.WaitAsync(c);
        try
        {
            if (_t == null) await Task.Run(Load, c); var v = VoiceFor(lang); _used = Environment.TickCount64;
            foreach (var p in _p!.Read(text, lang))
            {
                c.ThrowIfCancellationRequested(); var key = v + p; if (!_short.TryGetValue(key, out var s)) { s = await Task.Run(() => Make(p, v), c); if (p.Length < 40 && _short.Count < 200) _short[key] = s; }
                yield return s;
            }
        }
        finally { _gate.Release(); }
    }
    public void Trim(TimeSpan idle) { if (_t != null && Environment.TickCount64 - _used > idle.TotalMilliseconds && _gate.Wait(0)) { try { _t.Dispose(); _t = null; } finally { _gate.Release(); } } }
    public void Dispose() => _t?.Dispose();
}

/// <summary>Windows' built-in speech. Fallback when Edge-TTS and Kokoro aren't available.</summary>
public sealed class WindowsVoice : ITalk
{
    public string Id => "windows"; public bool Available => true;
    public async IAsyncEnumerable<float[]> Speak(string text, string lang, [EnumeratorCancellation] CancellationToken c)
    {
        using var s = new Windows.Media.SpeechSynthesis.SpeechSynthesizer(); var v = Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.FirstOrDefault(x => x.Language.StartsWith(lang == "hi" ? "hi" : "en", StringComparison.OrdinalIgnoreCase)); if (v != null) s.Voice = v;
        using var o = await s.SynthesizeTextToStreamAsync(text); using var m = new MemoryStream(); await o.AsStreamForRead().CopyToAsync(m, c); var f = Path.GetTempFileName(); try { await File.WriteAllBytesAsync(f, m.ToArray(), c); var (a, r) = Wav.Read(f); yield return Wav.Resample(a, r, Speaker.Rate); } finally { File.Delete(f); }
    }
}
