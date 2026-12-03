using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Vosk;

namespace VoiceWish.Voice;

/// <summary>Vosk 离线识别：后台线程消费 16k 单声道 PCM，产出最终文本。</summary>
internal sealed class VoskAsr : IDisposable
{
    private const int SampleRate = 16000;

    private readonly BlockingCollection<byte[]> _queue = new(256);
    private readonly ConcurrentQueue<string> _finals = new();
    private readonly object _lock = new();

    private Model? _model;
    private VoskRecognizer? _recognizer;
    private Thread? _thread;
    private volatile bool _running;

    public bool Ready { get; private set; }

    public void Load(string modelPath, string? grammarJson)
    {
        Vosk.Vosk.SetLogLevel(-1);
        _model = new Model(modelPath);
        _recognizer = grammarJson == null
            ? new VoskRecognizer(_model, SampleRate)
            : new VoskRecognizer(_model, SampleRate, grammarJson);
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
            if (_model == null) return;
            _recognizer?.Dispose();
            _recognizer = string.IsNullOrEmpty(grammarJson)
                ? new VoskRecognizer(_model, SampleRate)
                : new VoskRecognizer(_model, SampleRate, grammarJson);
        }
        Log.Info(string.IsNullOrEmpty(grammarJson) ? "识别器切到自由模式" : "识别词表已更新");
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

    /// <summary>读取模型自带词表（graph/words.txt 或 words.txt），用于把中文卡名切成模型认识的词。</summary>
    public static HashSet<string> LoadVocabulary(string modelPath)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relative in new[] { "graph/words.txt", "words.txt" })
        {
            var path = Path.Combine(modelPath, relative);
            if (!File.Exists(path)) continue;
            try
            {
                foreach (var line in File.ReadLines(path))
                {
                    var space = line.IndexOf(' ');
                    if (space < 0) continue;
                    var word = line[(space + 1)..].Trim();
                    if (word.Length > 0) words.Add(word);
                }
            }
            catch (Exception ex)
            {
                Log.Warn("读取词表失败：" + ex.Message);
            }
            if (words.Count > 0) break;
        }
        Log.Info($"模型词表：{words.Count} 个词");
        return words;
    }

    private void Loop()
    {
        try
        {
            foreach (var data in _queue.GetConsumingEnumerable())
            {
                if (!_running) break;

                VoskRecognizer? recognizer;
                lock (_lock) recognizer = _recognizer;
                if (recognizer == null) continue;

                bool isFinal;
                string json;
                lock (recognizer)
                {
                    isFinal = recognizer.AcceptWaveform(data, data.Length);
                    json = isFinal ? recognizer.Result() : recognizer.PartialResult();
                }

                if (!isFinal) continue;
                var text = Extract(json, "text");
                if (!string.IsNullOrWhiteSpace(text)) _finals.Enqueue(text);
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

    public void Dispose()
    {
        _running = false;
        try { _queue.CompleteAdding(); } catch { }
        try { _thread?.Join(1500); } catch { }
        _thread = null;
    }
}
