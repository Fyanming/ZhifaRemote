using PaperAxe.Server.Data;
using PaperAxe.Server.Models;
using PaperAxe.Server.Security;

namespace PaperAxe.Server.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/api/health", () => Results.Ok(new { status = "ok", time = DateTimeOffset.UtcNow }));

        app.MapPost("/api/auth/register", async (RegisterRequest request, AccountStore store, TokenService tokens) =>
        {
            var username = Normalize(request.Username);
            if (!IsValidUsername(username))
            {
                return Results.BadRequest(new ErrorResponse("用户名需为 3-32 位字母、数字或下划线"));
            }
            if (string.IsNullOrEmpty(request.Password) || request.Password.Length < 6)
            {
                return Results.BadRequest(new ErrorResponse("密码至少 6 位"));
            }
            if (await store.UserExistsAsync(username))
            {
                return Results.Conflict(new ErrorResponse("该用户名已被注册"));
            }

            var userId = await store.CreateUserAsync(username, PasswordHasher.Hash(request.Password));
            var device = await store.EnsureDeviceAsync(userId, NormalizeDeviceName(request.DeviceName));
            var token = tokens.Issue(userId, username);
            return Results.Ok(new AuthResponse(token, userId, username, device.DeviceCode, device.Name));
        });

        app.MapPost("/api/auth/login", async (LoginRequest request, AccountStore store, TokenService tokens) =>
        {
            var username = Normalize(request.Username);
            var user = await store.FindUserByUsernameAsync(username);
            if (user is null || !PasswordHasher.Verify(request.Password ?? "", user.PasswordHash))
            {
                return Results.Json(new ErrorResponse("用户名或密码错误"), statusCode: StatusCodes.Status401Unauthorized);
            }

            var device = await store.EnsureDeviceAsync(user.Id, NormalizeDeviceName(request.DeviceName));
            var token = tokens.Issue(user.Id, user.Username);
            return Results.Ok(new AuthResponse(token, user.Id, user.Username, device.DeviceCode, device.Name));
        });
    }

    private static string Normalize(string? value) => (value ?? "").Trim().ToLowerInvariant();

    private static string NormalizeDeviceName(string? value)
        => string.IsNullOrWhiteSpace(value) ? Environment.MachineName : value.Trim();

    private static bool IsValidUsername(string username)
        => username.Length is >= 3 and <= 32 && username.All(c => char.IsLetterOrDigit(c) || c == '_');
}
