using System.Diagnostics;
using System.Runtime.InteropServices;
using H264Sharp;
using SharpGen.Runtime;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.MediaFoundation;

internal static class Program
{
    private static int _width = 1920;
    private static int _height = 1080;

    /// <summary>输入缓冲形态：系统内存 1D / MFCreate2DMediaBuffer（带 pitch）。</summary>
    private enum InputMode { Memory, TwoD }

    private sealed record Candidate(string Name, IMFActivate Activate, bool Hardware);

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length >= 2) { _width = int.Parse(args[0]); _height = int.Parse(args[1]); }

        MediaFactory.MFStartup(false).CheckError();
        try { Run(_width, _height); }
        catch (Exception ex) { Console.WriteLine("FATAL: " + ex); return 1; }
        finally { MediaFactory.MFShutdown(); }
        return 0;
    }

    private static void Run(int W, int H)
    {
        Console.WriteLine($"===== H264 encoder probe {W}x{H} =====");
        var device = D3D11.D3D11CreateDevice(DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 });
        var manager = MediaFactory.MFCreateDXGIDeviceManager();
        manager.ResetDevice(device).CheckError();
        Console.WriteLine("device=" + device.FeatureLevel);

        var candidates = EnumerateEncoders(W, H);
        Console.WriteLine($"候选编码器 {candidates.Count} 个：");
        foreach (var c in candidates) Console.WriteLine($"  - {c.Name} (hardware={c.Hardware})");

        // 先用 AMD/本机验证：每个候选 × 每种输入形态都试一遍。
        // 现场（Intel QSV）很可能只接受 2D buffer，因此 2D 是重点。
        List<byte[]>? best = null;
        string bestDesc = "";
        foreach (var c in candidates)
        {
            foreach (var mode in new[] { InputMode.Memory, InputMode.TwoD })
            {
                var (outputs, ms) = TryEncode(c, mode, W, H, manager, frames: 20);
                Console.WriteLine($"  [{c.Name} / {mode}] samples={outputs.Count} " +
                                  $"bytes={outputs.Sum(x => x.Length)} {ms}ms");
                if (outputs.Count > 0 && (best is null || outputs.Count > best.Count))
                {
                    best = outputs;
                    bestDesc = $"{c.Name} / {mode}";
                }
            }
        }

        if (best is null || best.Count == 0)
        {
            Console.WriteLine("结果：没有任何编码器出包。被控端需要换输入形态（D3D11 纹理 / VideoProcessor）。");
            return;
        }

        Console.WriteLine($"结果：最佳 {bestDesc}，{best.Count} 个包");
        Decode(best, W, H);

        // 关键帧请求实验：给第 5 帧打 Discontinuity + CleanPoint，看编码器是否出 IDR（NAL type 5）。
        // 主程序里「控制端丢帧 → 请求 IDR」就靠这个属性，不依赖 ICodecAPI。
        var winner = candidates.FirstOrDefault(c => bestDesc.StartsWith(c.Name, StringComparison.Ordinal));
        if (winner is not null)
        {
            var mode = bestDesc.EndsWith("TwoD", StringComparison.Ordinal) ? InputMode.TwoD : InputMode.Memory;
            var kf = KeyframeProbe(winner, mode, W, H, manager);
            Console.WriteLine("关键帧探测：每帧 NAL 类型 = " + string.Join(",", kf));
        }
    }

    /// <summary>
    /// 枚举候选时必须让 IMFActivateCollection 一直活着：
    /// 集合一旦 Dispose，里面的 IMFActivate 会变成失效指针，
    /// 之后再 ActivateObject 直接 NullReferenceException（这里踩过一次）。
    /// </summary>
    private static readonly List<IDisposable> _keepAlive = new();

    private static List<Candidate> EnumerateEncoders(int W, int H)
    {
        var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 };
        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };

        var list = new List<Candidate>();
        var seen = new HashSet<string>();

        var hw = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
            (uint)EnumFlag.EnumFlagHardware, input, output);
        _keepAlive.Add(hw);
        foreach (var act in hw)
        {
            var name = act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "?";
            if (seen.Add(name)) list.Add(new Candidate(name, act, true));
        }

        var all = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
            (uint)EnumFlag.EnumFlagAll, input, output);
        _keepAlive.Add(all);
        foreach (var act in all)
        {
            var name = act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute) ?? "?";
            if (seen.Add(name)) list.Add(new Candidate(name, act, false));
        }
        return list;
    }

    private static (List<byte[]>, long) TryEncode(
        Candidate candidate, InputMode mode, int W, int H, IMFDXGIDeviceManager manager, int frames)
    {
        var sw = Stopwatch.StartNew();
        var output = new List<byte[]>();
        IMFTransform? tr = null;
        try
        {
            candidate.Activate.ActivateObject<IMFTransform>(typeof(IMFTransform).GUID, out tr).CheckError();
            if (tr is null) return (output, sw.ElapsedMilliseconds);

            tr.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();
            tr.ProcessMessage(TMessageType.MessageSetD3DManager,
                new UIntPtr(unchecked((ulong)manager.NativePointer.ToInt64())));

            using var outType = CreateType(VideoFormatGuids.H264, W, H, 30, 4_000_000);
            using var inType = CreateType(VideoFormatGuids.NV12, W, H, 30, 0);
            tr.SetOutputType(0, outType, 0);
            tr.SetInputType(0, inType, 0);
            tr.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            tr.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

            using var gen = tr.QueryInterface<IMFMediaEventGenerator>();
            var nv12 = SyntheticNv12(W, H);
            var fed = 0;

            for (var i = 0; i < frames; i++)
            {
                using var sample = CreateSample(W, H, nv12, i, mode);
                if (sample is null) return (output, sw.ElapsedMilliseconds);
                try
                {
                    tr.ProcessInput(0, sample, 0);
                    fed++;
                }
                catch
                {
                    // 输入被拒（NEED_MORE_INPUT 以外）：先尝试取出输出再继续
                }
                Drain(tr, gen, 2, output);
            }

            tr.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
            Drain(tr, gen, 600, output);
            Console.WriteLine($"    fed={fed}/{frames}");
            return (output, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            Console.WriteLine("    ex: " + ex.GetType().Name + " " + ex.Message);
            return (output, sw.ElapsedMilliseconds);
        }
        finally
        {
            try { tr?.ProcessMessage(TMessageType.MessageNotifyEndOfStream, UIntPtr.Zero); } catch { }
            tr?.Dispose();
        }
    }

    private static IMFSample? CreateSample(int W, int H, byte[] nv12, int index, InputMode mode)
    {
        var sample = MediaFactory.MFCreateSample();
        IMFMediaBuffer buffer;
        try
        {
            if (mode == InputMode.TwoD)
            {
                buffer = MediaFactory.MFCreate2DMediaBuffer(W, H, FourCcNv12, false);
                using var buf2d = buffer.QueryInterface<IMF2DBuffer>();
                buf2d.Lock2D(out var scanline, out var pitch);
                try
                {
                    // Y 平面 H 行 + UV 平面 H/2 行；2D buffer 的 pitch 可能大于宽度，必须逐行拷
                    for (var y = 0; y < H; y++)
                        Marshal.Copy(nv12, y * W, IntPtr.Add(scanline, y * pitch), W);
                    var uvOffset = pitch * H;
                    for (var y = 0; y < H / 2; y++)
                        Marshal.Copy(nv12, W * H + y * W, IntPtr.Add(scanline, uvOffset + y * pitch), W);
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
            Console.WriteLine("    创建样本失败：" + ex.GetType().Name + " " + ex.Message);
            sample.Dispose();
            return null;
        }
    }

    private const int FourCcNv12 = 0x3231564E; // 'NV12'

    /// <summary>在第 5 帧打「不连续」标记，验证能否强制出 IDR。</summary>
    private static List<string> KeyframeProbe(Candidate candidate, InputMode mode, int W, int H, IMFDXGIDeviceManager manager)
    {
        var result = new List<string>();
        IMFTransform? tr = null;
        try
        {
            candidate.Activate.ActivateObject<IMFTransform>(typeof(IMFTransform).GUID, out tr).CheckError();
            if (tr is null) return result;
            tr.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();
            tr.ProcessMessage(TMessageType.MessageSetD3DManager,
                new UIntPtr(unchecked((ulong)manager.NativePointer.ToInt64())));
            using var outType = CreateType(VideoFormatGuids.H264, W, H, 30, 4_000_000);
            using var inType = CreateType(VideoFormatGuids.NV12, W, H, 30, 0);
            tr.SetOutputType(0, outType, 0);
            tr.SetInputType(0, inType, 0);
            tr.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
            tr.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);
            using var gen = tr.QueryInterface<IMFMediaEventGenerator>();

            var nv12 = SyntheticNv12(W, H);
            for (var i = 0; i < 8; i++)
            {
                using var sample = CreateSample(W, H, nv12, i, mode);
                if (sample is null) break;
                if (i == 4)
                {
                    sample.Set(SampleAttributeKeys.Discontinuity, 1u);
                    sample.Set(SampleAttributeKeys.CleanPoint, 1u);
                }
                try { tr.ProcessInput(0, sample, 0); } catch { }
                var outs = new List<byte[]>();
                Drain(tr, gen, i == 4 ? 80 : 10, outs);
                foreach (var o in outs) result.Add(DescribeNals(o));
            }
            tr.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
            var tail = new List<byte[]>();
            Drain(tr, gen, 300, tail);
            foreach (var o in tail) result.Add(DescribeNals(o));
        }
        catch (Exception ex) { Console.WriteLine("关键帧探测异常：" + ex.Message); }
        finally { tr?.Dispose(); }
        return result;
    }

    /// <summary>列出 Annex B 码流里的 NAL 类型，IDR（5）出现即说明关键帧生效。</summary>
    private static string DescribeNals(byte[] data)
    {
        var types = new List<int>();
        for (var i = 0; i + 4 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
            if (i + 3 < data.Length) types.Add(data[i + 3] & 0x1F);
            i += 2;
        }
        // 只保留类型 1/5/7/8，读起来更清楚
        var key = types.Where(t => t is 1 or 5 or 7 or 8).Distinct().OrderBy(t => t).ToArray();
        return string.Join("+", key);
    }

    /// <summary>
    /// 非阻塞抽包：异步 MFT 靠事件驱动，同步 MFT 直接能 ProcessOutput。
    /// 两种都试，任何一边失败都只当「暂时没有」继续等。
    /// </summary>
    private static void Drain(IMFTransform tr, IMFMediaEventGenerator gen, int ms, List<byte[]> sink)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            var idle = true;
            try
            {
                using var _ = gen.GetEvent(1); // 只为消费事件队列；NO_WAIT
            }
            catch
            {
                // 没有事件是常态
            }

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
                }
                finally
                {
                    odb.Sample.Dispose();
                }
            }

            if (idle) Thread.Sleep(1);
        }
    }

    /// <summary>合成 NV12：Y 渐变 + UV 常量，足够让编码器识别为有效画面。</summary>
    private static byte[] SyntheticNv12(int W, int H)
    {
        var nv12 = new byte[W * H * 3 / 2];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
                nv12[y * W + x] = (byte)((x + y) % 256);
        for (var i = W * H; i < nv12.Length; i++) nv12[i] = 128;
        return nv12;
    }

    private static void Decode(List<byte[]> samples, int W, int H)
    {
        Console.WriteLine("--- OpenH264 ---");
        try
        {
            using var dec = new H264Decoder();
            dec.Initialize();
            var rgb = new RgbImage(ImageFormat.Bgra, W, H);
            var okCount = 0;
            foreach (var s in samples)
                if (dec.Decode(s, 0, s.Length, true, out _, ref rgb)) okCount++;
            Console.WriteLine($"decoded={okCount}/{samples.Count} {rgb.Width}x{rgb.Height} stride={rgb.Stride}");
        }
        catch (Exception ex) { Console.WriteLine("decode ex: " + ex.Message); }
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
        if (bitrate > 0) mt.Set(MediaTypeAttributeKeys.AvgBitrate, (uint)bitrate).CheckError();
        return mt;
    }
}
