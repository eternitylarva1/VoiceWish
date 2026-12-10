using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace VoiceWish.Voice;

/// <summary>
///     Vosk 离线识别：后台线程消费 16k 单声道 PCM，产出最终文本。
///     走 <see cref="VoskNative"/> 直连 libvosk，字符串按 UTF-8 传 ——
///     官方 Vosk.dll 的 ANSI 编组在中文 Windows 上会把中文变 GBK，语法/词表全部失效。
/// </summary>
internal sealed class VoskAsr : IDisposable
{
    private const int SampleRate = 16000;

    private readonly BlockingCollection<byte[]> _queue = new(256);
    private readonly ConcurrentQueue<string> _finals = new();
    private readonly ConcurrentQueue<string> _partials = new();
    private readonly object _lock = new();
    private string _lastPartial = "";

    private IntPtr _model = IntPtr.Zero;
    private IntPtr _recognizer = IntPtr.Zero;
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _forceFinal;
    private long _acceptedSinceFinal;
    private long _decodeMs;
    private long _partialSeq;
    private string? _grammar;

    public bool Ready { get; private set; }

    /// <summary>还没被识别线程取走的数据块数（诊断用）。</summary>
    public int QueuedChunks => _queue.Count;

    /// <summary>识别器手里是否还压着一句没吐结果的话（喂过音频、还没 final）。</summary>
    public bool HasUtterance => Interlocked.Read(ref _acceptedSinceFinal) > 0;

    /// <summary>当前这句已经喂进去多少秒音频（还没结句的部分）。</summary>
    public double PendingSeconds => Interlocked.Read(ref _acceptedSinceFinal) / 2.0 / SampleRate;

    /// <summary>
    ///     每次「半截结果」变化就 +1。上层拿它当「还在听见字」的心跳：
    ///     只要它还在涨，就说明话没说完，别急着结句。
    /// </summary>
    public long PartialSeq => Interlocked.Read(ref _partialSeq);

    /// <summary>
    ///     让识别线程把手里这句「当场结掉」，不等 Vosk 自己判到句子结束。
    ///     我们自己检测静音（几百毫秒）比它的 endpoint 规则快得多 —— 那边默认要 1 秒、连续语音要 2 秒，
    ///     碰上背景音一直有动静就永远等不到，表现就是「说完好几秒才出字」。
    /// </summary>
    public void RequestFinal() => _forceFinal = true;

    public void Load(string modelPath, string? grammarJson)
    {
        VoskNative.Quiet();
        _model = VoskNative.OpenModel(modelPath);
        if (_model == IntPtr.Zero)
            throw new InvalidOperationException("libvosk 无法打开模型：" + modelPath);

        _recognizer = VoskNative.NewRecognizer(_model, SampleRate, grammarJson);
        _grammar = grammarJson;
        if (_recognizer == IntPtr.Zero)
            throw new InvalidOperationException("libvosk 无法创建识别器");

        _running = true;
        Ready = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "VoiceWishVosk" };
        _thread.Start();
        Log.Info("Vosk 模型已加载");
    }

    public void SetGrammar(string? grammarJson)
    {
        lock (_lock)
        {
            if (_model == IntPtr.Zero) return;
            _grammar = grammarJson;
            var old = _recognizer;
            _recognizer = VoskNative.NewRecognizer(_model, SampleRate, grammarJson);
            if (old != IntPtr.Zero) VoskNative.FreeRecognizer(old);
            _forceFinal = false;
            Interlocked.Exchange(ref _acceptedSinceFinal, 0);
        }
        Log.Info(string.IsNullOrEmpty(grammarJson) ? "识别器切到自由模式" : "识别词表已更新");
    }

    /// <summary>
    ///     把识别器整个换掉（同一份语法重建），中间状态彻底清零。
    ///     连续识别几十分钟后 Vosk 内部会积一点东西，重建一次比等它慢慢变慢划算 —— 只要几毫秒。
    /// </summary>
    public void RebuildRecognizer()
    {
        var started = Environment.TickCount64;
        lock (_lock)
        {
            if (_model == IntPtr.Zero) return;
            var old = _recognizer;
            _recognizer = VoskNative.NewRecognizer(_model, SampleRate, _grammar);
            if (old != IntPtr.Zero) VoskNative.FreeRecognizer(old);
            _forceFinal = false;
            Interlocked.Exchange(ref _acceptedSinceFinal, 0);
            _finals.Clear();
            _partials.Clear();
            _lastPartial = "";
        }
        Log.Info($"识别器已重建（状态清零，耗时 {Environment.TickCount64 - started}ms）");
    }

    public void Enqueue(short[] buffer, int count)
    {
        if (!_running || count <= 0) return;
        var bytes = new byte[count * 2];
        Buffer.BlockCopy(buffer, 0, bytes, 0, bytes.Length);
        if (!_queue.TryAdd(bytes))
        {
            _queue.TryTake(out _);
            _queue.TryAdd(bytes);
        }
    }

    public bool TryTake(out string text) => _finals.TryDequeue(out text!);

    /// <summary>丢掉还没处理完的音频与残留结果（切场景/刚开一局时用，避免旧声音拖慢第一句）。</summary>
    public void ResetPending()
    {
        while (_queue.TryTake(out _)) { }
        while (_finals.TryDequeue(out _)) { }
        while (_partials.TryDequeue(out _)) { }
        _lastPartial = "";
        _forceFinal = false;
        Interlocked.Exchange(ref _acceptedSinceFinal, 0);
    }

    /// <summary>半截结果（还在说话时就能拿到的部分文本），用来把反应时间压到零点几秒。</summary>
    public bool TryTakePartial(out string text) => _partials.TryDequeue(out text!);

    /// <summary>
    ///     读取模型词表。Vosk 中文小模型目录里没有 words.txt，词表藏在 graph/Gr.fst 的符号表里，
    ///     所以词表要单独给：优先 mod 目录下的 words.txt（small_model_words.txt，由 fstprint 抽出）。
    /// </summary>
    public static HashSet<string> LoadVocabulary(string modelPath, out bool fromModel)
    {
        fromModel = false;
        var words = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relative in new[] { "words.txt", "graph/words.txt", "../words.txt" })
        {
            var path = Path.GetFullPath(Path.Combine(modelPath, relative));
            if (!File.Exists(path)) continue;
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    if (line.Length == 0) continue;
                    var space = line.IndexOf(' ');
                    var word = space < 0 ? line.Trim() : line[(space + 1)..].Trim();
                    if (word.Length == 0) continue;
                    words.Add(word);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取词表失败：" + ex.Message);
            }
            if (words.Count > 0)
            {
                fromModel = true;
                break;
            }
        }

        Log.Info($"模型词表：{words.Count} 个词（来源：{(fromModel ? "words.txt" : "无")}）");
        return words;
    }

    /// <summary>用 libvosk 直接查词，确认词表里的词模型真的认识（调试用）。</summary>
    public int ProbeWord(string word) => VoskNative.FindWord(_model, word);

    private void Loop()
    {
        try
        {
            foreach (var data in _queue.GetConsumingEnumerable())
            {
                if (!_running) break;

                // 上层检测到静音，要求把这句结掉：直接取 final_result 并重置识别状态。
                if (_forceFinal && Interlocked.Read(ref _acceptedSinceFinal) > 0)
                {
                    _forceFinal = false;
                    string forced;
                    lock (_lock)
                    {
                        if (_recognizer == IntPtr.Zero) continue;
                        forced = Extract(VoskNative.FinalResult(_recognizer), "text");
                    }
                    Interlocked.Exchange(ref _acceptedSinceFinal, 0);
                    _lastPartial = "";
                    if (!string.IsNullOrWhiteSpace(forced))
                    {
                        Log.Info($"静音收句：{forced}");
                        _finals.Enqueue(forced);
                    }
                }

                string json;
                bool isFinal;
                var started = Environment.TickCount64;
                lock (_lock)
                {
                    if (_recognizer == IntPtr.Zero) continue;
                    isFinal = VoskNative.Accept(_recognizer, data, data.Length);
                    json = isFinal
                        ? VoskNative.Result(_recognizer)
                        : VoskNative.PartialResult(_recognizer);
                }
                _decodeMs += Environment.TickCount64 - started;

                if (!isFinal)
                {
                    Interlocked.Add(ref _acceptedSinceFinal, data.Length);
                    // 边听边出字：说完一个词就能匹配，不必等整句话被 Vosk 判定结束。
                    var partial = Extract(json, "partial");
                    if (string.IsNullOrWhiteSpace(partial) || partial == _lastPartial) continue;
                    _lastPartial = partial;
                    _partials.Enqueue(partial);
                    Interlocked.Increment(ref _partialSeq);
                    continue;
                }

                Interlocked.Exchange(ref _acceptedSinceFinal, 0);
                _lastPartial = "";
                var text = Extract(json, "text");
                if (!string.IsNullOrWhiteSpace(text))
                {
                    // 这一句在识别线程里花了多少毫秒——用来区分「等句尾」和「算得慢」。
                    Log.Info($"识别耗时：{_decodeMs}ms（{text}）");
                    _decodeMs = 0;
                    _finals.Enqueue(text);
                }
                else
                {
                    _decodeMs = 0;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("识别线程异常：" + ex);
        }
    }

    private static string Extract(string json, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(key, out var el) ? el.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>
    ///     一次性解码一段 16k PCM16：临时建一个识别器（同一份语法），把结果取完就释放。
    ///     不动正在跑的识别线程与它的状态，所以可以在倍速搜索里连着跑五个候选。
    ///     结果里带逐词 conf 时顺带算一个置信度均值给上层打分。
    /// </summary>
    public DecodeResult DecodeOnce(short[] pcm, int count)
    {
        if (_model == IntPtr.Zero || pcm == null || count <= 0) return DecodeResult.Empty;
        if (count > pcm.Length) count = pcm.Length;

        var bytes = new byte[count * 2];
        Buffer.BlockCopy(pcm, 0, bytes, 0, bytes.Length);

        var grammar = _grammar;
        var rec = VoskNative.NewRecognizer(_model, SampleRate, grammar);
        if (rec == IntPtr.Zero) return DecodeResult.Empty;
        try
        {
            VoskNative.EnableWords(rec, true);
            VoskNative.Accept(rec, bytes, bytes.Length);
            return ParseDecoded(VoskNative.FinalResult(rec));
        }
        catch (Exception ex)
        {
            Log.Warn("临时解码失败：" + ex.Message);
            return DecodeResult.Empty;
        }
        finally
        {
            VoskNative.FreeRecognizer(rec);
        }
    }

    /// <summary>解析 <c>{"text":"…","result":[{"conf":0.9,"word":"…"},…]}</c>，置信度取逐词均值。</summary>
    private static DecodeResult ParseDecoded(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var text = root.TryGetProperty("text", out var textEl) ? textEl.GetString() ?? "" : "";
            var sum = 0.0;
            var n = 0;
            if (root.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (!item.TryGetProperty("conf", out var confEl)) continue;
                    sum += confEl.GetDouble();
                    n++;
                }
            }
            return new DecodeResult(text, n > 0 ? sum / n : 0);
        }
        catch (JsonException)
        {
            return DecodeResult.Empty;
        }
    }

    public void Dispose()
    {
        _running = false;
        try { _queue.CompleteAdding(); } catch { }
        try { _thread?.Join(1500); } catch { }
        _thread = null;

        lock (_lock)
        {
            if (_recognizer != IntPtr.Zero) VoskNative.FreeRecognizer(_recognizer);
            _recognizer = IntPtr.Zero;
        }
        if (_model != IntPtr.Zero) VoskNative.CloseModel(_model);
        _model = IntPtr.Zero;
    }
}
