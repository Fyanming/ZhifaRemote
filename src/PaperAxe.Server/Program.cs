using PaperAxe.Server;
using PaperAxe.Server.Data;
using PaperAxe.Server.Endpoints;
using PaperAxe.Server.Security;
using PaperAxe.Server.Signaling;

var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection("PaperAxe").Get<PaperAxeOptions>() ?? new PaperAxeOptions();
var databasePath = Path.IsPathRooted(options.DatabasePath)
    ? options.DatabasePath
    : Path.Combine(builder.Environment.ContentRootPath, options.DatabasePath);
var secret = Environment.GetEnvironmentVariable("PAPERAXE_TOKEN_SECRET") ?? options.TokenSecret;

builder.Services.AddSingleton(new AccountStore(databasePath));
builder.Services.AddSingleton(new TokenService(secret, options.TokenLifetimeDays));
builder.Services.AddSingleton<PeerRegistry>();
builder.Services.AddSingleton<UdpHub>();
builder.Services.AddSingleton(sp => new SignalingHub(
    sp.GetRequiredService<AccountStore>(),
    sp.GetRequiredService<PeerRegistry>(),
    sp.GetRequiredService<TokenService>(),
    options));

var app = builder.Build();

app.UseWebSockets();

app.MapAuthEndpoints();

app.Map("/ws/signal", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    var signaling = context.RequestServices.GetRequiredService<SignalingHub>();
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var session = new SignalSession(socket);
    session.MessageReceived += root => signaling.HandleAsync(session, root);
    session.Closed += () =>
    {
        signaling.OnSessionClosed(session);
        return Task.CompletedTask;
    };
    await session.RunAsync(context.RequestAborted);
});

var udpHub = app.Services.GetRequiredService<UdpHub>();
udpHub.Start(options.UdpPort);

var shutdown = new CancellationTokenSource();
app.Lifetime.ApplicationStopping.Register(() =>
{
    shutdown.Cancel();
    udpHub.Stop();
});

_ = Task.Run(async () =>
{
    while (!shutdown.IsCancellationRequested)
    {
        try
        {
            udpHub.Poll();
            await Task.Delay(15, shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            break;
        }
    }
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    var publicUdpPort = options.PublicUdpPort > 0 ? options.PublicUdpPort : options.UdpPort;
    var entry = string.IsNullOrWhiteSpace(options.PublicUdpHost)
        ? $"(与 HTTP 同域解析 :{publicUdpPort})"
        : $"{options.PublicUdpHost}:{publicUdpPort}";
    app.Logger.LogInformation("PaperAxe 服务端已就绪：HTTP {Url}，UDP 本地监听 {LocalPort}，公告 UDP 入口 {Entry}",
        string.Join(",", app.Urls), options.UdpPort, entry);
});

app.Run();
