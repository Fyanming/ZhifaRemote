using System.Diagnostics;
using System.Runtime.InteropServices;
using RemoteDesk.App.Services;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

namespace RemoteDesk.App.Media;

/// <summary>
/// Media Foundation H.264 编码器（v1.2.48）。
///
/// 现场背景（见交接文档 §4.6）：
///   · 控制端 AMD 780M：系统内存 NV12 直接喂 AMDh264Encoder，20/20 出包；
///   · 被控端 Intel HD 6000（Broadwell）：QSV MFT 接受 ProcessInput 但不产出，
///     典型原因是它只吃「带 pitch 的 2D buffer / D3D11 纹理」，不吃 1D 系统内存。
/// 所以这里按「硬件 → 2D buffer → 软件」的顺序做候选探测：
///   1. 枚举硬件 H.264 编码器，先用系统内存探测；
///   2. 不出包就换 MFCreate2DMediaBuffer（IMF2DBuffer.Lock2D 逐行写）；
///   3. 硬件全失败再退软件编码器。
/// 「探测」意味着真正喂几帧合成数据并等输出——只相信 ProcessInput 返回成功
/// 正是 v1.2.48 原型被 Intel 骗住的地方（收了 17/20 帧，一包没出）。
///
/// 编码器输出是 Annex B（00 00 00 01 起始码），控制端用 OpenH264 软解。
/// </summary>
public sealed class MfH264Encoder : IDisposable
{
    private enum InputMode { Memory, TwoD }

    private sealed record Candidate(string Name, IMFActivate Activate, bool Hardware);

    private const int FourCcNv12 = 0x3231564E; // 'NV12'

    private readonly List<IDisposable> _keepAlive = new();
    private readonly IMFTransform _transform;
    private readonly IMFMediaEventGenerator _events;
    private readonly IMFDXGIDeviceManager? _manager;
    private readonly ID3D11Device? _device;
    private readonly InputMode _mode;
    private readonly int _fps;
    private readonly byte[] _nv12;
    private long _sampleTime;
    private bool _disposed;

    private static bool _mfStarted;
    private static readonly object MfGate = new();

    public string Name { get; }
    public bool Hardware { get; }
    public int CodedWidth { get; }
    public int CodedHeight { get; }

    /// <summary>连续 N 次编码调用没有任何输出：管线据此判定编码器实际不可用。</summary>
    public int ConsecutiveEmpty { get; private set; }

    private MfH264Encoder(
        IMFTransform transform, IMFMediaEventGenerator events, IMFDXGIDeviceManager? manager,
        ID3D11Device? device, InputMode mode, string name, bool hardware, int width, int height, int fps,
        List<IDisposable> keepAlive)
    {
        _transform = transform;
        _events = events;
        _manager = manager;
        _device = device;
        _mode = mode;
        Name = name;
        Hardware = hardware;
        CodedWidth = width;
        CodedHeight = height;
        _fps = Math.Max(1, fps);
        _nv12 = new byte[width * height * 3 / 2];
        _keepAlive = keepAlive;
    }

    /// <summary>
    /// 创建并探测一个可用的编码器。失败返回 null，<paramref name="error"/> 给出逐项原因。
    /// 该调用会阻塞几百毫秒到两秒（取决于硬件探测次数），只在会话启动时做一次。
    /// </summary>
    public static MfH264Encoder? TryCreate(
        int width, int height, int fps, int bitrate, bool allowHardware, out string error)
    {
        error = "";
        var w = Nv12Converter.EvenDown(width);
        var h = Nv12Converter.EvenDown(height);
        if (w < 64 || h < 64) { error = $"分辨率过小（{width}×{height}）"; return null; }

        EnsureMfStarted();

        ID3D11Device? device = null;
        IMFDXGIDeviceManager? manager = null;
        try
        {
            device = D3D11.D3D11CreateDevice(DriverType.Hardware,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 });
            manager = MediaFactory.MFCreateDXGIDeviceManager();
            manager.ResetDevice(device).CheckError();
        }
        catch (Exception ex)
        {
            // D3D11 设备建不出来（session 0 / 无独显）不代表软件编码不可用：
            // 软件 MFT 不需要 D3D manager，继续往下试。
            AppLog.Warn("D3D11 设备创建失败，视频编码将只尝试软件路径：" + ex.Message);
            device?.Dispose();
            device = null;
            manager?.Dispose();
            manager = null;
        }

        var keepAlive = new List<IDisposable>();
        var candidates = EnumerateCandidates(keepAlive, allowHardware);
        if (candidates.Count == 0)
        {
            error = "本机没有可用的 H.264 编码器（Media Foundation 未注册）";
            Cleanup(keepAlive, manager, device);
            return null;
        }

        var reasons = new List<string>();
        foreach (var candidate in candidates)
        {
            // 软件编码器不设 D3D manager：部分软件 MFT 会因此返回 E_NOTIMPL
            var modes = candidate.Hardware && manager is not null
                ? new[] { InputMode.Memory, InputMode.TwoD }
                : new[] { InputMode.Memory };

            foreach (var mode in modes)
            {
                if (!Probe(candidate, mode, w, h, fps, bitrate, candidate.Hardware ? manager : null, out var why))
                {
                    reasons.Add($"{candidate.Name}/{mode}: {why}");
                    continue;
                }

                var created = CreateInstance(candidate, mode, w, h, fps, bitrate,
                    candidate.Hardware ? manager : null, keepAlive, device, out var createError);
                if (created is not null)
                {
                    AppLog.Info($"视频编码器已启用：{created.Name}（{(created.Hardware ? "硬件" : "软件")}"
                                + $"/{mode}，{w}×{h}@{fps}）");
                    return created;
                }
                reasons.Add($"{candidate.Name}/{mode}: {createError}");
            }
        }

        error = string.Join("；", reasons);
        Cleanup(keepAlive, manager, device);
        return null;
    }

    private static void EnsureMfStarted()
    {
        lock (MfGate)
        {
            if (_mfStarted) return;
            MediaFactory.MFStartup(false).CheckError();
            _mfStarted = true;
        }
    }

    private static List<Candidate> EnumerateCandidates(List<IDisposable> keepAlive, bool allowHardware)
    {
        var input = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.NV12,
        };
        var output = new RegisterTypeInfo
        {
            GuidMajorType = MediaTypeGuids.Video,
            GuidSubtype = VideoFormatGuids.H264,
        };

        var list = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 注意：集合必须在编码器整个生命周期内保持存活。
        // Dispose 掉 IMFActivateCollection 后，里面的 IMFActivate 会失效，
        // 再 ActivateObject 会 NullReferenceException（原型踩过）。
        if (allowHardware)
        {
            var hw = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
                (uint)EnumFlag.EnumFlagHardware, input, output);
            keepAlive.Add(hw);
            foreach (var act in hw)
            {
                var name = act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "?";
                if (seen.Add(name)) list.Add(new Candidate(name, act, true));
            }
        }

        var all = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
            (uint)EnumFlag.EnumFlagAll, input, output);
        keepAlive.Add(all);
        foreach (var act in all)
        {
            var name = act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "?";
            if (seen.Add(name)) list.Add(new Candidate(name, act, false));
        }
        return list;
    }

    /// <summary>真正喂 3 帧合成画面并等输出；只相信输出，不相信返回值。</summary>
    private static bool Probe(
        Candidate candidate, InputMode mode, int w, int h, int fps, int bitrate,
        IMFDXGIDeviceManager? manager, out string reason)
    {
        reason = "";
        IMFTransform? tr = null;
        try
        {
            candidate.Activate.ActivateObject<IMFTransform>(typeof(IMFTransform).GUID, out tr).CheckError();
            if (tr is null) { reason = "激活失败"; return false; }
            Configure(tr, manager, w, h, fps, bitrate, out reason);

            using var events = tr.QueryInterface<IMFMediaEventGenerator>();
            var synthetic = new byte[w * h * 3 / 2];
            for (var i = 0; i < synthetic.Length; i++) synthetic[i] = (byte)(i % 256);

            var outputs = new List<byte[]>();
            for (var i = 0; i < 3 && outputs.Count == 0; i++)
            {
                using var sample = CreateSample(w, h, synthetic, i, mode, out var sampleError);
                if (sample is null) { reason = sampleError; return false; }
                try { tr.ProcessInput(0, sample, 0); } catch { /* 先看有没有输出 */ }
                Drain(tr, events, 400, outputs, stopAfterFirst: true);
            }
            if (outputs.Count > 0) return true;
            reason = "喂入被接受但无输出（只收不出）";
            return false;
        }
        catch (Exception ex)
        {
            reason = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            try { tr?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            tr?.Dispose();
        }
    }

    private static MfH264Encoder? CreateInstance(
        Candidate candidate, InputMode mode, int w, int h, int fps, int bitrate,
        IMFDXGIDeviceManager? manager, List<IDisposable> keepAlive, ID3D11Device? device, out string error)
    {
        error = "";
        IMFTransform? tr = null;
        try
        {
            candidate.Activate.ActivateObject<IMFTransform>(typeof(IMFTransform).GUID, out tr).CheckError();
            if (tr is null) { error = "激活失败"; return null; }
            Configure(tr, manager, w, h, fps, bitrate, out error);
            var events = tr.QueryInterface<IMFMediaEventGenerator>();
            return new MfH264Encoder(tr, events, manager, device, mode, candidate.Name,
                candidate.Hardware, w, h, fps, keepAlive);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            try { tr?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            tr?.Dispose();
            return null;
        }
    }

    private static void Configure(
        IMFTransform tr, IMFDXGIDeviceManager? manager, int w, int h, int fps, int bitrate, out string error)
    {
        error = "";
        try
        {
            // 异步 MFT 必须允许解锁后重新配置；同步 MFT 不认识这个属性也无妨
            try { tr.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u); } catch { }

            if (manager is not null)
            {
                try
                {
                    tr.ProcessMessage(TMessageType.MessageSetD3DManager,
                        new UIntPtr(unchecked((ulong)manager.NativePointer.ToInt64())));
                }
                catch (Exception ex)
                {
                    AppLog.Debug("设置 D3D manager 失败（继续）：" + ex.Message);
                }
            }

            using var outType = CreateType(VideoFormatGuids.H264, w, h, fps, bitrate);
            using var inType = CreateType(VideoFormatGuids.NV12, w, h, fps, 0);
            tr.SetOutputType(0, outType, 0);
            tr.SetInputType(0, inType, 0);
            tr.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            tr.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            throw;
        }
    }

    /// <summary>
    /// 编码一帧 BGRA。返回 0~N 个编码帧（MFT 有延迟时一次可能出多个）。
    /// <paramref name="requestKeyframe"/> 通过 MFSampleExtension_Discontinuity/CleanPoint
    /// 请求 IDR——不需要 ICodecAPI，MF H.264 编码器会把它当作新序列起点。
    /// </summary>
    public List<EncodedFrame> Encode(ReadOnlySpan<byte> bgra, int stride, bool requestKeyframe)
    {
        var result = new List<EncodedFrame>(1);
        if (_disposed) return result;

        var w = CodedWidth;
        var h = CodedHeight;
        try
        {
            Nv12Converter.Convert(bgra, stride, _nv12, w, h);
        }
        catch (Exception ex)
        {
            AppLog.Warn("BGRA→NV12 转换失败：" + ex.Message);
            ConsecutiveEmpty++;
            return result;
        }

        using var sample = CreateSample(w, h, _nv12, 0, _mode, out var sampleError);
        if (sample is null)
        {
            AppLog.Warn("创建视频样本失败：" + sampleError);
            ConsecutiveEmpty++;
            return result;
        }

        _sampleTime += 10_000_000L / _fps;
        sample.SampleTime = _sampleTime;
        sample.SampleDuration = 10_000_000L / _fps;
        if (requestKeyframe)
        {
            try
            {
                sample.Set(SampleAttributeKeys.Discontinuity, 1u);
                sample.Set(SampleAttributeKeys.CleanPoint, 1u);
            }
            catch { /* 不是所有 MFT 都支持，忽略 */ }
        }

        try
        {
            try
            {
                _transform.ProcessInput(0, sample, 0);
            }
            catch
            {
                // NEED_MORE_INPUT：先把输出抽空再试一次
                var warmup = new List<byte[]>();
                Drain(_transform, _events, 5, warmup, stopAfterFirst: false);
                _transform.ProcessInput(0, sample, 0);
            }

            var outputs = new List<byte[]>();
            Drain(_transform, _events, 12, outputs, stopAfterFirst: false);
            foreach (var data in outputs)
                result.Add(new EncodedFrame(data, IsKeyframe(data)));
        }
        catch (Exception ex)
        {
            AppLog.Debug("视频编码失败（跳过该帧）：" + ex.Message);
        }

        if (result.Count == 0) ConsecutiveEmpty++;
        else ConsecutiveEmpty = 0;
        return result;
    }

    private static bool IsKeyframe(byte[] annexB)
    {
        for (var i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0 || annexB[i + 2] != 1) continue;
            var type = annexB[i + 3] & 0x1F;
            if (type == 5) return true;
            i += 2;
        }
        return false;
    }

    private static IMFSample? CreateSample(int w, int h, byte[] nv12, int index, InputMode mode, out string error)
    {
        error = "";
        var sample = MediaFactory.MFCreateSample();
        try
        {
            IMFMediaBuffer buffer;
            if (mode == InputMode.TwoD)
            {
                buffer = MediaFactory.MFCreate2DMediaBuffer(w, h, FourCcNv12, false);
                using var buf2d = buffer.QueryInterface<IMF2DBuffer>();
                buf2d.Lock2D(out var scanline, out var pitch);
                try
                {
                    // Y 平面 h 行 + UV 平面 h/2 行；pitch 可能大于宽度，必须逐行拷贝
                    for (var y = 0; y < h; y++)
                        Marshal.Copy(nv12, y * w, IntPtr.Add(scanline, y * pitch), w);
                    var uvOffset = pitch * h;
                    for (var y = 0; y < h / 2; y++)
                        Marshal.Copy(nv12, w * h + y * w, IntPtr.Add(scanline, uvOffset + y * pitch), w);
                }
                finally
                {
                    buf2d.Unlock2D();
                }
            }
            else
            {
                buffer = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
                buffer.Lock(out var dp, out _, out _);
                Marshal.Copy(nv12, 0, dp, nv12.Length);
                buffer.Unlock();
                buffer.CurrentLength = nv12.Length;
            }

            sample.AddBuffer(buffer);
            sample.SampleTime = index * (10_000_000L / 30);
            sample.SampleDuration = 10_000_000L / 30;
            return sample;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            sample.Dispose();
            return null;
        }
    }

    /// <summary>
    /// 非阻塞抽包：异步 MFT 用事件唤醒，同步 MFT 直接能 ProcessOutput。
    /// 两边都试，失败都当「暂时没有」。
    /// </summary>
    private static void Drain(
        IMFTransform tr, IMFMediaEventGenerator events, int ms, List<byte[]> sink, bool stopAfterFirst)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            try
            {
                using var _ = events.GetEvent(1); // NO_WAIT，只为消费事件队列
            }
            catch { /* 没有事件是常态 */ }

            var idle = true;
            while (true)
            {
                OutputDataBuffer odb;
                Result r;
                try
                {
                    odb = new OutputDataBuffer();
                    r = tr.ProcessOutput(ProcessOutputFlags.None, 1, ref odb, out _);
                }
                catch
                {
                    break;
                }
                if (!r.Success || odb.Sample is null) break;

                try
                {
                    using var ob = odb.Sample.ConvertToContiguousBuffer();
                    ob.Lock(out var p, out _, out var len);
                    var data = new byte[len];
                    Marshal.Copy(p, data, 0, len);
                    ob.Unlock();
                    sink.Add(data);
                    idle = false;
                    if (stopAfterFirst) return;
                }
                finally
                {
                    odb.Sample.Dispose();
                }
            }

            if (idle) Thread.Sleep(1);
        }
    }

    private static IMFMediaType CreateType(Guid subtype, int w, int h, int fps, int bitrate)
    {
        var mt = MediaFactory.MFCreateMediaType();
        mt.Set(MediaTypeAttributeKeys.MajorType, MediaTypeGuids.Video).CheckError();
        mt.Set(MediaTypeAttributeKeys.Subtype, subtype).CheckError();
        mt.Set(MediaTypeAttributeKeys.FrameSize, ((ulong)w << 32) | (uint)h).CheckError();
        mt.Set(MediaTypeAttributeKeys.FrameRate, ((ulong)fps << 32) | 1).CheckError();
        mt.Set(MediaTypeAttributeKeys.InterlaceMode, (uint)VideoInterlaceMode.Progressive).CheckError();
        mt.Set(MediaTypeAttributeKeys.PixelAspectRatio, ((ulong)1 << 32) | 1).CheckError();
        if (bitrate > 0)
        {
            mt.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate).CheckError();
            // 2 秒一个 GOP：既限制码率尖峰，也给丢包后一个自然恢复点
            try { mt.Set(MediaTypeAttributeKeys.MaxKeyframeSpacing, (uint)Math.Max(1, fps * 2)); } catch { }
        }
        return mt;
    }

    private static void Cleanup(List<IDisposable> keepAlive, IMFDXGIDeviceManager? manager, ID3D11Device? device)
    {
        foreach (var d in keepAlive)
        {
            try { d.Dispose(); } catch { }
        }
        keepAlive.Clear();
        manager?.Dispose();
        device?.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _transform.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
        var tail = new List<byte[]>();
        try { Drain(_transform, _events, 30, tail, stopAfterFirst: false); } catch { }
        try { _events.Dispose(); } catch { }
        try { _transform.Dispose(); } catch { }
        // manager/device 与编码器共用：最后一个编码器释放时一并关掉
        try { _manager?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
        foreach (var d in _keepAlive)
        {
            try { d.Dispose(); } catch { }
        }
    }
}

/// <summary>一帧 H.264 码流（Annex B）。</summary>
public readonly record struct EncodedFrame(byte[] Data, bool Keyframe);
