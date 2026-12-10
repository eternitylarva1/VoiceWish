using System;
using System.Runtime.InteropServices;
using System.Text;

namespace VoiceWish.Voice;

/// <summary>
///     libvosk 的直连封装。
///     官方的 Vosk.dll 把字符串参数按 ANSI 编组，在中文 Windows 上会变成 GBK 字节，
///     native 侧拿到的是乱码 —— 结果就是词表查询全 -1、语法里的中文全被判"词表没有"。
///     这里所有字符串统一按 UTF-8 传，绕开那个封装。
/// </summary>
internal static class VoskNative
{
    private const string Lib = "libvosk";

    [DllImport(Lib, EntryPoint = "vosk_set_log_level", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SetLogLevel(int level);

    [DllImport(Lib, EntryPoint = "vosk_model_new", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ModelNew(IntPtr path);

    [DllImport(Lib, EntryPoint = "vosk_model_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void ModelFree(IntPtr model);

    [DllImport(Lib, EntryPoint = "vosk_model_find_word", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ModelFindWord(IntPtr model, IntPtr word);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_new", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr RecognizerNewFree(IntPtr model, float sampleRate);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_new_grm", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr RecognizerNewGrammar(IntPtr model, float sampleRate, IntPtr grammar);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_accept_waveform", CallingConvention = CallingConvention.Cdecl)]
    private static extern int AcceptWaveform(IntPtr rec, byte[] data, int length);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_result", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ResultPtr(IntPtr rec);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_partial_result", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr PartialPtr(IntPtr rec);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_final_result", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr FinalPtr(IntPtr rec);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_free", CallingConvention = CallingConvention.Cdecl)]
    private static extern void RecognizerFree(IntPtr rec);

    [DllImport(Lib, EntryPoint = "vosk_recognizer_set_words", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SetWords(IntPtr rec, int enable);

    private static IntPtr Utf8(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    public static void Quiet() => SetLogLevel(-1);

    /// <summary>打开模型。成功返回句柄，失败返回 IntPtr.Zero。</summary>
    public static IntPtr OpenModel(string modelPath)
    {
        var p = Utf8(modelPath);
        try
        {
            return ModelNew(p);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    public static void CloseModel(IntPtr model)
    {
        if (model != IntPtr.Zero) ModelFree(model);
    }

    /// <summary>查词：返回词在模型词表里的编号，-1 表示模型不认识这个词。</summary>
    public static int FindWord(IntPtr model, string word)
    {
        if (model == IntPtr.Zero || string.IsNullOrEmpty(word)) return -1;
        var p = Utf8(word);
        try
        {
            return ModelFindWord(model, p);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>建识别器。grammarJson 为 null 走自由识别，否则走语法模式。</summary>
    public static IntPtr NewRecognizer(IntPtr model, float sampleRate, string? grammarJson)
    {
        if (model == IntPtr.Zero) return IntPtr.Zero;
        if (string.IsNullOrEmpty(grammarJson))
            return RecognizerNewFree(model, sampleRate);

        var p = Utf8(grammarJson);
        try
        {
            return RecognizerNewGrammar(model, sampleRate, p);
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    public static void FreeRecognizer(IntPtr rec)
    {
        if (rec != IntPtr.Zero) RecognizerFree(rec);
    }

    /// <summary>让结果 JSON 里带逐词信息（含 conf），倍速搜索要用它算置信度。</summary>
    public static void EnableWords(IntPtr rec, bool on) => SetWords(rec, on ? 1 : 0);

    public static bool Accept(IntPtr rec, byte[] data, int length) => AcceptWaveform(rec, data, length) != 0;

    public static string Result(IntPtr rec) => Marshal.PtrToStringUTF8(ResultPtr(rec)) ?? "";

    public static string PartialResult(IntPtr rec) => Marshal.PtrToStringUTF8(PartialPtr(rec)) ?? "";

    public static string FinalResult(IntPtr rec) => Marshal.PtrToStringUTF8(FinalPtr(rec)) ?? "";
}
