using System.Security.Cryptography;
using RemoteDesk.Core.Protocol;
using Xunit;

namespace RemoteDesk.Core.Tests;

public class VideoPacketTests
{
    [Fact]
    public void Split_then_Assemble_in_order()
    {
        var payload = RandomNumberGenerator.GetBytes(VideoPacket.MaxFragmentPayload * 2 + 123);
        var fragments = VideoPacket.Split(VideoCodec.H264, true, 7, 2560, 1600, 12345, payload);
        Assert.Equal(3, fragments.Count);

        var assembler = new VideoFrameAssembler();
        VideoFrame? result = null;
        foreach (var f in fragments)
            result = assembler.Add(f, out _) ?? result;

        Assert.NotNull(result);
        Assert.Equal(VideoCodec.H264, result!.Codec);
        Assert.True(result.Keyframe);
        Assert.Equal(7u, result.FrameId);
        Assert.Equal(2560, result.Width);
        Assert.Equal(1600, result.Height);
        Assert.Equal(12345u, result.TimestampMs);
        Assert.Equal(payload, result.Data);
        Assert.Equal(1, assembler.CompletedFrames);
    }

    [Fact]
    public void Assembles_out_of_order_fragments()
    {
        var payload = RandomNumberGenerator.GetBytes(VideoPacket.MaxFragmentPayload * 2 + 5);
        var fragments = VideoPacket.Split(VideoCodec.H264, false, 3, 1280, 720, 1, payload);

        var assembler = new VideoFrameAssembler();
        VideoFrame? result = null;
        // 打乱顺序：2,0,1
        foreach (var i in new[] { 2, 0, 1 })
            result = assembler.Add(fragments[i], out _) ?? result;

        Assert.NotNull(result);
        Assert.Equal(payload, result!.Data);
    }

    [Fact]
    public void Missing_fragment_then_new_frame_reports_gap()
    {
        var payload = RandomNumberGenerator.GetBytes(VideoPacket.MaxFragmentPayload + 10);
        var first = VideoPacket.Split(VideoCodec.H264, true, 1, 640, 480, 1, payload);
        var second = VideoPacket.Split(VideoCodec.H264, false, 2, 640, 480, 2, payload);

        var assembler = new VideoFrameAssembler();
        // 第一帧只喂 0 号分片，缺 1 号
        Assert.Null(assembler.Add(first[0], out _));

        var gap = false;
        foreach (var f in second)
        {
            var frame = assembler.Add(f, out var g);
            gap |= g;
            if (frame is not null) Assert.Equal(2u, frame.FrameId);
        }

        Assert.True(gap);
        Assert.Equal(1, assembler.DroppedFrames);
        Assert.Equal(1, assembler.CompletedFrames);
    }

    [Fact]
    public void Non_consecutive_frame_id_reports_gap()
    {
        var payload = new byte[64];
        var f5 = VideoPacket.Split(VideoCodec.H264, true, 5, 64, 64, 1, payload);
        var f9 = VideoPacket.Split(VideoCodec.H264, false, 9, 64, 64, 2, payload);

        var assembler = new VideoFrameAssembler();
        assembler.Add(f5[0], out _);
        var frame = assembler.Add(f9[0], out var gap);

        Assert.NotNull(frame);
        Assert.True(gap);
    }

    [Fact]
    public void Late_old_frame_fragment_is_ignored()
    {
        var payload = new byte[32];
        var newer = VideoPacket.Split(VideoCodec.H264, true, 10, 64, 64, 2, payload);
        var older = VideoPacket.Split(VideoCodec.H264, false, 8, 64, 64, 1, payload);

        var assembler = new VideoFrameAssembler();
        Assert.NotNull(assembler.Add(newer[0], out _));
        Assert.Null(assembler.Add(older[0], out _));
        Assert.Equal(1, assembler.CompletedFrames);
    }

    [Fact]
    public void Malformed_fragment_is_rejected()
    {
        Assert.False(VideoPacket.TryParse(Array.Empty<byte>(), out _));
        Assert.False(VideoPacket.TryParse(new byte[] { 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, out _));
        // 合法头 + count=0
        var bad = new byte[VideoPacket.HeaderSize];
        bad[0] = 1;
        Assert.False(VideoPacket.TryParse(bad, out _));
    }

    [Fact]
    public void Fragment_header_roundtrip()
    {
        var data = new byte[] { 1, 2, 3, 4, 5 };
        var list = VideoPacket.Split(VideoCodec.Hevc, true, 42, 1920, 1080, 999, data);
        Assert.Single(list);
        Assert.True(VideoPacket.TryParse(list[0], out var frag));
        Assert.Equal(VideoCodec.Hevc, frag.Codec);
        Assert.Equal(42u, frag.FrameId);
        Assert.True(frag.Keyframe);
        Assert.Equal(1920, frag.Width);
        Assert.Equal(1080, frag.Height);
        Assert.Equal(999u, frag.TimestampMs);
        Assert.Equal(VideoPacket.HeaderSize + data.Length, list[0].Length);
        Assert.Equal(data, frag.Data);
    }
}
