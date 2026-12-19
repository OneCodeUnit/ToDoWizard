using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace ToDoWizard.Server;

internal readonly record struct Session(Guid UserId, Guid DeviceId, Guid Id)
{
    public const string DeviceClaim = "tdw_device";
    public const string SessionClaim = "tdw_session";

    public static bool TryRead(ClaimsPrincipal? user, out Session session)
    {
        session = default;
        if (!Guid.TryParse(user?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
            !Guid.TryParse(user?.FindFirstValue(DeviceClaim), out var deviceId) ||
            !Guid.TryParse(user?.FindFirstValue(SessionClaim), out var id))
        {
            return false;
        }
        session = new Session(userId, deviceId, id);
        return true;
    }

    public static Session Read(HttpContext http) => TryRead(http.User, out var session)
        ? session : throw new InvalidOperationException("The session must be authenticated.");
}

internal static class AuthApi
{
    internal sealed record Registration(string UserName, string Password);
    internal sealed record Login(string UserName, string Password, Guid DeviceId, string DeviceName);

    public static void Map(RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth")
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8 * 1024));
        auth.MapGet("/csrf", (HttpContext http, IAntiforgery csrf) =>
            Results.Ok(new { token = csrf.GetAndStoreTokens(http).RequestToken }));
        auth.MapPost("/register", RegisterAsync).RequireRateLimiting("auth");
        auth.MapPost("/login", LoginAsync).RequireRateLimiting("auth");
        auth.MapPost("/logout", LogoutAsync).RequireAuthorization();
        auth.MapGet("/session", ReadSessionAsync).RequireAuthorization();

        var devices = api.MapGroup("/devices").RequireAuthorization();
        devices.MapGet("", ListDevicesAsync);
        devices.MapDelete("/{id:guid}", RevokeDeviceAsync);
    }

    public static async Task ValidateSessionAsync(CookieValidatePrincipalContext context)
    {
        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<ServerDb>();
        var signIn = services.GetRequiredService<SignInManager<IdentityUser<Guid>>>();
        if (!Session.TryRead(context.Principal, out var session) ||
            await signIn.ValidateSecurityStampAsync(context.Principal) is null ||
            !await db.Devices.AnyAsync(device => device.UserId == session.UserId && device.Id == session.DeviceId &&
                device.RevokedAt == null && device.SessionId == session.Id, context.HttpContext.RequestAborted))
        {
            context.RejectPrincipal();
        }
    }

    private static async Task<IResult> RegisterAsync(Registration request, IConfiguration configuration,
        UserManager<IdentityUser<Guid>> users, ServerDb db, CancellationToken token)
    {
        if (!configuration.GetValue<bool>("Registration:Enabled"))
        {
            return Api.Error(403, "registration_closed");
        }
        if (!ValidCredentials(request.UserName, request.Password))
        {
            return Api.Error(400, "invalid_credentials");
        }

        await using var tx = await db.Database.BeginTransactionAsync(token);
        // Keep duplicate-name registration checks and creation together across server instances.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(1745375210)", token);
        var user = new IdentityUser<Guid> { Id = Guid.NewGuid(), UserName = request.UserName, LockoutEnabled = true };
        var created = await users.CreateAsync(user, request.Password);
        if (!created.Succeeded)
        {
            return Api.Error(400, "registration_rejected");
        }

        var vault = new Vault { Id = Guid.NewGuid(), UserId = user.Id, Epoch = Guid.NewGuid() };
        db.Vaults.Add(vault);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return Results.Json(new { vaultId = vault.Id }, statusCode: 201);
    }

    private static async Task<IResult> LoginAsync(Login request, UserManager<IdentityUser<Guid>> users,
        SignInManager<IdentityUser<Guid>> signIn, ServerDb db, CancellationToken token)
    {
        if (!ValidCredentials(request.UserName, request.Password) || request.DeviceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.DeviceName) || request.DeviceName.Length > 80 ||
            request.DeviceName.Any(char.IsControl))
        {
            return Api.Error(400, "invalid_request");
        }

        var user = await users.FindByNameAsync(request.UserName);
        if (user is null || !(await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true)).Succeeded)
        {
            return Api.Error(401, "invalid_credentials");
        }

        await using var tx = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Users" WHERE "Id" = {user.Id} FOR UPDATE""", token);
        var device = (await db.Devices.FromSql($"""
            SELECT * FROM "Devices" WHERE "UserId" = {user.Id} AND "Id" = {request.DeviceId} FOR UPDATE
            """).ToListAsync(token)).SingleOrDefault();
        if (device?.RevokedAt is not null)
        {
            return Api.Error(403, "device_revoked");
        }
        if (device is null)
        {
            device = new Device { UserId = user.Id, Id = request.DeviceId, Name = request.DeviceName.Trim(),
                RegisteredAt = DateTimeOffset.UtcNow };
            db.Devices.Add(device);
        }
        device.Name = request.DeviceName.Trim();
        var sessionId = Guid.NewGuid();
        device.SessionId = sessionId;
        var vaultId = await db.Vaults.Where(vault => vault.UserId == user.Id).Select(vault => vault.Id).SingleAsync(token);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);

        await signIn.SignInWithClaimsAsync(user, new AuthenticationProperties(),
            [new Claim(Session.DeviceClaim, device.Id.ToString("D")), new Claim(Session.SessionClaim, sessionId.ToString("D"))]);
        return Results.Ok(new { vaultId, deviceId = device.Id });
    }

    private static async Task<IResult> ListDevicesAsync(HttpContext http, ServerDb db, CancellationToken token)
    {
        var session = Session.Read(http);
        return Results.Ok(await db.Devices.Where(device => device.UserId == session.UserId)
            .OrderBy(device => device.RegisteredAt)
            .Select(device => new { device.Id, device.Name, device.RegisteredAt, device.RevokedAt, Current = device.Id == session.DeviceId })
            .ToListAsync(token));
    }

    private static async Task<IResult> ReadSessionAsync(HttpContext http, ServerDb db, CancellationToken token)
    {
        var session = Session.Read(http);
        var vaultId = await db.Vaults.Where(vault => vault.UserId == session.UserId)
            .Select(vault => vault.Id).SingleAsync(token);
        return Results.Ok(new { vaultId, deviceId = session.DeviceId });
    }

    private static async Task<IResult> RevokeDeviceAsync(Guid id, HttpContext http, ServerDb db, CancellationToken token)
    {
        var session = Session.Read(http);
        var now = DateTimeOffset.UtcNow;
        var updated = await db.Devices.Where(device => device.UserId == session.UserId && device.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(device => device.RevokedAt, device => device.RevokedAt ?? now)
                .SetProperty(device => device.SessionId, (Guid?)null), token);
        if (id == session.DeviceId)
        {
            await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
        return updated == 0 ? Api.Error(404, "device_not_found") : Results.NoContent();
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, ServerDb db, CancellationToken token)
    {
        var session = Session.Read(http);
        await db.Devices.Where(device => device.UserId == session.UserId && device.Id == session.DeviceId && device.SessionId == session.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(device => device.SessionId, (Guid?)null), token);
        await http.SignOutAsync(IdentityConstants.ApplicationScheme);
        return Results.NoContent();
    }

    private static bool ValidCredentials(string? userName, string? password) =>
        userName is { Length: >= 3 and <= 64 } && !string.IsNullOrWhiteSpace(userName) && !userName.Any(char.IsControl) &&
        password is { Length: >= 1 and <= 128 };
}
