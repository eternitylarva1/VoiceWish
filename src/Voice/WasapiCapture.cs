using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

// WASAPI 是 Windows 专有接口（ole32 + COM），这些调用在其它平台上根本不会走到；
// 工程 TargetFramework 是 net9.0，平台分析器因此会按「跨平台」报 CA1416，这里局部消掉。
#pragma warning disable CA1416

namespace VoiceWish.Voice;

/// <summary>
///     WASAPI 自采（0.3.16 加的**额外选项**，默认不走这里）。
///     共享模式、默认录音设备、设备原生格式；独立线程 CoInitializeEx(MTA) 后
///     IMMDeviceEnumerator → IAudioClient → IAudioCaptureClient，10ms 轮询 GetNextPacketSize。
///     COM 接口全部手写（ComImport + Guid），不引 NAudio、不加 NuGet 依赖。
///     成功时把「设备名 / 率 / 声道 / 格式」回带给调用方；失败一律以 HRESULT 回带，绝不抛给上层。
///     已知限制：设备拔出/切换只做到「失败 → 上层降级 + 提示」，不做热插拔重连。
/// </summary>
public sealed class WasapiCapture : IDisposable
{
    // ── 结果 ────────────────────────────────────────────────

    /// <summary>一次打开尝试的结果。<see cref="Ok"/> 为假时由上层回落到引擎采集。</summary>
    public sealed class StartResult
    {
        public bool Ok;
        public string DeviceName = "";
        public int SampleRate;
        public int Channels;
        public int BitsPerSample;
        public bool IsFloat;
        public int HResult;
        public string Error = "";

        public static StartResult Fail(int hr, string message) => new()
        {
            Ok = false,
            HResult = hr == 0 ? unchecked((int)0x80004005) : hr,
            Error = message ?? ""
        };

        public string Describe() =>
            Ok
                ? $"{DeviceName}，{SampleRate} Hz，{Channels} 声道"
                : $"{Error}（HRESULT 0x{HResult:X8}）";
    }

    // ── 状态 ────────────────────────────────────────────────

    private readonly object _lock = new();
    private readonly List<float> _pending = new();
    private readonly ManualResetEventSlim _opened = new(false);

    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _failed;
    private volatile string _lastError = "";
    private StartResult? _result;

    private int _sampleRate;
    private int _channels;
    private int _bits = 16;
    private bool _isFloat;
    private SampleKind _kind = SampleKind.Int16;

    private float[] _floatScratch = Array.Empty<float>();
    private short[] _shortScratch = Array.Empty<short>();
    private int[] _intScratch = Array.Empty<int>();

    private enum SampleKind
    {
        Float32,
        Int16,
        Int32
    }

    /// <summary>设备原生采样率（重采样到 16k 时用它）。</summary>
    public int SampleRate => _sampleRate;

    /// <summary>设备原生声道数（下混成单声道后交给上层）。</summary>
    public int Channels => _channels;

    /// <summary>采集线程是否已经把「打不开」写出来了（上层据此降级）。</summary>
    public bool Failed => _failed;

    public string LastError => _lastError;

    /// <summary>缓冲里还有多少个单声道样本没取走（诊断用）。</summary>
    public int Available
    {
        get
        {
            lock (_lock) return _pending.Count;
        }
    }

    /// <summary>打开默认录音设备并开始采集。最多等 4 秒；失败时返回 Ok=false，不抛。</summary>
    public StartResult Start()
    {
        if (_thread != null)
            return _result ?? StartResult.Fail(unchecked((int)0x8000000C), "这次会话里已经开过一次了");

        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "VoiceWishWasapi" };
        _thread.Start();

        _opened.Wait(4000);
        var result = _result ?? StartResult.Fail(unchecked((int)0x800705B4), "打开采集设备超时（4 秒）");
        if (!result.Ok) _running = false;
        return result;
    }

    /// <summary>取走已下混的单声道样本（float，范围 ±1）。返回实际个数。</summary>
    public int Read(float[] dest)
    {
        if (dest == null || dest.Length == 0) return 0;
        lock (_lock)
        {
            var n = Math.Min(dest.Length, _pending.Count);
            if (n <= 0) return 0;
            _pending.CopyTo(0, dest, 0, n);
            _pending.RemoveRange(0, n);
            return n;
        }
    }

    /// <summary>丢掉缓冲里没消费的旧数据（切场景/清管道时用）。</summary>
    public void Clear()
    {
        lock (_lock) _pending.Clear();
    }

    public void Dispose()
    {
        _running = false;
        try { _thread?.Join(2000); } catch { /* 关线程失败不影响退出 */ }
        _thread = null;
        lock (_lock) _pending.Clear();
        _opened.Dispose();
    }

    // ── 采集线程 ────────────────────────────────────────────

    private void Loop()
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        var comInitialized = false;
        var started = false;

        try
        {
            var hr = CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
            if (hr < 0 && hr != SFalse) throw new WasapiException(hr, "CoInitializeEx 失败");
            comInitialized = hr >= 0;

            var clsid = ClsidMmDeviceEnumerator;
            var iidEnumerator = IidMmDeviceEnumerator;
            hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsCtxAll, ref iidEnumerator, out var enumeratorPtr);
            if (hr < 0 || enumeratorPtr == IntPtr.Zero)
                throw new WasapiException(hr, "创建 IMMDeviceEnumerator 失败");
            try { enumerator = (IMMDeviceEnumerator)Marshal.GetObjectForIUnknown(enumeratorPtr); }
            finally { Marshal.Release(enumeratorPtr); }

            hr = enumerator.GetDefaultAudioEndpoint(DataFlowCapture, RoleConsole, out device);
            if (hr < 0) throw new WasapiException(hr, "没有可用的默认录音设备");

            var iidClient = IidAudioClient;
            hr = device.Activate(ref iidClient, ClsCtxAll, IntPtr.Zero, out var clientObj);
            if (hr < 0) throw new WasapiException(hr, "激活 IAudioClient 失败");
            client = (IAudioClient)clientObj;

            hr = client.GetMixFormat(out var formatPtr);
            if (hr < 0 || formatPtr == IntPtr.Zero) throw new WasapiException(hr, "GetMixFormat 失败");
            try
            {
                var fmt = Marshal.PtrToStructure<WaveFormatEx>(formatPtr);
                _channels = fmt.nChannels;
                _sampleRate = (int)fmt.nSamplesPerSec;
                (_kind, _bits, _isFloat) = DetectFormat(formatPtr, fmt);
                if (_channels <= 0 || _sampleRate < 4000)
                    throw new WasapiException(E_FAIL, $"设备格式不可用：{_channels} 声道 / {_sampleRate} Hz");

                hr = client.Initialize(ShareModeShared, 0, BufferDurationHns, 0, formatPtr, IntPtr.Zero);
                if (hr < 0) throw new WasapiException(hr, "Initialize（共享模式）失败，设备可能被独占");
            }
            finally
            {
                CoTaskMemFree(formatPtr);
            }

            var iidCapture = IidAudioCaptureClient;
            hr = client.GetService(ref iidCapture, out var captureObj);
            if (hr < 0) throw new WasapiException(hr, "拿 IAudioCaptureClient 失败");
            capture = (IAudioCaptureClient)captureObj;

            hr = client.Start();
            if (hr < 0) throw new WasapiException(hr, "Start 失败");
            started = true;

            _result = new StartResult
            {
                Ok = true,
                DeviceName = GetFriendlyName(device),
                SampleRate = _sampleRate,
                Channels = _channels,
                BitsPerSample = _bits,
                IsFloat = _isFloat
            };
            _opened.Set();
            Log.Info($"WASAPI 已打开：{_result.DeviceName}，{_sampleRate} Hz，{_channels} 声道，" +
                     $"{(_isFloat ? "float" : "int")}{_bits}（共享模式，10ms 轮询）");

            while (_running) Poll(capture);
        }
        catch (Exception ex)
        {
            var hr = ex is WasapiException we ? we.Code : ex.HResult;
            if (hr == 0) hr = unchecked((int)0x80004005);
            if (_result == null || !_result.Ok) _result = StartResult.Fail(hr, ex.Message);
            _failed = true;
            _lastError = ex is WasapiException
                ? $"{ex.Message}（HRESULT 0x{hr:X8}）"
                : $"{ex.Message}（HRESULT 0x{hr:X8}）";
            Log.Warn("WASAPI 采集出错：" + _lastError);
        }
        finally
        {
            if (started)
            {
                try { client?.Stop(); } catch { /* 停止失败无所谓，进程要么退出要么已经断了 */ }
            }
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            if (comInitialized) CoUninitialize();
            _opened.Set();
        }
    }

    private void Poll(IAudioCaptureClient capture)
    {
        var hr = capture.GetNextPacketSize(out var packetFrames);
        if (hr < 0) throw new WasapiException(hr, "GetNextPacketSize 失败（设备被拔掉？）");

        // 一次把攒下的包都吃干净：10ms 一包，卡顿之后可能连着好几个。
        for (var guard = 0; packetFrames > 0 && _running && guard < 64; guard++)
        {
            hr = capture.GetBuffer(out var data, out var frames, out var flags, out _, out _);
            if (hr < 0) throw new WasapiException(hr, "GetBuffer 失败（设备被拔掉？）");
            try
            {
                if (frames > 0)
                {
                    if ((flags & BufferFlagsSilent) != 0 || data == IntPtr.Zero) AppendSilence((int)frames);
                    else AppendPcm(data, (int)frames);
                }
            }
            finally
            {
                capture.ReleaseBuffer(frames);
            }

            hr = capture.GetNextPacketSize(out packetFrames);
            if (hr < 0) break;
        }

        Thread.Sleep(PollMs);
    }

    private const int PollMs = 10;

    // ── 解包 / 下混 ────────────────────────────────────────

    private void AppendPcm(IntPtr data, int frames)
    {
        var channels = _channels;
        var samples = frames * channels;
        if (samples <= 0) return;
        if (_floatScratch.Length < samples) _floatScratch = new float[samples];

        switch (_kind)
        {
            case SampleKind.Float32:
                Marshal.Copy(data, _floatScratch, 0, samples);
                break;
            case SampleKind.Int16:
                if (_shortScratch.Length < samples) _shortScratch = new short[samples];
                Marshal.Copy(data, _shortScratch, 0, samples);
                for (var i = 0; i < samples; i++) _floatScratch[i] = _shortScratch[i] / 32768f;
                break;
            case SampleKind.Int32:
                if (_intScratch.Length < samples) _intScratch = new int[samples];
                Marshal.Copy(data, _intScratch, 0, samples);
                for (var i = 0; i < samples; i++) _floatScratch[i] = (float)(_intScratch[i] / 2147483648.0);
                break;
        }

        Push(frames, channels, silent: false);
    }

    private void AppendSilence(int frames) => Push(frames, _channels, silent: true);

    /// <summary>多声道下混成单声道（平均），放进缓冲；超过 4 秒就丢最旧的。</summary>
    private void Push(int frames, int channels, bool silent)
    {
        if (frames <= 0) return;
        if (channels <= 0) channels = 1;

        lock (_lock)
        {
            var cap = Math.Max(16000, _sampleRate * 4);
            var overflow = _pending.Count + frames - cap;
            if (overflow > 0)
            {
                if (overflow < _pending.Count) _pending.RemoveRange(0, overflow);
                else _pending.Clear();
            }

            for (var f = 0; f < frames; f++)
            {
                var sum = 0f;
                if (!silent)
                {
                    var baseIndex = f * channels;
                    for (var c = 0; c < channels; c++) sum += _floatScratch[baseIndex + c];
                }
                _pending.Add(sum / channels);
            }
        }
    }

    private (SampleKind kind, int bits, bool isFloat) DetectFormat(IntPtr formatPtr, WaveFormatEx fmt)
    {
        const ushort tagPcm = 0x0001;
        const ushort tagFloat = 0x0003;
        const ushort tagExtensible = 0xFFFE;

        var tag = fmt.wFormatTag;
        var bits = (int)fmt.wBitsPerSample;

        if (tag == tagExtensible)
        {
            // WAVEFORMATEXTENSIBLE：18 字节基础头后面是 2 字节有效位 + 4 字节声道掩码 + 16 字节 GUID。
            var sub = Marshal.PtrToStructure<Guid>(IntPtr.Add(formatPtr, 24));
            if (sub == SubtypeIeeeFloat) return (SampleKind.Float32, bits > 0 ? bits : 32, true);
            if (sub == SubtypePcm)
            {
                return bits switch
                {
                    16 => (SampleKind.Int16, 16, false),
                    32 => (SampleKind.Int32, 32, false),
                    _ => throw new WasapiException(E_NOTIMPL, $"暂不支持 {bits} 位整型采集格式")
                };
            }
            throw new WasapiException(E_NOTIMPL, $"暂不支持的子格式：{sub}");
        }

        if (tag == tagFloat) return (SampleKind.Float32, bits > 0 ? bits : 32, true);
        if (tag == tagPcm)
        {
            return bits switch
            {
                16 => (SampleKind.Int16, 16, false),
                32 => (SampleKind.Int32, 32, false),
                _ => throw new WasapiException(E_NOTIMPL, $"暂不支持 {bits} 位整型采集格式")
            };
        }

        throw new WasapiException(E_NOTIMPL, $"暂不支持的格式标签：0x{tag:X4}");
    }

    // ── 设备名 ─────────────────────────────────────────────

    private static string GetFriendlyName(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(StgmRead, out store) < 0 || store == null) return "未知设备";
            var key = PkeyDeviceFriendlyName;
            var pv = Marshal.AllocHGlobal(32);
            try
            {
                for (var i = 0; i < 32; i++) Marshal.WriteByte(pv, i, 0);
                if (store.GetValue(ref key, pv) < 0) return "未知设备";
                var vt = Marshal.ReadInt16(pv);
                if (vt != 31) return "未知设备"; // VT_LPWSTR
                var ptr = Marshal.ReadIntPtr(pv, 8);
                if (ptr == IntPtr.Zero) return "未知设备";
                var name = Marshal.PtrToStringUni(ptr);
                return string.IsNullOrWhiteSpace(name) ? "未知设备" : name!.Trim();
            }
            finally
            {
                PropVariantClear(pv);
                Marshal.FreeHGlobal(pv);
            }
        }
        catch
        {
            return "未知设备";
        }
        finally
        {
            if (store != null) Marshal.ReleaseComObject(store);
        }
    }

    // ── COM / 常量 ─────────────────────────────────────────

    private const int CoInitMultithreaded = 0x0;
    private const int SFalse = 1;
    private const int ClsCtxAll = 23;
    private const int StgmRead = 0;
    private const int DataFlowCapture = 1;
    private const int RoleConsole = 1;
    private const int ShareModeShared = 0;
    private const int BufferFlagsSilent = 0x2;
    private const long BufferDurationHns = 2_000_000; // 200ms
    private const int E_FAIL = unchecked((int)0x80004005);
    private const int E_NOTIMPL = unchecked((int)0x80004001);

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidMmDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00AA00389B71");

    private static PropertyKey PkeyDeviceFriendlyName => new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 14
    };

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    private sealed class WasapiException : Exception
    {
        public WasapiException(int code, string message) : base(message) => Code = code;
        public int Code { get; }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object iface);

        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, IntPtr value);
        [PreserveSig] int SetValue(ref PropertyKey key, IntPtr value);
        [PreserveSig] int Commit();
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(out IntPtr data, out uint framesAvailable, out uint flags, out ulong devicePosition,
            out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint framesRead);
        [PreserveSig] int GetNextPacketSize(out uint framesInNextPacket);
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, int coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsCtx, ref Guid iid,
        out IntPtr instance);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(IntPtr variant);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr ptr);
}

#pragma warning restore CA1416
