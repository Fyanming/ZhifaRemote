using System.Net;
using System.Text;
using System.Text.Json;
using System.Buffers.Binary;
using System.Security.Cryptography;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Crypto;
using RemoteDesk.Core.Media;
using RemoteDesk.Core.Net;
using RemoteDesk.Core.Protocol;
using RemoteDesk.Core.Relay;
using RemoteDesk.Core.Session;
using Xunit;

namespace RemoteDesk.Core.Tests;

public class FrameCodecTests
{
    [Fact]
    public void Roundtrip_WithoutCrypto()
    {
        var payload = RandomNumberGenerator.GetBytes(1000);
        var bytes = FrameCodec.Build(FrameType.Control, 0xA1B2C3D4, 7, 3, payload);
        Assert.True(FrameCodec.TryParse(bytes, null, out var frame, out var err), err);
        Assert.NotNull(frame);
        Assert.Equal(FrameType.Control, frame!.Type);
        Assert.Equal(0xA1B2C3D4u, frame.SessionId);
        Assert.Equal(7u, frame.Seq);
        Assert.Equal((ushort)3, frame.StreamId);
        Assert.Equal(payload, frame.Payload);
    }

    [Fact]
    public void Roundtrip_WithCrypto()
    {
        var (alice, bob) = KeyPairs();
        using var a = SessionCrypto.Derive(alice.Own, bob.Pub, 42, true, alice.Salt, ReadOnlySpan<byte>.Empty);
        using var b = SessionCrypto.Derive(bob.Own, alice.Pub, 42, false, alice.Salt, ReadOnlySpan<byte>.Empty);

        var payload = RandomNumberGenerator.GetBytes(2048);
        var bytes = FrameCodec.Build(FrameType.Media, 42, 1, 0, payload, a);

        Assert.True(FrameCodec.TryParse(bytes, b, out var frame, out var err), err);
        Assert.Equal(payload, frame!.Payload);
    }

    [Fact]
    public void TamperedHeader_IsRejected()
    {
        var (alice, bob) = KeyPairs();
        using var a = SessionCrypto.Derive(alice.Own, bob.Pub, 42, true, alice.Salt, ReadOnlySpan<byte>.Empty);
        using var b = SessionCrypto.Derive(bob.Own, alice.Pub, 42, false, alice.Salt, ReadOnlySpan<byte>.Empty);

        var bytes = FrameCodec.Build(FrameType.Control, 42, 1, 0, new byte[] { 1, 2, 3 }, a);
        bytes[8] ^= 0xFF; // 篡改 seq（属于 AAD）

        Assert.False(FrameCodec.TryParse(bytes, b, out _, out var err));
        Assert.Contains("解密失败", err);
    }

    [Fact]
    public void TamperedCiphertext_IsRejected()
    {
        var (alice, bob) = KeyPairs();
        using var a = SessionCrypto.Derive(alice.Own, bob.Pub, 1, true, alice.Salt, ReadOnlySpan<byte>.Empty);
        using var b = SessionCrypto.Derive(bob.Own, alice.Pub, 1, false, alice.Salt, ReadOnlySpan<byte>.Empty);

        var bytes = FrameCodec.Build(FrameType.Control, 1, 1, 0, new byte[] { 9, 9, 9, 9 }, a);
        bytes[^1] ^= 0x01;

        Assert.False(FrameCodec.TryParse(bytes, b, out _, out _));
    }

    [Fact]
    public void EncryptedFrameWithoutKey_IsRejected()
    {
        var (alice, bob) = KeyPairs();
        using var a = SessionCrypto.Derive(alice.Own, bob.Pub, 1, true, alice.Salt, ReadOnlySpan<byte>.Empty);
        var bytes = FrameCodec.Build(FrameType.Media, 1, 1, 0, new byte[] { 1, 2 }, a);
        Assert.False(FrameCodec.TryParse(bytes, null, out _, out var err));
        Assert.Contains("尚未建立密钥", err);
    }

    [Fact]
    public void OversizePayload_Throws()
    {
        var big = new byte[70_000];
        Assert.Throws<ArgumentOutOfRangeException>(() => FrameCodec.Build(FrameType.Media, 1, 1, 0, big));
    }

    [Fact]
    public void TruncatedData_IsRejected()
    {
        Assert.False(FrameCodec.TryParse(new byte[10], null, out _, out var err));
        Assert.Contains("短于帧头", err);
    }

    /// <summary>
    /// 回归 v1.2.13 的「一直正在等待对方画面」：1080p 全量帧会产生
    /// 远大于 65507 字节的 MediaPacket，早期按 200KB 打包导致每帧都被
    /// FrameCodec.Build 拒绝。这里验证按 MaxPacketBytes 分包后，每个包
    /// （含加密开销）都能安全通过 Build + Parse 往返。
    /// </summary>
    [Fact]
    public void MediaPacket_SplitByLimit_FitsFrameCodecRoundtrip()
    {
        var (alice, bob) = KeyPairs();
        using var a = SessionCrypto.Derive(alice.Own, bob.Pub, 77, true, alice.Salt, ReadOnlySpan<byte>.Empty);
        using var b = SessionCrypto.Derive(bob.Own, alice.Pub, 77, false, alice.Salt, ReadOnlySpan<byte>.Empty);

        // 模拟 1080p 全量帧：15×9=135 块，每块塞 3KB 伪 JPEG ≈ 400KB 总量
        var blocks = new List<MediaBlock>();
        for (var i = 0; i < 135; i++)
            blocks.Add(new MediaBlock
            {
                X = (ushort)((i % 15) * 128), Y = (ushort)((i / 15) * 128),
                Width = 128, Height = 128, Quality = 65,
                Jpeg = RandomNumberGenerator.GetBytes(3072),
            });

        var packets = SplitByLimit(blocks);
        Assert.True(packets.Count > 1, "全量帧应被拆成多包");

        uint seq = 0;
        var received = 0;
        foreach (var packet in packets)
        {
            var encoded = packet.Encode();
            Assert.True(encoded.Length <= MediaPacket.MaxPacketBytes,
                $"分包 {encoded.Length} 超过 MaxPacketBytes {MediaPacket.MaxPacketBytes}");

            // 关键：加上 28 字节加密开销后仍必须满足 FrameCodec 的 u16 上限
            var frame = FrameCodec.Build(FrameType.Media, 77, ++seq, 0, encoded, a);
            Assert.True(FrameCodec.TryParse(frame, b, out var parsed, out var err), err);
            Assert.True(MediaPacket.TryDecode(parsed!.Payload, out var decoded), "解码失败");
            received += decoded!.Blocks.Count;
        }

        Assert.Equal(blocks.Count, received); // 一个块都不能丢
    }

    /// <summary>与 ScreenPipeline.BuildPackets 相同的分包算法（Core 侧镜像，便于测试）。</summary>
    private static List<MediaPacket> SplitByLimit(List<MediaBlock> blocks)
    {
        var packets = new List<MediaPacket>();
        var current = new MediaPacket();
        foreach (var block in blocks)
        {
            if (current.Blocks.Count > 0 &&
                current.EstimatedSize + 13 + block.Jpeg.Length > MediaPacket.MaxPacketBytes)
            {
                packets.Add(current);
                current = new MediaPacket();
            }
            current.Blocks.Add(block);
        }
        if (current.Blocks.Count > 0) packets.Add(current);
        return packets;
    }

    internal static (ECDiffieHellman Own, byte[] Pub, byte[] Salt) MakeParty()
    {
        var k = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (k, EcPointCodec.Export(k), RandomNumberGenerator.GetBytes(32));
    }

    internal static ((ECDiffieHellman Own, byte[] Pub, byte[] Salt) A, (ECDiffieHellman Own, byte[] Pub, byte[] Salt) B) KeyPairs()
    {
        var a = MakeParty();
        var b = MakeParty();
        return ((a.Own, a.Pub, a.Salt), (b.Own, b.Pub, a.Salt));
    }
}

public class SessionCryptoTests
{
    [Fact]
    public void BothSidesDeriveCompatibleKeys()
    {
        var a = FrameCodecTests.MakeParty();
        var b = FrameCodecTests.MakeParty();

        using var host = SessionCrypto.Derive(a.Own, b.Pub, 7, true, a.Salt, ReadOnlySpan<byte>.Empty);
        using var guest = SessionCrypto.Derive(b.Own, a.Pub, 7, false, a.Salt, ReadOnlySpan<byte>.Empty);

        var aad = new byte[16];
        var sealedBytes = host.Seal("hello"u8, aad);
        Assert.Equal("hello"u8.ToArray(), guest.Open(sealedBytes, aad));

        var back = guest.Seal("world"u8, aad);
        Assert.Equal("world"u8.ToArray(), host.Open(back, aad));

        Assert.Equal(host.VerifyKey, guest.VerifyKey);
    }

    [Fact]
    public void NoncesDoNotRepeat()
    {
        var a = FrameCodecTests.MakeParty();
        var b = FrameCodecTests.MakeParty();
        using var host = SessionCrypto.Derive(a.Own, b.Pub, 1, true, a.Salt, ReadOnlySpan<byte>.Empty);

        var seen = new HashSet<string>();
        for (var i = 0; i < 2000; i++)
        {
            var sealedBytes = host.Seal(new byte[] { 1 }, new byte[16]);
            Assert.True(seen.Add(Convert.ToHexString(sealedBytes, 0, 12)));
        }
    }

    [Fact]
    public void DifferentSessionId_ProducesDifferentKeys()
    {
        var a = FrameCodecTests.MakeParty();
        var b = FrameCodecTests.MakeParty();
        using var s1 = SessionCrypto.Derive(a.Own, b.Pub, 1, true, a.Salt, ReadOnlySpan<byte>.Empty);
        using var s2 = SessionCrypto.Derive(a.Own, b.Pub, 2, true, a.Salt, ReadOnlySpan<byte>.Empty);

        var aad = new byte[16];
        var sealedBytes = s1.Seal(new byte[] { 5, 6, 7 }, aad);
        Assert.ThrowsAny<CryptographicException>(() => s2.Open(sealedBytes, aad));
    }

    [Fact]
    public void WithPsk_UnauthorizedPeerCannotDerive()
    {
        var a = FrameCodecTests.MakeParty();
        var b = FrameCodecTests.MakeParty();
        var psk = RandomNumberGenerator.GetBytes(32);

        using var host = SessionCrypto.Derive(a.Own, b.Pub, 1, true, a.Salt, psk);
        using var noPsk = SessionCrypto.Derive(b.Own, a.Pub, 1, false, a.Salt, ReadOnlySpan<byte>.Empty);

        var aad = new byte[16];
        var sealedBytes = host.Seal(new byte[] { 1 }, aad);
        Assert.ThrowsAny<CryptographicException>(() => noPsk.Open(sealedBytes, aad));
    }
}

public class FragmentTests
{
    [Fact]
    public void SplitAndReassemble_InOrder()
    {
        var frame = RandomNumberGenerator.GetBytes(5000);
        var parts = Fragmenter.Split(9, frame);
        Assert.True(parts.Count > 1);
        Assert.All(parts, p => Assert.True(p.Length <= Fragmenter.MaxDatagram));

        var re = new Reassembler();
        byte[]? result = null;
        for (var i = 0; i < parts.Count - 1; i++) Assert.Null(re.Add(parts[i]));
        result = re.Add(parts[^1]);
        Assert.Equal(frame, result);
    }

    [Fact]
    public void Reassembles_OutOfOrder()
    {
        var frame = RandomNumberGenerator.GetBytes(3000);
        var parts = Fragmenter.Split(3, frame);
        var shuffled = parts.OrderBy(_ => RandomNumberGenerator.GetInt32(1000)).ToList();

        var re = new Reassembler();
        byte[]? result = null;
        foreach (var p in shuffled) result = re.Add(p) ?? result;
        Assert.Equal(frame, result);
    }

    [Fact]
    public void MissingFragment_NeverCompletes()
    {
        var frame = RandomNumberGenerator.GetBytes(3000);
        var parts = Fragmenter.Split(4, frame);
        var re = new Reassembler();
        for (var i = 1; i < parts.Count; i++) Assert.Null(re.Add(parts[i]));
    }

    [Fact]
    public void DuplicateFragment_IsIgnored()
    {
        var frame = RandomNumberGenerator.GetBytes(2000);
        var parts = Fragmenter.Split(5, frame);
        var re = new Reassembler();
        Assert.Null(re.Add(parts[0]));
        Assert.Null(re.Add(parts[0]));
        byte[]? result = null;
        for (var i = 1; i < parts.Count; i++) result = re.Add(parts[i]) ?? result;
        Assert.Equal(frame, result);
    }

    [Fact]
    public void GarbageDatagram_IsIgnored()
    {
        var re = new Reassembler();
        Assert.Null(re.Add(new byte[] { 1, 2 }));
        Assert.Null(re.Add(new byte[] { 1, 2, 3, 4, 0, 0, 0, 0, 9 }));
    }
}

public class ControlCodecTests
{
    [Fact]
    public void MouseMove_Roundtrip()
    {
        var ev = new InputEvent { Kind = InputEventKind.MouseMove, X = 1234, Y = 65000 };
        var bytes = ControlCodec.Encode(ev);
        Assert.Equal(5, bytes.Length);
        Assert.True(ControlCodec.TryDecode(bytes, out var decoded, out _));
        Assert.Equal(ev.X, decoded.X);
        Assert.Equal(ev.Y, decoded.Y);
        Assert.Equal(InputEventKind.MouseMove, decoded.Kind);
    }

    [Fact]
    public void MouseButton_Roundtrip()
    {
        var ev = new InputEvent
        {
            Kind = InputEventKind.MouseButtonDown, Button = MouseButtonKind.Right, X = 10, Y = 20,
        };
        Assert.True(ControlCodec.TryDecode(ControlCodec.Encode(ev), out var d, out _));
        Assert.Equal(InputEventKind.MouseButtonDown, d.Kind);
        Assert.Equal(MouseButtonKind.Right, d.Button);
    }

    [Fact]
    public void KeyEvent_Roundtrip()
    {
        var ev = new InputEvent
        {
            Kind = InputEventKind.KeyDown, VirtualKey = 0x41, ScanCode = 0x1E, Modifiers = 0b10,
        };
        Assert.True(ControlCodec.TryDecode(ControlCodec.Encode(ev), out var d, out _));
        Assert.Equal((ushort)0x41, d.VirtualKey);
        Assert.Equal((ushort)0x1E, d.ScanCode);
        Assert.Equal((byte)0b10, d.Modifiers);
        Assert.Equal(InputEventKind.KeyDown, d.Kind);
    }

    [Fact]
    public void Wheel_NegativeDelta_Roundtrip()
    {
        var ev = new InputEvent { Kind = InputEventKind.MouseWheel, WheelDelta = -240, X = 1, Y = 2 };
        Assert.True(ControlCodec.TryDecode(ControlCodec.Encode(ev), out var d, out _));
        Assert.Equal((short)-240, d.WheelDelta);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1919, 65535)]
    public void Normalize_HitsEndpoints(int pixel, int expected)
    {
        Assert.Equal(expected, ControlCodec.Normalize(pixel, 1920));
    }

    [Fact]
    public void Normalize_MidpointIsNearHalf()
    {
        var v = ControlCodec.Normalize(960, 1920);
        Assert.InRange(v, 32000, 33500);
    }

    [Fact]
    public void Normalize_ThenDenormalize_IsStable()
    {
        for (var px = 0; px < 1920; px += 37)
        {
            var norm = ControlCodec.Normalize(px, 1920);
            var back = ControlCodec.Denormalize(norm, 1920);
            Assert.InRange(Math.Abs(back - px), 0, 1);
        }
    }

    [Fact]
    public void Capabilities_RoundtripBits()
    {
        var bytes = ControlCodec.Capabilities(Capability.Screen | Capability.Terminal);
        var flags = (Capability)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(1));
        Assert.True(flags.HasFlag(Capability.Screen));
        Assert.True(flags.HasFlag(Capability.Terminal));
        Assert.False(flags.HasFlag(Capability.Files));
    }
}

public class MediaPacketTests
{
    [Fact]
    public void Roundtrip_MultipleBlocks()
    {
        var packet = new MediaPacket { TimestampMs = 123456 };
        packet.Blocks.Add(new MediaBlock { X = 0, Y = 0, Width = 128, Height = 128, Quality = 70, Jpeg = new byte[] { 1, 2, 3 } });
        packet.Blocks.Add(new MediaBlock { X = 128, Y = 0, Width = 64, Height = 32, Quality = 55, Jpeg = new byte[] { 9 } });

        var bytes = packet.Encode();
        Assert.True(MediaPacket.TryDecode(bytes, out var decoded));
        Assert.Equal(2, decoded!.Blocks.Count);
        Assert.Equal(123456u, decoded.TimestampMs);
        Assert.Equal((ushort)0, decoded.Blocks[0].X);
        Assert.Equal((ushort)128, decoded.Blocks[1].X);
        Assert.Equal(new byte[] { 9 }, decoded.Blocks[1].Jpeg);
    }

    [Fact]
    public void TruncatedPacket_IsRejected()
    {
        var packet = new MediaPacket();
        packet.Blocks.Add(new MediaBlock { Width = 8, Height = 8, Jpeg = new byte[100] });
        var bytes = packet.Encode();
        Assert.False(MediaPacket.TryDecode(bytes.AsSpan(0, bytes.Length - 10), out _));
    }

    [Fact]
    public void FrameDimensions_Roundtrip()
    {
        var packet = new MediaPacket
        {
            TimestampMs = 999,
            FrameWidth = 1920,
            FrameHeight = 1080,
        };
        packet.Blocks.Add(new MediaBlock { X = 128, Y = 0, Width = 128, Height = 128, Jpeg = new byte[] { 7, 8 } });

        var bytes = packet.Encode();
        Assert.True(MediaPacket.TryDecode(bytes, out var decoded));
        Assert.Equal((ushort)1920, decoded!.FrameWidth);
        Assert.Equal((ushort)1080, decoded.FrameHeight);
        Assert.Single(decoded.Blocks);
    }

    [Fact]
    public void OldPacket_WithoutDimensions_DecodesToZero()
    {
        // 老端发的包：timestamp 之后没有 4 字节画面尺寸。
        // 手工构造一个「无尺寸尾」的包，验证新端仍可解析且尺寸回退为 0。
        var old = new MediaPacket { TimestampMs = 42 };
        old.Blocks.Add(new MediaBlock { X = 0, Y = 0, Width = 64, Height = 64, Jpeg = new byte[] { 1, 2, 3 } });
        // 尺寸都是 0，Encode 不会写尾部 4 字节，等价于老端发出的包。
        var oldBytes = old.Encode();

        Assert.True(MediaPacket.TryDecode(oldBytes, out var decoded));
        Assert.Equal((ushort)0, decoded!.FrameWidth);
        Assert.Equal((ushort)0, decoded.FrameHeight);
        Assert.Equal(42u, decoded.TimestampMs);
        Assert.Single(decoded.Blocks);
    }
}

public class BlockDifferTests
{
    private static byte[] Solid(int w, int h, byte value)
    {
        var buf = new byte[w * h * 4];
        Array.Fill(buf, value);
        return buf;
    }

    [Fact]
    public void FirstFrame_IsFullyDirty()
    {
        var differ = new BlockDiffer(128);
        var dirty = differ.Diff(Solid(300, 200, 10), 300, 200);
        Assert.Equal(3 * 2, dirty.Count); // 300/128↑=3 列，200/128↑=2 行
        Assert.Equal(128, dirty[0].Width);
        Assert.Equal(44, dirty[^1].Width); // 最后一列只有 300-256=44 像素
    }

    [Fact]
    public void UnchangedFrame_ProducesNothing()
    {
        var differ = new BlockDiffer(128);
        var buf = Solid(256, 256, 10);
        differ.Diff(buf, 256, 256);
        Assert.Empty(differ.Diff(buf, 256, 256));
    }

    [Fact]
    public void SingleChangedBlock_IsDetected()
    {
        var differ = new BlockDiffer(128);
        var buf = Solid(256, 256, 0);
        differ.Diff(buf, 256, 256);

        // 只改第二块（x=128..255, y=0..127）里的一个像素
        var stride = 256 * 4;
        buf[0 * stride + 200 * 4] = 255;
        var dirty = differ.Diff(buf, 256, 256);

        Assert.Single(dirty);
        Assert.Equal(128, dirty[0].X);
        Assert.Equal(0, dirty[0].Y);
    }

    [Fact]
    public void Resize_ForcesFullRedraw()
    {
        var differ = new BlockDiffer(128);
        differ.Diff(Solid(256, 256, 1), 256, 256);
        var dirty = differ.Diff(Solid(128, 128, 1), 128, 128);
        Assert.Single(dirty);
    }

    [Fact]
    public void Crop_ExtractsSubRect()
    {
        var w = 8;
        var buf = new byte[w * 2 * 4];
        for (var i = 0; i < buf.Length; i++) buf[i] = (byte)i;

        var cropped = BlockDiffer.Crop(buf, w * 4, 2, 0, 2, 2);
        Assert.Equal(2 * 2 * 4, cropped.Length);
        Assert.Equal(buf[2 * 4], cropped[0]);
        Assert.Equal(buf[w * 4 + 2 * 4], cropped[8]);
    }

    /// <summary>4 路并行哈希（v1.2.39）必须保持 FNV 的雪崩性：任意一处像素变化都要改变哈希，
    /// 否则 4K 全屏差分会漏掉小变化（如单行文字光标），表现为"画面不刷新"。</summary>
    [Fact]
    public void HashBlock_AnySingleByteChange_ChangesHash()
    {
        const int w = 128, h = 128;
        var buf = new byte[w * h * 4];
        new Random(7).NextBytes(buf);
        var baseHash = BlockDiffer.HashBlock(buf, w * 4, 0, 0, w, h);

        // 覆盖首行、中间行、末行，以及 4 条 lane 各自负责的字节位置
        foreach (var (x, y) in new[] { (0, 0), (3, 0), (8, 5), (19, 40), (64, 64), (127, 127) })
        {
            var idx = y * w * 4 + x * 4;
            var old = buf[idx];
            buf[idx] = (byte)(old ^ 0xFF);
            Assert.NotEqual(baseHash, BlockDiffer.HashBlock(buf, w * 4, 0, 0, w, h));
            buf[idx] = old;
        }
    }

    [Fact]
    public void HashBlock_IdenticalBuffers_SameHash()
    {
        const int w = 96, h = 48;
        var a = new byte[w * h * 4];
        var b = new byte[w * h * 4];
        new Random(11).NextBytes(a);
        a.CopyTo(b, 0);
        Assert.Equal(BlockDiffer.HashBlock(a, w * 4, 0, 0, w, h),
                     BlockDiffer.HashBlock(b, w * 4, 0, 0, w, h));
    }
}

public class CryptoUtilTests
{
    [Fact]
    public void Base64Url_Roundtrip()
    {
        var data = RandomNumberGenerator.GetBytes(65);
        var text = Base64Url.Encode(data);
        Assert.DoesNotContain('+', text);
        Assert.DoesNotContain('/', text);
        Assert.DoesNotContain('=', text);
        Assert.Equal(data, Base64Url.Decode(text));
    }

    [Fact]
    public void EcPoint_PackUnpack_Roundtrip()
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var raw = EcPointCodec.Export(ecdh);
        Assert.Equal(65, raw.Length);
        Assert.Equal(0x04, raw[0]);

        using var imported = EcPointCodec.ImportECDiffieHellman(raw);
        Assert.Equal(raw, EcPointCodec.Export(imported));
    }

    [Fact]
    public void Ecdsa_SignVerify_RejectsWrongData()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var data = "handshake"u8.ToArray();
        var sig = EcPointCodec.Sign(key, data);
        Assert.Equal(64, sig.Length);
        Assert.True(EcPointCodec.Verify(key, data, sig));
        Assert.False(EcPointCodec.Verify(key, "handshakf"u8.ToArray(), sig));

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(EcPointCodec.Verify(other, data, sig));
    }

    [Fact]
    public void DeviceIdentity_ExportImport_KeepsKeys()
    {
        var identity = DeviceIdentity.Create();
        var json = identity.ExportJson();
        var restored = DeviceIdentity.FromJson(json);
        Assert.Equal(identity.DeviceId, restored.DeviceId);
        Assert.Equal(identity.SignPublicRaw, restored.SignPublicRaw);
        Assert.Equal(identity.EcdhPublicRaw, restored.EcdhPublicRaw);
    }
}

public class HandshakeTests
{
    [Fact]
    public void Hello_Roundtrip()
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var eph = RandomNumberGenerator.GetBytes(65);
        eph[0] = 0x04;
        var sign = RandomNumberGenerator.GetBytes(65);
        sign[0] = 0x04;
        var sig = RandomNumberGenerator.GetBytes(64);

        var bytes = Handshake.BuildHello(Handshake.RoleGuest, nonce, eph, sign, sig, "grant-token");
        var parsed = Handshake.ParseHello(bytes);

        Assert.Equal(Handshake.RoleGuest, parsed.Role);
        Assert.Equal(nonce, parsed.Nonce);
        Assert.Equal(eph, parsed.EphPub);
        Assert.Equal(sign, parsed.SignPub);
        Assert.Equal(sig, parsed.Signature);
        Assert.Equal("grant-token", parsed.GrantToken);
    }

    [Fact]
    public void Hello_WithoutGrant_HasNullToken()
    {
        var parsed = Handshake.ParseHello(Handshake.BuildHello(
            Handshake.RoleHost, new byte[32], new byte[65], new byte[65], new byte[64], null));
        Assert.Null(parsed.GrantToken);
    }

    [Fact]
    public void Ack_Roundtrip()
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var eph = RandomNumberGenerator.GetBytes(65);
        var sig = RandomNumberGenerator.GetBytes(64);
        var parsed = Handshake.ParseAck(Handshake.BuildAck(Handshake.RoleHost, nonce, eph, sig));
        Assert.Equal(Handshake.RoleHost, parsed.Role);
        Assert.Equal(nonce, parsed.Nonce);
        Assert.Equal(eph, parsed.EphPub);
        Assert.Equal(sig, parsed.Signature);
    }

    [Fact]
    public void Finish_VerifiesOnlyWithSameInputs()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var a = RandomNumberGenerator.GetBytes(32);
        var b = RandomNumberGenerator.GetBytes(32);

        var mac1 = Handshake.ComputeFinishHmac(key, a, b, 100);
        var mac2 = Handshake.ComputeFinishHmac(key, a, b, 100);
        var mac3 = Handshake.ComputeFinishHmac(key, b, a, 100);
        var mac4 = Handshake.ComputeFinishHmac(key, a, b, 101);

        Assert.Equal(mac1, mac2);
        Assert.NotEqual(mac1, mac3);
        Assert.NotEqual(mac1, mac4);
    }
}

public class IdentityScopeTests
{
    [Fact]
    public void SameAccount_IsStable()
    {
        var a = IdentityScope.FileName("https://a.example.com", "user-123");
        var b = IdentityScope.FileName("https://a.example.com", "user-123");
        Assert.Equal(a, b);
        Assert.StartsWith("identity-", a);
        Assert.EndsWith(".dat", a);
    }

    [Fact]
    public void DifferentAccounts_GetDifferentFiles()
    {
        var a = IdentityScope.FileName("https://a.example.com", "user-123");
        var b = IdentityScope.FileName("https://a.example.com", "user-456");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void DifferentServers_SameAccount_GetDifferentFiles()
    {
        var a = IdentityScope.FileName("https://a.example.com", "user-123");
        var b = IdentityScope.FileName("https://b.example.com", "user-123");
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void TrailingSlash_DoesNotChangeScope()
    {
        var a = IdentityScope.FileName("https://a.example.com", "user-123");
        var b = IdentityScope.FileName("https://a.example.com/", "user-123");
        Assert.Equal(a, b);
    }

    [Fact]
    public void EmptyAccount_FallsBackToLegacyIdentity()
    {
        Assert.Equal(IdentityScope.LegacyFileName, IdentityScope.FileName("https://a.example.com", null));
        Assert.Equal(IdentityScope.LegacyFileName, IdentityScope.FileName("https://a.example.com", "   "));
    }

    [Fact]
    public void FileName_ContainsOnlySafeChars()
    {
        // 账号 id 或服务器地址里的非法文件名字符不能泄漏到文件名里
        var name = IdentityScope.FileName("https://a.example.com/some path?x=1", "user/with\\chars:*?");
        Assert.Matches(@"^identity-[0-9a-f]{16}\.dat$", name);
    }
}

public class PunchTests
{
    private const uint MagicCookie = 0x2112A442;

    /// <summary>构造一个 Binding Success Response，带 XOR-MAPPED-ADDRESS(IPv4)。</summary>
    private static byte[] BuildXorMappedResponse(byte[] ip, ushort port, bool xor = true, bool includeMapped = false)
    {
        var attrs = new List<byte>();
        // XOR-MAPPED-ADDRESS（RFC 5389 §15.2）: type(2)=0x0020 len(2)=8 rsv(1)=0 family(1)=1 xor-port(2) xor-ip(4)
        var magic = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(magic, MagicCookie);
        ushort encPort = xor ? (ushort)(port ^ (ushort)(MagicCookie >> 16)) : port;
        byte[] encIp = xor
            ? ip.Select((b, i) => (byte)(b ^ magic[i])).ToArray()
            : ip.ToArray();
        void PutAttr(ushort type, byte[] value)
        {
            attrs.AddRange(BitConverter.GetBytes(type).Reverse());
            attrs.AddRange(BitConverter.GetBytes((ushort)value.Length).Reverse());
            attrs.AddRange(value);
            while (attrs.Count % 4 != 0) attrs.Add(0); // 4 字节对齐
        }
        var xorVal = new byte[8];
        xorVal[1] = 1; // 族在第二字节；第一字节是保留位
        BinaryPrimitives.WriteUInt16BigEndian(xorVal.AsSpan(2, 2), encPort);
        encIp.CopyTo(xorVal, 4);
        if (includeMapped)
        {
            var mapped = new byte[8];
            mapped[1] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(2, 2), port);
            ip.CopyTo(mapped, 4);
            PutAttr(0x0001, mapped);
        }
        PutAttr(0x0020, xorVal);

        var msg = new byte[20 + attrs.Count];
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(0, 2), 0x0101); // BindingSuccess
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)attrs.Count);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), MagicCookie);
        // txid 12 字节，填 0 即可（Parse 不校验 txid）
        attrs.CopyTo(msg, 20);
        return msg;
    }

    [Fact]
    public void Stun_ParsesXorMappedAddress()
    {
        var ep = StunClient.Parse(
            BuildXorMappedResponse(new byte[] { 140, 143, 184, 182 }, 41302),
            System.Net.IPAddress.Any);
        Assert.NotNull(ep);
        Assert.Equal("140.143.184.182", ep!.Address.ToString());
        Assert.Equal(41302, ep.Port);
    }

    [Fact]
    public void Stun_FallsBackToMappedAddress()
    {
        // 只放一个 MAPPED-ADDRESS（无 XOR 属性），验证回退解析路径
        var mapped = new byte[8];
        mapped[1] = 1; // 族在第二字节
        BinaryPrimitives.WriteUInt16BigEndian(mapped.AsSpan(2, 2), 5000);
        new byte[] { 1, 2, 3, 4 }.CopyTo(mapped, 4);
        var msg = new byte[20 + 12];
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(0, 2), 0x0101); // BindingSuccess
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), 12);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), MagicCookie);
        // MAPPED-ADDRESS attr: type=0x0001 len=8 value(8)
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(20, 2), 0x0001);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(22, 2), 8);
        mapped.CopyTo(msg, 24);

        var ep = StunClient.Parse(msg, System.Net.IPAddress.Any);
        Assert.NotNull(ep);
        Assert.Equal("1.2.3.4", ep!.Address.ToString());
        Assert.Equal(5000, ep.Port);
    }

    /// <summary>
    /// 线上真实回应（被控端 → 47.114.87.165:3478，原样抓包，仅 txid 无关紧要）。
    /// 旧解析器对它返回 null：把保留位当成了「族」。这条测试用的不是手造的报文，
    /// 以后再有人把格式记错，这里会立刻红。
    /// </summary>
    [Fact]
    public void Stun_ParsesRealCapturedResponse()
    {
        var wire = Convert.FromHexString(
            "010100442112A442DA5F9FE04E5BA54FA689BDDD002000080001287006A88979" +
            "000100080001096227BA2D3B802B000800010D962F7257A5802200127564702D70756E63682D7374756E2F312E3000008028000471BDDB56");

        var ep = StunClient.Parse(wire, System.Net.IPAddress.Any);

        Assert.NotNull(ep);
        Assert.Equal("39.186.45.59", ep!.Address.ToString());
        Assert.Equal(2402, ep.Port);
    }

    [Fact]
    public void Stun_RejectsMalformedResponse()
    {
        Assert.Null(StunClient.Parse(new byte[10], System.Net.IPAddress.Any)); // 太短
        var bad = BuildXorMappedResponse(new byte[] { 1, 2, 3, 4 }, 1234);
        bad[0] = 0x00; bad[1] = 0x01; // big-endian 0x0001 = BindingRequest，非 Success
        Assert.Null(StunClient.Parse(bad, System.Net.IPAddress.Any));
    }

    [Fact]
    public void Candidate_EndpointFormatsCorrectly()
    {
        var c = new IceCandidate("140.143.184.182", 41302, "srflx");
        Assert.Equal("140.143.184.182:41302", c.Endpoint);
    }

    [Fact]
    public void CandidateCodec_BuildAndParseRoundtrip()
    {
        var candidates = new[]
        {
            new IceCandidate("140.143.184.182", 41302, "srflx"),
            new IceCandidate("192.168.1.10", 54321, "host"),
        };
        var offer = CandidateCodec.BuildOffer(candidates);
        var json = System.Text.Json.JsonSerializer.SerializeToElement(offer);
        var parsed = CandidateCodec.Parse(json);
        Assert.Equal(2, parsed.Count);
        Assert.Contains(parsed, c => c.Ip == "140.143.184.182" && c.Port == 41302 && c.Kind == "srflx");
        Assert.Contains(parsed, c => c.Ip == "192.168.1.10" && c.Port == 54321 && c.Kind == "host");
    }

    [Fact]
    public void CandidateCodec_IgnoresMalformedEntries()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            "{\"type\":\"punch-offer\",\"candidates\":[{\"ip\":\"1.2.3.4\",\"port\":1234},{\"ip\":\"bad\"},{\"port\":9}]}");
        var parsed = CandidateCodec.Parse(doc.RootElement);
        Assert.Single(parsed);
        Assert.Equal("1.2.3.4", parsed[0].Ip);
    }

    /// <summary>
    /// 回归锁：客户端用的信令 kind 必须在服务端 SIGNAL_KINDS 白名单内。
    /// 历史版本用 punch-offer/punch-answer（不在白名单），服务端回 bad_kind 丢弃，
    /// 候选永远交换不了 → "每次打洞必失败"。这条测试让同样的错误无法再次合入。
    /// </summary>
    [Fact]
    public void SignalKinds_AreInServerWhitelist()
    {
        Assert.Contains(CandidateCodec.KindOffer, CandidateCodec.ServerAllowedKinds);
        Assert.Contains(CandidateCodec.KindAnswer, CandidateCodec.ServerAllowedKinds);
        Assert.Equal("offer", CandidateCodec.KindOffer);
        Assert.Equal("answer", CandidateCodec.KindAnswer);
    }
}

public class MouseStateTests
{
    /// <summary>
    /// 拖拽卡死的纠偏依赖位掩码与控制码都稳定：这条测试锁住"1 左 / 2 右 / 4 中 / 8 X1 / 16 X2"。
    /// 改了任何一位都会让被控端抬起错误的按钮，代价是用户"点一下鼠标弹两个菜单"。
    /// </summary>
    [Fact]
    public void ButtonBits_AreStable()
    {
        Assert.Equal(1, ControlCodec.ButtonBit(MouseButtonKind.Left));
        Assert.Equal(2, ControlCodec.ButtonBit(MouseButtonKind.Right));
        Assert.Equal(4, ControlCodec.ButtonBit(MouseButtonKind.Middle));
        Assert.Equal(8, ControlCodec.ButtonBit(MouseButtonKind.X1));
        Assert.Equal(16, ControlCodec.ButtonBit(MouseButtonKind.X2));
    }

    [Fact]
    public void MouseState_EncodesCodeAndMask()
    {
        var payload = ControlCodec.MouseState(0b101);
        Assert.Equal((byte)ControlCode.MouseState, payload[0]);
        Assert.Equal(5, payload[1]);
    }
}

public class CursorFrameTests
{
    /// <summary>
    /// 光标位置编解码必须无损。这里特意用了负坐标（多显示器时另一块屏在左/上方）
    /// 和 65535 级的尺寸，防止有人把 int 改成 uint 或 ushort 截断。
    /// </summary>
    [Fact]
    public void Cursor_RoundTrips_PositionAndSize()
    {
        var icon = new byte[] { 1, 2, 3, 4, 5 };
        var payload = ControlCodec.Cursor(-1920, -1080, 48, 48, visible: true, icon);

        Assert.True(ControlCodec.TryDecodeCursor(payload, out var frame));
        Assert.Equal(-1920, frame.X);
        Assert.Equal(-1080, frame.Y);
        Assert.Equal((ushort)48, frame.Width);
        Assert.Equal((ushort)48, frame.Height);
        Assert.True(frame.Visible);
        Assert.Equal(icon, frame.IconPng);
    }

    /// <summary>隐藏帧不带图标，解析后图标必须是 null，控制端据此保留/清除箭头。</summary>
    [Fact]
    public void Cursor_HiddenFrame_HasNoIcon()
    {
        var payload = ControlCodec.Cursor(0, 0, 0, 0, visible: false, null);
        Assert.True(ControlCodec.TryDecodeCursor(payload, out var frame));
        Assert.False(frame.Visible);
        Assert.Null(frame.IconPng);
    }

    /// <summary>不带图标的位置帧只有 14 字节——这是"90Hz 满屏飞不吃带宽"的硬约束。</summary>
    [Fact]
    public void Cursor_PositionOnlyFrame_Is14Bytes()
    {
        var payload = ControlCodec.Cursor(100, 200, 32, 32, true, null);
        Assert.Equal(14, payload.Length);
    }

    /// <summary>v1.2.37：光标帧带热点（控制端本地预测光标位置要对齐箭头尖端），带图标/不带图标两种布局都要解得对。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cursor_WithHotspot_Roundtrip(bool withIcon)
    {
        byte[]? icon = withIcon ? new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5 } : null;
        var payload = ControlCodec.Cursor(10, 20, 48, 48, true, icon, 6, 9);

        Assert.True(ControlCodec.TryDecodeCursor(payload, out var frame));
        Assert.Equal(10, frame.X);
        Assert.Equal((ushort)48, frame.Width);
        Assert.Equal(icon, frame.IconPng);
        Assert.Equal(6, frame.HotX);
        Assert.Equal(9, frame.HotY);
        // 2 字节热点：位置帧 14 → 16 字节
        Assert.Equal(withIcon ? 18 + icon!.Length + 2 : 16, payload.Length);
    }

    /// <summary>老端发来的帧没有热点：解析成 -1，控制端按 0,0 兜底，不能解出垃圾值。</summary>
    [Fact]
    public void Cursor_OldFrameWithoutHotspot_DecodesMinusOne()
    {
        var payload = ControlCodec.Cursor(1, 2, 32, 32, true, null);
        Assert.True(ControlCodec.TryDecodeCursor(payload, out var frame));
        Assert.Equal(-1, frame.HotX);
        Assert.Equal(-1, frame.HotY);
    }

    /// <summary>热点字节被截掉时，位置与图标仍照常解析，热点按"没有"处理。</summary>
    [Fact]
    public void Cursor_TruncatedHotspot_KeepsPositionDropsHotspot()
    {
        var icon = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var payload = ControlCodec.Cursor(10, 20, 32, 32, true, icon, 3, 4);
        var truncated = payload.AsSpan(0, payload.Length - 2).ToArray();
        Assert.True(ControlCodec.TryDecodeCursor(truncated, out var frame));
        Assert.Equal(10, frame.X);
        Assert.Equal(icon, frame.IconPng);
        Assert.Equal(-1, frame.HotX);
    }

    /// <summary>
    /// 图标数据被截断时，位置仍要照常解析、只是图标当没有——
    /// 这是刻意的容错：图标丢了 700ms 后会兜底重发，但位置丢了光标就真的卡住了。
    /// 半包 PNG 绝不能让 UI 线程拿到去解码（会解出畸形图标），所以 IconPng 必须是 null。
    /// </summary>
    [Fact]
    public void Cursor_TruncatedIcon_KeepsPositionDropsIcon()
    {
        var payload = ControlCodec.Cursor(10, 20, 32, 32, true, new byte[] { 1, 2, 3 });
        var truncated = payload.AsSpan(0, payload.Length - 2).ToArray();
        Assert.True(ControlCodec.TryDecodeCursor(truncated, out var frame));
        Assert.Equal(10, frame.X);
        Assert.Equal(20, frame.Y);
        Assert.Null(frame.IconPng);
    }

    /// <summary>连头部都不完整的帧必须被拒绝，不能解出垃圾坐标。</summary>
    [Fact]
    public void Cursor_TruncatedHeader_IsRejected()
    {
        Assert.False(ControlCodec.TryDecodeCursor(new byte[] { (byte)ControlCode.Cursor, 1, 2, 3 }, out _));
    }
}

public class LanDiscoveryTests
{
    /// <summary>发现报文往返必须无损——设备码端口 nonce 一个都不能错，否则同网段死活连不上。</summary>
    [Fact]
    public void LanProtocol_RoundTrips_ProbeAndReply()
    {
        var nonce = new byte[] { 0x11, 0x22, 0x33, 0x44 };
        var probe = LanProtocol.Build(LanProtocol.TypeProbe, "bc985a9880cf63c21562d0635454bb21", 54321, nonce);

        Assert.Equal(LanProtocol.PacketSize, probe.Length);
        Assert.True(LanProtocol.TryParse(probe, out var msg));
        Assert.Equal(LanProtocol.TypeProbe, msg.Type);
        Assert.Equal("bc985a9880cf63c21562d0635454bb21", msg.DeviceId);
        Assert.Equal(54321, msg.MediaPort);
        Assert.Equal(nonce, msg.Nonce);

        var reply = LanProtocol.Build(LanProtocol.TypeReply, "bc985a9880cf63c21562d0635454bb21", 54322, nonce);
        Assert.True(LanProtocol.TryParse(reply, out var r));
        Assert.Equal(LanProtocol.TypeReply, r.Type);
        Assert.Equal(54322, r.MediaPort);
    }

    /// <summary>端口用大端写、且定长 49 字节：短包/垃圾包必须被拒，不能让半包骗过发现逻辑。</summary>
    [Fact]
    public void LanProtocol_Rejects_TruncatedAndGarbage()
    {
        var probe = LanProtocol.Build(LanProtocol.TypeProbe, "device", 5000, new byte[4]);
        Assert.False(LanProtocol.TryParse(probe.AsSpan(0, probe.Length - 1), out _));

        var garbage = new byte[LanProtocol.PacketSize];
        Array.Fill(garbage, (byte)0xFF);
        Assert.False(LanProtocol.TryParse(garbage, out _));
    }

    /// <summary>
    /// 两个不同设备码的 probe 不能互相应答——这是"局域网里有多台被控端"时
    /// 不错连的关键：guest 只认目标 deviceId，host 只回找自己的 probe。
    /// </summary>
    [Fact]
    public void LanProtocol_Distinguishes_DeviceIds()
    {
        var a = LanProtocol.Build(LanProtocol.TypeProbe, "aaaa", 5000, new byte[4]);
        var b = LanProtocol.Build(LanProtocol.TypeProbe, "bbbb", 6000, new byte[4]);
        Assert.True(LanProtocol.TryParse(a, out var ma));
        Assert.True(LanProtocol.TryParse(b, out var mb));
        Assert.NotEqual(ma.DeviceId, mb.DeviceId);
        Assert.Equal("aaaa", ma.DeviceId);
        Assert.Equal("bbbb", mb.DeviceId);
    }

    /// <summary>nonce 必须在应答里原样带回，guest 靠它过滤上一轮遗留的广播包。</summary>
    [Fact]
    public void LanProtocol_Nonce_RoundTrips()
    {
        var nonce = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var reply = LanProtocol.Build(LanProtocol.TypeReply, "d", 1234, nonce);
        Assert.True(LanProtocol.TryParse(reply, out var msg));
        Assert.True(msg.Nonce.AsSpan().SequenceEqual(nonce));
    }
}

/// <summary>
/// 回归：握手期（密钥尚未派生）提前到达的加密帧必须静默丢弃，不能判死会话。
/// 线上「每次打洞必失败 / 握手超时」的连锁根因之一——guest 一进中继房间就被
/// FlushPendingBinary 补发的媒体帧，或打洞 UDP 抢跑的帧撞上还没完成的握手。
/// </summary>
public sealed class HandshakeRaceTests
{
    private sealed class FakeUdp : IUdpDataChannel
    {
        public bool IsActive => true;
        public event Action<byte[]>? FrameReceived;
        public event Action<bool>? StateChanged;
        public Task SendFrameAsync(byte[] frame, CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Emit(byte[] frame) => FrameReceived?.Invoke(frame);
    }

    private static byte[] EncryptedFrame()
    {
        var header = new FrameHeader
        {
            Version = FrameHeader.CurrentVersion,
            Type = FrameType.Media,
            Flags = FrameHeader.HeaderFlags.Encrypted,
            SessionId = 0x12345678,
            Seq = 1,
            PayloadLength = 4,
        };
        var frame = new byte[FrameHeader.Size + 4];
        header.Write(frame);
        return frame;
    }

    [Fact]
    public async Task EncryptedFrameBeforeKeyDerived_IsIgnored_NotFatal()
    {
        var relay = new RelayClient(new CertificateTrust("/nonexistent-pin-for-handshake-test"),
            _ => throw new NotSupportedException("本测试不会连接中继"));
        var session = new RemoteSession(relay, new SessionOptions
        {
            IsHost = false,
            Identity = DeviceIdentity.Create(),
            ExpectedHostSignPub = "unused-in-this-test",
        });

        var failed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Failed += e => failed.TrySetResult(e.Message);

        var udp = new FakeUdp();
        session.Attach();
        session.AttachUdpChannel(udp);

        // 握手还没开始（_crypto 为 null），先来一帧加密媒体帧。
        // 旧代码会在这里 Failed「收到加密帧但本端尚未建立密钥」，把会话判死；
        // 正确行为是静默丢弃，等握手走完、密钥派生后自然能解开后续帧。
        udp.Emit(EncryptedFrame());

        var winner = await Task.WhenAny(failed.Task, Task.Delay(300));
        Assert.NotSame(failed.Task, winner); // 没有触发 Failed
        Assert.NotEqual(SessionState.Failed, session.State);

        await session.DisposeAsync();
        await udp.DisposeAsync();
        await relay.DisposeAsync();
    }
}

/// <summary>
/// 对称 NAT（被控端）↔ 锥形 NAT（控制端）打洞回归。
///
/// 用本机回环 + 一个「陌生端口」的裸 socket 模拟对称 NAT：它发往本端的源端口
/// 与候选表里的端口不同。旧实现只往候选表里的端口回发，对端永远收不到包。
/// </summary>
public class SymmetricNatPunchTests
{
    private static readonly byte[] Magic = { 0xD1, 0x5A, 0x3C, 0x7E, 0xA9, 0x04, 0xB2, 0x6F };

    private static async Task<UdpHoleChannel> NewChannelAsync()
    {
        var ch = new UdpHoleChannel();
        await ch.PrepareLanAsync(); // 只要 Bind 出一个本地端口即可；有没有内网地址不影响回环测试
        return ch;
    }

    private static IceCandidate Loopback(UdpHoleChannel ch, int port, string kind = "srflx")
        => new("127.0.0.1", port, kind);

    [Fact]
    public void PredictPorts_IsOrdered_UpFirstAndExcludesBase()
    {
        var ports = UdpHoleChannel.PredictPorts(5000, 4, 2);

        Assert.Equal(new[] { 5001, 5002, 5003, 5004, 4999, 4998 }, ports);
        Assert.DoesNotContain(5000, ports);
    }

    [Fact]
    public void PredictPorts_ClampsAtBoundary()
    {
        Assert.DoesNotContain(ushort.MaxValue + 1, UdpHoleChannel.PredictPorts(ushort.MaxValue, 4, 2));
        // 顶部越界的 +1..+4 全部丢弃，只剩向下的 65534、65533
        Assert.Equal(new[] { ushort.MaxValue - 1, ushort.MaxValue - 2 }, UdpHoleChannel.PredictPorts(ushort.MaxValue, 4, 2));
        Assert.All(UdpHoleChannel.PredictPorts(1, 4, 8), p => Assert.InRange(p, 1, ushort.MaxValue));
    }

    [Fact]
    public void CandidateCodec_CarriesNatType_AndToleratesMissingField()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(
            CandidateCodec.BuildOffer(new[] { new IceCandidate("1.2.3.4", 5000, "srflx") }, nat: UdpHoleChannel.NatSymmetric));
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        Assert.Equal(UdpHoleChannel.NatSymmetric, CandidateCodec.ReadNat(doc.RootElement));
        Assert.Single(CandidateCodec.Parse(doc.RootElement));

        // 老端不带 nat 字段 / 非法值：一律按 unknown，不能抛
        using var legacy = System.Text.Json.JsonDocument.Parse("""{"type":"offer","candidates":[]}""");
        Assert.Equal(UdpHoleChannel.NatUnknown, CandidateCodec.ReadNat(legacy.RootElement));
        using var junk = System.Text.Json.JsonDocument.Parse("""{"type":"offer","nat":"weird"}""");
        Assert.Equal(UdpHoleChannel.NatUnknown, CandidateCodec.ReadNat(junk.RootElement));
    }

    [Fact]
    public void LatencyProbe_Roundtrip()
    {
        var ping = ControlCodec.LatencyProbe(false, 0x1122334455667788UL);
        Assert.Equal(10, ping.Length);
        Assert.True(ControlCodec.TryDecodeLatencyProbe(ping, out var pong, out var token));
        Assert.False(pong);
        Assert.Equal(0x1122334455667788UL, token);

        var reply = ControlCodec.LatencyProbe(true, 42);
        Assert.True(ControlCodec.TryDecodeLatencyProbe(reply, out pong, out token));
        Assert.True(pong);
        Assert.Equal(42UL, token);

        Assert.False(ControlCodec.TryDecodeLatencyProbe(new byte[9], out _, out _));
    }

    [Fact]
    public void HostNotice_Roundtrip()
    {
        // 被控端 → 控制端的「为什么操控不了」。中文必须原样往返，原因码不能串。
        const string text = "无法操控：被控端前台窗口「啵卜远程」是管理员权限，系统已拦截远程输入。";
        var blocked = ControlCodec.HostNotice(ControlCodec.HostNoticeReason.ForegroundElevated, text);
        Assert.Equal((byte)ControlCode.HostNotice, blocked[0]);
        Assert.True(ControlCodec.TryDecodeHostNotice(blocked, out var reason, out var decoded));
        Assert.Equal(ControlCodec.HostNoticeReason.ForegroundElevated, reason);
        Assert.Equal(text, decoded);

        var secure = ControlCodec.HostNotice(ControlCodec.HostNoticeReason.SecureDesktop, "锁屏");
        Assert.True(ControlCodec.TryDecodeHostNotice(secure, out reason, out decoded));
        Assert.Equal(ControlCodec.HostNoticeReason.SecureDesktop, reason);
        Assert.Equal("锁屏", decoded);

        var ok = ControlCodec.HostNotice(ControlCodec.HostNoticeReason.Ok, "");
        Assert.True(ControlCodec.TryDecodeHostNotice(ok, out reason, out decoded));
        Assert.Equal(ControlCodec.HostNoticeReason.Ok, reason);
        Assert.Equal("", decoded);

        // 超长文本按字符截断：不能切出半个汉字（解码后会出现替换符）
        var longText = new string('汉', 500);
        var cut = ControlCodec.HostNotice(ControlCodec.HostNoticeReason.ForegroundElevated, longText);
        Assert.True(ControlCodec.TryDecodeHostNotice(cut, out _, out decoded));
        Assert.Equal(200, decoded.Length);
        Assert.DoesNotContain("\uFFFD", decoded);

        // 残帧 / 别的控制码不能被误认
        Assert.False(ControlCodec.TryDecodeHostNotice(new byte[] { (byte)ControlCode.HostNotice }, out _, out _));
        Assert.False(ControlCodec.TryDecodeHostNotice(ControlCodec.MouseState(0), out _, out _));
    }

    [Fact]
    public void HostNotice_IsNotMistakenForInput()
    {
        // 会话层的 default 分支把「不是已知控制码」的帧当输入事件去解。
        // 通知帧首字节是 0x1B，万一被当成输入，被控端会凭空注入一次按键。
        var notice = ControlCodec.HostNotice(ControlCodec.HostNoticeReason.ForegroundElevated, "x");
        Assert.False(ControlCodec.TryDecode(notice, out _, out _));
    }

    [Fact]
    public async Task Loopback_BothSidesBecomeActive_AndFramesFlow()
    {
        var a = await NewChannelAsync();
        var b = await NewChannelAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var pa = a.PunchAsync(new[] { Loopback(b, b.LocalPort, "host") }, cts.Token);
            var pb = b.PunchAsync(new[] { Loopback(a, a.LocalPort, "host") }, cts.Token);

            Assert.True(await pa);
            Assert.True(await pb);
            Assert.True(a.IsActive);
            Assert.True(b.IsActive);

            var got = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            b.FrameReceived += f => got.TrySetResult(f);
            var frame = new byte[3000];
            await a.SendFrameAsync(frame, cts.Token); // 跨多个 MTU，走分片重组
            Assert.Equal(frame, await got.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }
    }

    /// <summary>
    /// 核心：对端从一个候选表里没有的端口打来探针（对称 NAT 的典型表现）。
    /// 本端必须立刻锁定该端口并回 ACK；对端收到 ACK 后回 ACK，本端进入 Active。
    /// </summary>
    [Fact]
    public async Task UnknownSourceProbe_IsPinnedAndAcked_ThenBothConfirmed()
    {
        var me = await NewChannelAsync();
        // 「对端」：一个绑在陌生端口上的裸 socket，模拟对称 NAT 分配出的新映射
        using var peer = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        peer.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var peerPort = ((System.Net.IPEndPoint)peer.LocalEndPoint!).Port;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            // 本端只知道一个「没人监听」的 srflx 端口——就像对称 NAT 的 STUN 端口
            using var nobody = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            nobody.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            var deadPort = ((System.Net.IPEndPoint)nobody.LocalEndPoint!).Port;

            var punch = me.PunchAsync(new[] { Loopback(me, deadPort) }, cts.Token, peerNat: UdpHoleChannel.NatSymmetric);

            // 对端开始往本端打探针（源端口 peerPort，本端候选表里没有）
            var buf = new byte[64];
            var deadline = DateTime.UtcNow.AddSeconds(6);
            byte[]? ack = null;
            while (ack is null && DateTime.UtcNow < deadline)
            {
                peer.SendTo(Magic, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, me.LocalPort));
                if (peer.Poll(200_000, System.Net.Sockets.SelectMode.SelectRead))
                {
                    System.Net.EndPoint from = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                    var n = peer.ReceiveFrom(buf, ref from);
                    if (n == Magic.Length + 1 && buf[..Magic.Length].AsSpan().SequenceEqual(Magic) && buf[Magic.Length] == 0x01)
                        ack = buf[..n];
                }
            }

            Assert.NotNull(ack); // 学到即回：不用等 15 秒保活
            Assert.Equal($"127.0.0.1:{peerPort}", me.RemoteEndpoint); // 锁定的是实际端口，不是候选表里的

            Assert.False(me.IsActive); // 只通了一半：对端还没确认看见我们，不能切媒体

            peer.SendTo(ack, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, me.LocalPort)); // 对端：我也看见你了
            Assert.True(await punch.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.True(me.IsActive);
        }
        finally
        {
            await me.DisposeAsync();
        }
    }

    /// <summary>
    /// 端口预测：对端实际端口是 srflx 端口 +3，且对端**不主动**打过来。
    /// 本端按「对端为对称 NAT」把 S+1..S+64 打一遍，命中后对端回 ACK，本端锁定并激活。
    /// </summary>
    [Fact]
    public async Task PortPrediction_HitsSymmetricPeerMapping_WithoutInboundProbe()
    {
        // 回环端口由系统随机分配，不保证「真实端口 = 基准 +N」。多分配几轮，
        // 凑出一对 delta 落在预测范围内的端口，保证下面的断言真的被执行到。
        System.Net.Sockets.Socket? sym = null, nobody = null;
        var basePort = 0;
        var realPort = 0;
        for (var attempt = 0; attempt < 200 && sym is null; attempt++)
        {
            var s1 = NewUdp();
            var s2 = NewUdp();
            var p1 = ((System.Net.IPEndPoint)s1.LocalEndPoint!).Port;
            var p2 = ((System.Net.IPEndPoint)s2.LocalEndPoint!).Port;
            if (p2 - p1 is >= 1 and <= UdpHoleChannel.PredictUpSpan)
            {
                // 对称 NAT 顺序分配：实际映射端口 = srflx 端口 + delta
                nobody = s1;         // 候选表里的 srflx 端口（较小，没人应答）
                sym = s2;            // 对端真实端口（较大）
                basePort = p1;
                realPort = p2;
            }
            else
            {
                s1.Dispose();
                s2.Dispose();
            }
        }
        try
        {
            if (sym is null || nobody is null) return; // 极端环境凑不出，跳过

            var me = await NewChannelAsync();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var punch = me.PunchAsync(new[] { Loopback(me, basePort) }, cts.Token, peerNat: UdpHoleChannel.NatSymmetric);

                // 模拟一个「只回包、不主动发包」的对称 NAT 对端：收到任何包就回 ACK
                var buf = new byte[64];
                var deadline = DateTime.UtcNow.AddSeconds(9);
                while (!me.IsActive && DateTime.UtcNow < deadline)
                {
                    if (sym.Poll(200_000, System.Net.Sockets.SelectMode.SelectRead))
                    {
                        System.Net.EndPoint from = new System.Net.IPEndPoint(System.Net.IPAddress.Any, 0);
                        sym.ReceiveFrom(buf, ref from);
                        sym.SendTo(Magic.Concat(new byte[] { 0x01 }).ToArray(), from);
                    }
                }

                Assert.True(await punch.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal($"127.0.0.1:{realPort}", me.RemoteEndpoint);
            }
            finally
            {
                await me.DisposeAsync();
            }
        }
        finally
        {
            sym?.Dispose();
            nobody?.Dispose();
        }
    }

    private static System.Net.Sockets.Socket NewUdp()
    {
        var s = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
        s.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        return s;
    }
}

/// <summary>
/// 打洞信令：控制端加房重试。
/// 用本机 HttpListener 起一个最小 WebSocket 服务端，模拟真实服务器的行为——
/// 被控端还没建房时回 {"type":"error","payload":{"code":"room_not_found"}}，之后才回 room.joined。
/// </summary>
public class PunchSignalJoinTests : IAsyncLifetime
{
    private HttpListener _listener = null!;
    private string _baseUrl = "";

    public async Task InitializeAsync()
    {
        _listener = new HttpListener();
        var port = 0;
        // 找一个空闲端口
        using (var probe = new System.Net.Sockets.Socket(
                   System.Net.Sockets.AddressFamily.InterNetwork,
                   System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp))
        {
            probe.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            port = ((System.Net.IPEndPoint)probe.LocalEndPoint!).Port;
        }
        _baseUrl = $"http://127.0.0.1:{port}/";
        _listener.Prefixes.Add(_baseUrl);
        _listener.Start();
        await Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { _listener.Stop(); _listener.Close(); } catch { }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 跑一轮服务端：对前 notFoundTimes 次 room.join 回 room_not_found，之后回 room.joined。
    /// 返回的 Task 在「发出 room.joined」时完成，结果是总共收到几次加房请求。
    /// </summary>
    private Task<int> ServeAsync(int notFoundTimes)
    {
        var joinedAt = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task.Run(async () =>
        {
            var joins = 0;
            while (!joinedAt.Task.IsCompleted)
            {
                var ctx = await _listener.GetContextAsync();
                using var ws = (await ctx.AcceptWebSocketAsync(null)).WebSocket;
                var buf = new byte[8192];
                while (ws.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                    if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                    using var doc = JsonDocument.Parse(buf.AsMemory(0, r.Count));
                    var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type != "room.join") continue;
                    Interlocked.Increment(ref joins);
                    string reply;
                    if (joins <= notFoundTimes)
                        reply = """{"type":"error","payload":{"code":"room_not_found","message":"房间不存在或已关闭"}}""";
                    else
                        reply = """{"type":"room.joined","payload":{"roomId":"x"}}""";
                    await ws.SendAsync(Encoding.UTF8.GetBytes(reply), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                    if (joins > notFoundTimes) joinedAt.TrySetResult(joins);
                }
            }
        });
        return joinedAt.Task;
    }

    private static PunchSignalClient NewClient() => new(new CertificateTrust(Path.Combine(Path.GetTempPath(), "rd-test-" + Guid.NewGuid().ToString("N"), "pin")));

    [Fact]
    public async Task Guest_RetriesJoin_UntilHostCreatesRoom()
    {
        var server = ServeAsync(notFoundTimes: 2); // 被控端要等到第 3 次加房才建好房间
        var client = NewClient();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await client.ConnectAsync(_baseUrl.Replace("http://", "ws://") + "ws", "tok", "abcdef1234567890", "guest",
                "device-1", "tester", CancellationToken.None);

            Assert.Equal("abcdef1234567890", client.RoomId);
            Assert.Equal(3, await server.WaitAsync(TimeSpan.FromSeconds(5))); // 两次失败 + 一次成功
            Assert.True(sw.ElapsedMilliseconds > 900, "应当等过重试间隔，而不是立刻成功");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task Guest_GivesUp_WhenRoomNeverAppears()
    {
        var never = ServeAsync(notFoundTimes: int.MaxValue);
        var client = NewClient();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.ConnectAsync(_baseUrl.Replace("http://", "ws://") + "ws", "tok", "abcdef1234567890", "guest",
                    "device-1", "tester", cts.Token));
        }
        finally
        {
            try { await client.DisposeAsync(); } catch { }
        }
    }
}

/// <summary>
/// 端口映射帧（v1.2.46）：协议是自定义的，编解码必须锁住——
/// 它跨进程/跨版本传输，字段错一位就是「连上了但一个字节都转发不对」。
/// </summary>
public class PortForwardCodecTests
{
    [Fact]
    public void Open_RoundTripsPort()
    {
        var payload = PortForwardCodec.Open(3389);
        Assert.True(PortForwardCodec.TryParse(payload, out var msg));
        Assert.Equal(PortForwardOp.Open, msg.Op);
        Assert.Equal(3389, msg.TargetPort);
    }

    [Fact]
    public void OpenFail_CarriesReasonAndUtf8Message()
    {
        var payload = PortForwardCodec.OpenFail(PortForwardFailure.PortNotAllowed, "被控端不允许端口 3389");
        Assert.True(PortForwardCodec.TryParse(payload, out var msg));
        Assert.Equal(PortForwardOp.OpenFail, msg.Op);
        Assert.Equal(PortForwardFailure.PortNotAllowed, msg.FailureReason);
        Assert.Contains("3389", msg.Message);
    }

    [Fact]
    public void Data_PreservesEveryByte()
    {
        var body = new byte[4096];
        for (var i = 0; i < body.Length; i++) body[i] = (byte)(i * 31);
        var payload = PortForwardCodec.Data(body);
        Assert.True(PortForwardCodec.TryParse(payload, out var msg));
        Assert.Equal(PortForwardOp.Data, msg.Op);
        Assert.Equal(body, msg.Data);
    }

    [Fact]
    public void Close_And_OpenOk_AreOneByte()
    {
        Assert.True(PortForwardCodec.TryParse(PortForwardCodec.Close(), out var close));
        Assert.Equal(PortForwardOp.Close, close.Op);
        Assert.True(PortForwardCodec.TryParse(PortForwardCodec.OpenOk(), out var ok));
        Assert.Equal(PortForwardOp.OpenOk, ok.Op);
    }

    [Fact]
    public void UnknownOrTruncatedPayload_IsRejected()
    {
        Assert.False(PortForwardCodec.TryParse(Array.Empty<byte>(), out _));
        Assert.False(PortForwardCodec.TryParse(new byte[] { 0x7F }, out _));
        Assert.False(PortForwardCodec.TryParse(new byte[] { (byte)PortForwardOp.Open, 0x01 }, out _)); // 缺端口
        Assert.False(PortForwardCodec.TryParse(new byte[] { (byte)PortForwardOp.OpenFail }, out _));    // 缺原因码
    }

    [Fact]
    public void FrameType_ValueIsStable()
    {
        // 线协议：新增类型只能往后加，值一旦发布不可改
        Assert.Equal(8, (int)RemoteDesk.Core.Protocol.FrameType.PortForward);
        Assert.Equal(16, (int)RemoteDesk.Core.Protocol.Capability.PortForward);
    }
}

