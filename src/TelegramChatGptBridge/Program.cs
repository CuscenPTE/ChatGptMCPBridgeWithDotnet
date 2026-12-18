using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge;
using TelegramChatGptBridge.Configuration;
using TelegramChatGptBridge.Mcp;
using TelegramChatGptBridge.Security;
using TelegramChatGptBridge.Storage;
using TelegramChatGptBridge.Telegram;
using TelegramChatGptBridge.Workers;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false).AddEnvironmentVariables();
builder.Services.AddOptions<BridgeOptions>().BindConfiguration("Bridge").PostConfigure(o =>
{
    o.Validate(builder.Environment.IsDevelopment());
    o.DataDirectory = Path.GetFullPath(o.DataDirectory, builder.Environment.ContentRootPath);
}).ValidateOnStart();
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 256 * 1024);
var protection = builder.Services.AddDataProtection().SetApplicationName("TelegramChatGptBridge");
if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
builder.Services.AddOptions<KeyManagementOptions>().Configure<IOptions<BridgeOptions>, ILoggerFactory>((o, bridge, logging) =>
    o.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(Path.Combine(bridge.Value.DataDirectory, "keys")), logging));
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<BridgeStore>();
builder.Services.AddSingleton<BridgeService>();
builder.Services.AddSingleton<ICallbackClient, SafeCallbackClient>();
builder.Services.AddSingleton<ITelegramClient, TelegramClient>();
builder.Services.AddSingleton<DeliveryProcessor>();
builder.Services.AddHostedService<DeliveryWorker>();

builder.Services.AddAuthentication("BridgeAuthentication")
    .AddPolicyScheme("BridgeAuthentication", null, o => o.ForwardDefaultSelector = context =>
        context.RequestServices.GetRequiredService<IOptions<BridgeOptions>>().Value.AuthenticationMode == "Development"
            ? "LocalDevelopment" : JwtBearerDefaults.AuthenticationScheme)
    .AddScheme<AuthenticationSchemeOptions, LocalDevelopmentAuthentication>("LocalDevelopment", _ => { })
    .AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme).Configure<IOptions<BridgeOptions>>((o, bridge) =>
{
        var bridgeSettings = bridge.Value;
        o.Authority = bridgeSettings.Auth0Authority;
        o.Audience = bridgeSettings.Auth0Audience;
        o.RequireHttpsMetadata = true;
        o.MapInboundClaims = false;
        o.TokenValidationParameters.ValidAlgorithms = ["RS256"];
        o.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        o.Events = new JwtBearerEvents { OnChallenge = async context =>
        {
            context.HandleResponse();
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{bridgeSettings.PublicBaseUrl}/.well-known/oauth-protected-resource/mcp\", scope=\"{BridgeIdentity.Scope}\"";
            await context.Response.WriteAsJsonAsync(new { error = "unauthorized" });
        } };
});
builder.Services.AddAuthorization(o => o.AddPolicy("BridgeOwner", policy => policy.RequireAuthenticatedUser().RequireAssertion(context =>
{
    var bridgeSettings = ((HttpContext)context.Resource!).RequestServices.GetRequiredService<IOptions<BridgeOptions>>().Value;
    return context.User.FindFirstValue("sub") == (bridgeSettings.AuthenticationMode == "Development" ? "local-developer" : bridgeSettings.AllowedSubject)
        && context.User.FindAll("scope").SelectMany(c => c.Value.Split(' ')).Contains(BridgeIdentity.Scope);
})));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddFixedWindowLimiter("telegram", limiter => { limiter.PermitLimit = 60; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
    o.AddFixedWindowLimiter("mcp", limiter => { limiter.PermitLimit = 120; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
});
builder.Services.AddMcpServer(McpEventsExtension.Configure)
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<TelegramTools>()
    .WithMessageFilters(filters => filters.AddOutgoingFilter(next => (context, ct) => McpEventsExtension.AdvertiseEvents(context, next, ct)));

var app = builder.Build();
var settings = app.Services.GetRequiredService<IOptions<BridgeOptions>>().Value;
app.UseExceptionHandler(handler => handler.Run(async context =>
{
    context.Response.StatusCode = 500;
    await context.Response.WriteAsJsonAsync(new { error = "internal_error" });
}));
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
// Advertised URLs are fixed in configuration, so forwarded-header trust is unnecessary.
app.Use(async (context, next) =>
{
    if (settings.AuthenticationMode == "Development" && context.Request.Path.StartsWithSegments("/telegram"))
    {
        var host = context.Request.Host.Host;
        if (host is not ("localhost" or "127.0.0.1" or "[::1]")) { context.Response.StatusCode = 403; return; }
    }
    if (context.Request.Headers.TryGetValue("Origin", out var origin)
        && origin != settings.PublicBaseUrl && origin != $"{context.Request.Scheme}://{context.Request.Host}")
    { context.Response.StatusCode = 403; return; }
    await next(context);
});
app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "telegram-chatgpt-bridge",
    mode = settings.AuthenticationOnly ? "authentication-only" : "telegram" }));
object Metadata() => new { resource = settings.Auth0Audience,
    authorization_servers = new[] { settings.Auth0Authority.TrimEnd('/') + "/" },
    scopes_supported = new[] { BridgeIdentity.Scope }, bearer_methods_supported = new[] { "header" } };
app.MapGet("/.well-known/oauth-protected-resource", () => settings.AuthenticationMode == "Auth0" ? Results.Json(Metadata()) : Results.NotFound());
app.MapGet("/.well-known/oauth-protected-resource/mcp", () => settings.AuthenticationMode == "Auth0" ? Results.Json(Metadata()) : Results.NotFound());
app.MapPost("/telegram/webhook", (HttpContext context, TelegramUpdate update, BridgeService bridge) =>
{
    if (settings.AuthenticationOnly) return Results.NotFound();
    if (!BridgeIdentity.SecretEquals(context.Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString(), settings.TelegramWebhookSecret))
        return Results.Unauthorized();
    bridge.Receive(update);
    return Results.Ok(new { ok = true });
}).RequireRateLimiting("telegram");
app.MapMcp("/mcp").RequireAuthorization("BridgeOwner").RequireRateLimiting("mcp");
app.Run();

public partial class Program;
