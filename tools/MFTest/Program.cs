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
        Console.WriteLine($"===== hw H264 {W}x{H} =====");
        var device = D3D11.D3D11CreateDevice(DriverType.Hardware,
            DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
            new[] { FeatureLevel.Level_11_0, FeatureLevel.Level_10_1, FeatureLevel.Level_10_0 });
        var manager = MediaFactory.MFCreateDXGIDeviceManager();
        manager.ResetDevice(device).CheckError();
        Console.WriteLine("device=" + device.FeatureLevel);

        var input = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.NV12 };
        var output = new RegisterTypeInfo { GuidMajorType = MediaTypeGuids.Video, GuidSubtype = VideoFormatGuids.H264 };
        using var acts = MediaFactory.MFTEnumEx(TransformCategoryGuids.VideoEncoder,
            (uint)EnumFlag.EnumFlagHardware, input, output);
        var act = acts.FirstOrDefault() ?? throw new InvalidOperationException("no hw H264 encoder");
        var ar = act.ActivateObject<IMFTransform>(typeof(IMFTransform).GUID, out var t);
        ar.CheckError();
        var tr = t!;
        Console.WriteLine("encoder=" + act.GetString(TransformAttributeKeys.MftFriendlyNameAttribute));
        tr.Attributes.Set(TransformAttributeKeys.TransformAsyncUnlock, 1u).CheckError();
        var ptr = manager.NativePointer;
        tr.ProcessMessage(TMessageType.MessageSetD3DManager, new UIntPtr(unchecked((ulong)ptr.ToInt64())));

        using var outType = CreateType(VideoFormatGuids.H264, W, H, 30, 8_000_000);
        using var inType = CreateType(VideoFormatGuids.NV12, W, H, 30, 0);
        tr.SetOutputType(0, outType, 0);
        tr.SetInputType(0, inType, 0);
        tr.ProcessMessage(TMessageType.MessageNotifyBeginStreaming, UIntPtr.Zero);
        tr.ProcessMessage(TMessageType.MessageNotifyStartOfStream, UIntPtr.Zero);

        using var gen = tr.QueryInterface<IMFMediaEventGenerator>();
        var nv12 = new byte[W * H * 3 / 2];
        for (var i = 0; i < nv12.Length; i++) nv12[i] = (byte)(i % 256);
        var encoded = new List<byte[]>();
        var total = 0;
        var fed = 0;
        const int frames = 20;

        for (var i = 0; i < frames; i++)
        {
            using var buf = MediaFactory.MFCreateMemoryBuffer(nv12.Length);
            buf.Lock(out var dp, out _, out _);
            Marshal.Copy(nv12, 0, dp, nv12.Length);
            buf.Unlock();
            buf.CurrentLength = nv12.Length;
            using var sample = MediaFactory.MFCreateSample();
            sample.AddBuffer(buf);
            sample.SampleTime = i * (10_000_000L / 30);
            sample.SampleDuration = 10_000_000L / 30;

            var ok = false;
            for (var a = 0; a < 100 && !ok; a++)
            {
                try { tr.ProcessInput(0, sample, 0); ok = true; }
                catch { Pump(tr, gen, 2, encoded, ref total); }
            }
            if (ok) fed++;
            Pump(tr, gen, 8, encoded, ref total);
        }
        tr.ProcessMessage(TMessageType.MessageCommandDrain, UIntPtr.Zero);
        Pump(tr, gen, 1500, encoded, ref total);
        Console.WriteLine($"fed={fed}/{frames} samples={encoded.Count} bytes={total}");
        tr.Dispose();

        if (encoded.Count > 0) Decode(encoded, W, H);
    }

    private static int Pump(IMFTransform tr, IMFMediaEventGenerator gen, int ms, List<byte[]> sink, ref int total)
    {
        var n = 0;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            IMFMediaEvent? evt;
            try { evt = gen.GetEvent(1); } catch { Thread.Sleep(1); continue; }
            if (evt is null) { Thread.Sleep(1); continue; }
            try
            {
                if (evt.EventType == MediaEventTypes.TransformHaveOutput)
                {
                    var odb = new OutputDataBuffer();
                    var r = tr.ProcessOutput(ProcessOutputFlags.None, 1, ref odb, out _);
                    if (r.Success && odb.Sample is not null)
                    {
                        using var ob = odb.Sample.ConvertToContiguousBuffer();
                        ob.Lock(out var p, out _, out var len);
                        var data = new byte[len];
                        Marshal.Copy(p, data, 0, len);
                        ob.Unlock();
                        sink.Add(data); total += len; n++;
                        odb.Sample.Dispose();
                    }
                }
            }
            finally { evt.Dispose(); }
        }
        return n;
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
