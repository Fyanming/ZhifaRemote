using System.Net;
using System.Text;
using RemoteDesk.Core.Api;
using RemoteDesk.Core.Media;
using RemoteDesk.Core.Protocol;
using Xunit;

namespace RemoteDesk.Core.Tests;

public sealed class MediaRecoveryAndRetryTests
{
    private static MediaPacket Packet(uint group, ushort index, ushort count) => new()
    {
        FrameWidth = 1920,
        FrameHeight = 1080,
        GroupId = group,
        GroupIndex = index,
        GroupCount = count,
    };

    [Fact]
    public void MediaGroup_out_of_order_is_not_false_loss()
    {
        var tracker = new MediaFrameAssembler();
        Assert.False(tracker.Add(Packet(1, 2, 3)));
        Assert.False(tracker.Add(Packet(1, 0, 3)));
        Assert.False(tracker.Add(Packet(1, 1, 3)));
    }

    [Fact]
    public void MediaGroup_missing_packet_detected_when_next_group_starts()
    {
        var tracker = new MediaFrameAssembler();
        Assert.False(tracker.Add(Packet(1, 0, 3)));
        Assert.False(tracker.Add(Packet(1, 2, 3)));
        Assert.True(tracker.Add(Packet(2, 0, 1)));
    }

    [Fact]
    public void MediaGroup_missing_tail_detected_by_sweep()
    {
        var tracker = new MediaFrameAssembler { TimeoutMs = 20 };
        Assert.False(tracker.Add(Packet(7, 0, 2)));
        Thread.Sleep(60);
        Assert.True(tracker.Sweep());
        Assert.False(tracker.Sweep());
    }

    [Fact]
    public void MediaGroup_roundtrip_preserves_legacy_fields()
    {
        var packet = Packet(42, 1, 3);
        packet.TimestampMs = 1234;
        Assert.True(MediaPacket.TryDecode(packet.Encode(), out var decoded));
        Assert.NotNull(decoded);
        Assert.Equal(1920, decoded!.FrameWidth);
        Assert.Equal(1080, decoded.FrameHeight);
        Assert.Equal(42u, decoded.GroupId);
        Assert.Equal(1, decoded.GroupIndex);
        Assert.Equal(3, decoded.GroupCount);
    }

    [Fact]
    public async Task IssueTicket_retries_transient_network_error_on_fresh_request()
    {
        var handler = new FlakyHandler();
        var tokens = new TokenStore { AccessToken = "access", RefreshToken = "refresh" };
        using var api = new ApiClient("https://example.test", tokens, handler);
        var devices = new DeviceClient(api);

        var ticket = await devices.IssueTicketWithRetryAsync(
            "d-test", "guest", null, maxAttempts: 3,
            delay: _ => TimeSpan.Zero, ct: CancellationToken.None);

        Assert.Equal("room-1", ticket.Room);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(2, handler.Requests.Count);
        Assert.NotSame(handler.Requests[0], handler.Requests[1]);
    }

    [Fact]
    public async Task IssueTicket_does_not_retry_business_rejection()
    {
        var handler = new RejectedHandler();
        using var api = new ApiClient("https://example.test", new TokenStore(), handler);
        var devices = new DeviceClient(api);

        var ex = await Assert.ThrowsAsync<ApiException>(() => devices.IssueTicketWithRetryAsync(
            "d-test", "guest", null, maxAttempts: 4,
            delay: _ => TimeSpan.Zero, ct: CancellationToken.None));

        Assert.Equal("forbidden", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Expired_access_refresh_network_failure_keeps_refresh_token()
    {
        var handler = new RefreshNetworkFailsHandler();
        var tokens = new TokenStore
        {
            AccessToken = "old-access",
            RefreshToken = "valid-refresh",
            AccessExpiresAt = 0,
            RefreshExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        };
        using var api = new ApiClient("https://example.test", tokens, handler);
        var devices = new DeviceClient(api);

        var ex = await Assert.ThrowsAsync<ApiException>(() => devices.IssueTicketWithRetryAsync(
            "d-test", "guest", null, maxAttempts: 1, ct: CancellationToken.None));

        Assert.Equal("network_error", ex.Code);
        Assert.True(tokens.IsLoggedIn);
        Assert.Equal("valid-refresh", tokens.RefreshToken);
        Assert.Equal("old-access", tokens.AccessToken);
        Assert.Equal(1, handler.RefreshCalls);
    }

    [Fact]
    public async Task IssueTicket_does_not_retry_after_refresh_network_failure()
    {
        var handler = new RefreshNetworkFailsHandler();
        var tokens = new TokenStore
        {
            AccessToken = "old-access",
            RefreshToken = "valid-refresh",
            RefreshExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
        };
        using var api = new ApiClient("https://example.test", tokens, handler);
        var devices = new DeviceClient(api);

        await Assert.ThrowsAsync<ApiException>(() => devices.IssueTicketWithRetryAsync(
            "d-test", "guest", null, maxAttempts: 4,
            delay: _ => TimeSpan.Zero, ct: CancellationToken.None));

        Assert.Equal(1, handler.TicketCalls);
        Assert.Equal(1, handler.RefreshCalls);
    }

    private sealed class RefreshNetworkFailsHandler : HttpMessageHandler
    {
        public int RefreshCalls { get; private set; }
        public int TicketCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/auth/refresh"))
            {
                RefreshCalls++;
                throw new HttpRequestException("network down during refresh");
            }
            TicketCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"error":"unauthorized"}""",
                    Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class FlakyHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Requests.Add(request);
            if (Calls == 1) throw new HttpRequestException("connection reset");
            var json = """{"ticket":"t","room":"room-1","role":"guest","relayUrl":"wss://relay.test/ws"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class RejectedHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":"forbidden","message":"no"}""",
                    Encoding.UTF8, "application/json"),
            });
        }
    }
}
