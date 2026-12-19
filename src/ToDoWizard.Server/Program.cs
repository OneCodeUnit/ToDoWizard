using System.Net;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using ToDoWizard.Server;
using ToDoWizard.Sync;

var migrate = args.Contains("--migrate", StringComparer.Ordinal);
var rotateJournals = args.Contains("--rotate-journal-epochs", StringComparer.Ordinal);
var builder = WebApplication.CreateBuilder(args.Where(arg => arg is not ("--migrate" or "--rotate-journal-epochs")).ToArray());
builder.Services.AddDbContext<ServerDb>((services, options) => options.UseNpgsql(
    services.GetRequiredService<IConfiguration>().GetConnectionString("PostgreSql")
    ?? throw new InvalidOperationException("Set ConnectionStrings__PostgreSql.")));
builder.Services.AddIdentityCore<IdentityUser<Guid>>(options =>
{
    options.Password.RequiredLength = 12;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
}).AddEntityFrameworkStores<ServerDb>().AddSignInManager();
builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddCookie(IdentityConstants.ApplicationScheme, options =>
    {
        options.Cookie.Name = "__Host-TDW.Session";
        options.Cookie.Path = "/";
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.HttpOnly = true;
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = false;
        options.Events.OnValidatePrincipal = AuthApi.ValidateSessionAsync;
        options.Events.OnRedirectToLogin = context => Api.Error(401, "unauthorized").ExecuteAsync(context.HttpContext);
        options.Events.OnRedirectToAccessDenied = context => Api.Error(403, "forbidden").ExecuteAsync(context.HttpContext);
    });
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.Name = "__Host-TDW.Csrf";
    options.Cookie.Path = "/";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.HttpOnly = true;
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (rejection, _) =>
    {
        rejection.HttpContext.Response.Headers.RetryAfter = "60";
        await Api.Error(429, "rate_limited").ExecuteAsync(rejection.HttpContext);
    };
    options.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 12,
            Window = TimeSpan.FromMinutes(1),
        }));
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNameCaseInsensitive = false;
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
    options.SerializerOptions.AllowDuplicateProperties = false;
    options.SerializerOptions.Converters.Add(new DecimalInt64Converter());
});
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = SyncProtocol.MaxBodyBytes);

var protection = builder.Services.AddDataProtection().SetApplicationName("ToDoWizard.Server");
if (builder.Configuration["Session:KeyDirectory"] is { Length: > 0 } keyDirectory)
{
    protection.PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
}
if (builder.Configuration["ReverseProxy:KnownProxy"] is { Length: > 0 } proxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        options.KnownProxies.Add(IPAddress.Parse(proxy));
    });
}
builder.Services.AddHealthChecks().AddCheck<DatabaseHealthCheck>("postgresql");

var app = builder.Build();
if (migrate || rotateJournals)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ServerDb>();
    if (migrate) await db.Database.MigrateAsync();
    if (rotateJournals) await JournalMaintenance.RotateAfterRestoreAsync(db);
    return;
}

app.UseForwardedHeaders();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    SuppressDiagnosticsCallback = _ => true,
    ExceptionHandler = async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        app.Logger.LogError("Request failed with {ExceptionType}. Trace {TraceId}",
            exception?.GetType().Name, context.TraceIdentifier);
        context.Response.Headers.CacheControl = "no-store";
        await Api.Error(500, "server_error").ExecuteAsync(context);
    },
});
app.Use(async (context, next) =>
{
    context.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'; base-uri 'self'; object-src 'none'";
    context.Response.Headers.XContentTypeOptions = "nosniff";
    await next(context);
});
app.UseRouting();
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api"))
    {
        await next(context);
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    if (!context.Request.IsHttps)
    {
        await Api.Error(400, "https_required").ExecuteAsync(context);
        return;
    }
    var limit = context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize
        ?? SyncProtocol.MaxBodyBytes;
    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } requestLimit)
    {
        requestLimit.MaxRequestBodySize = limit;
    }
    if (context.Request.ContentLength > limit)
    {
        await Api.Error(413, "payload_too_large").ExecuteAsync(context);
        return;
    }

    try
    {
        await next(context);
    }
    catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
    {
        var code = exception.StatusCode == 413 ? "payload_too_large" : "invalid_request";
        await Api.Error(exception.StatusCode, code).ExecuteAsync(context);
    }
});
if (builder.Configuration["Web:Root"] is { Length: > 0 } webRoot)
{
    var files = new PhysicalFileProvider(Path.GetFullPath(webRoot));
    app.Lifetime.ApplicationStopped.Register(files.Dispose);
    var contentTypes = new FileExtensionContentTypeProvider();
    contentTypes.Mappings[".wasm"] = "application/wasm";
    contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
    contentTypes.Mappings[".dat"] = "application/octet-stream";
    contentTypes.Mappings[".blat"] = "application/octet-stream";
    app.UseWhen(context => !context.Request.Path.StartsWithSegments("/api") &&
        !context.Request.Path.StartsWithSegments("/health"), site =>
        {
            site.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
            site.UseStaticFiles(new StaticFileOptions { FileProvider = files, ContentTypeProvider = contentTypes });
        });
}
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

var api = app.MapGroup("/api");
api.AddEndpointFilter(Api.ValidateCsrfAsync);
AuthApi.Map(api);
SyncApi.Map(api);
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
app.Run();

public partial class Program;
