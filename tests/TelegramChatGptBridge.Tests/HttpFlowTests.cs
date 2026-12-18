using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using TelegramChatGptBridge.Security;
using TelegramChatGptBridge.Storage;
using TelegramChatGptBridge.Telegram;
using TelegramChatGptBridge.Workers;

namespace TelegramChatGptBridge.Tests;

public sealed class HttpFlowTests
{
    [Fact]
    public async Task Authentication_only_mode_keeps_OAuth_enforced_and_blocks_Telegram_writes_without_bot_credentials()
    {
        using var app = new TestApplication(auth0: true, authenticationOnly: true);
        using var client = app.CreateClient();
        using var missing = await client.PostAsJsonAsync("/mcp", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", app.AccessToken("allowed-owner", "bridge:access"));
        var status = await Rpc(client, "tools/call", new { name = "telegram.get_linked_chat", arguments = new { } });
        Assert.True(ToolJson(status)["authentication_only"]!.GetValue<bool>());
        var write = await Rpc(client, "tools/call", new { name = "telegram.create_link_code", arguments = new { } });
        Assert.True(write["result"]!["isError"]!.GetValue<bool>());
        var subscribe = await Rpc(client, "events/subscribe", new { });
        Assert.NotNull(subscribe["error"]);
        using var webhook = await client.PostAsJsonAsync("/telegram/webhook", new { update_id = 1 });
        Assert.Equal(HttpStatusCode.NotFound, webhook.StatusCode);
        Assert.Empty(app.Telegram.Sent);
    }

    [Fact]
    public async Task Mcp_2_discovery_and_event_catalog_use_the_same_extension()
    {
        using var app = new TestApplication();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestApplication.Token);
        var discovery = await Rpc(client, "server/discover", new { }, "2026-07-28");
        Assert.NotNull(discovery["result"]?["capabilities"]?["events"]);
        var catalog = await Rpc(client, "events/list", new { }, "2026-07-28");
        Assert.Equal(BridgeService.EventName, catalog["result"]!["events"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(BridgeService.NewChatEventName, catalog["result"]!["events"]![1]!["name"]!.GetValue<string>());
        Assert.NotNull(catalog["result"]!["events"]![0]!["inputSchema"]!["properties"]!["conversation_id"]);
    }

    [Fact]
    public async Task Auth0_mode_enforces_signature_audience_subject_scope_and_publishes_discovery()
    {
        using var app = new TestApplication(auth0: true);
        using var client = app.CreateClient();
        using var metadata = await client.GetAsync("/.well-known/oauth-protected-resource/mcp");
        metadata.EnsureSuccessStatusCode();
        var resource = JsonNode.Parse(await metadata.Content.ReadAsStringAsync())!;
        Assert.Equal("https://chatmcp.cuscen.link/mcp", resource["resource"]!.GetValue<string>());
        using var missing = await client.PostAsJsonAsync("/mcp", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Contains("oauth-protected-resource/mcp", missing.Headers.WwwAuthenticate.ToString());
        client.DefaultRequestHeaders.Authorization = new("Bearer", app.AccessToken("allowed-owner", "bridge:access"));
        var tools = await Rpc(client, "tools/list", new { });
        Assert.Equal(3, tools["result"]!["tools"]!.AsArray().Count);
        foreach (var (subject, scope, audience, expected) in new[] {
            ("another-owner", "bridge:access", "https://chatmcp.cuscen.link/mcp", HttpStatusCode.Forbidden),
            ("allowed-owner", "unrelated:scope", "https://chatmcp.cuscen.link/mcp", HttpStatusCode.Forbidden),
            ("allowed-owner", "bridge:access", "https://another-api.example", HttpStatusCode.Unauthorized) })
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", app.AccessToken(subject, scope, audience));
            using var denied = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
            Assert.Equal(expected, denied.StatusCode);
        }
        var valid = app.AccessToken("allowed-owner", "bridge:access");
        var pieces = valid.Split('.');
        pieces[1] = Base64UrlEncoder.Encode("{\"sub\":\"allowed-owner\",\"scope\":\"bridge:access\"}");
        client.DefaultRequestHeaders.Authorization = new("Bearer", string.Join('.', pieces));
        using var tampered = await client.PostAsJsonAsync("/mcp", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, tampered.StatusCode);
    }

    [Fact]
    public async Task Real_HTTP_transport_links_subscribes_receives_event_and_queues_reply()
    {
        using var app = new TestApplication();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestApplication.Token);
        var initialized = await Rpc(client, "initialize", new { protocolVersion = "2025-03-26",
            capabilities = new { }, clientInfo = new { name = "test-client", version = "1.0" } });
        Assert.NotNull(initialized["result"]?["capabilities"]?["events"]);
        var tools = await Rpc(client, "tools/list", new { });
        Assert.Equal(3, tools["result"]!["tools"]!.AsArray().Count);
        var catalog = await Rpc(client, "events/list", new { });
        Assert.Equal(BridgeService.EventName, catalog["result"]!["events"]![0]!["name"]!.GetValue<string>());
        var created = await Rpc(client, "tools/call", new { name = "telegram.create_link_code", arguments = new { } });
        var code = ToolJson(created)["code"]!.GetValue<string>();
        var webhook = new { update_id = 1, message = new { message_id = 1, date = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            text = "/link " + code, from = new { id = 42, is_bot = false }, chat = new { id = 42, type = "private" } } };
        using var noSecret = await client.PostAsJsonAsync("/telegram/webhook", webhook);
        Assert.Equal(HttpStatusCode.Unauthorized, noSecret.StatusCode);
        client.DefaultRequestHeaders.Add("X-Telegram-Bot-Api-Secret-Token", TestApplication.WebhookSecret);
        using var linked = await client.PostAsJsonAsync("/telegram/webhook", webhook);
        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        var subscription = new { name = BridgeService.EventName, arguments = new { chat_id = "42" },
            delivery = new { mode = "webhook", url = "https://callback.example.com/events", secret = app.Callbacks.Secret } };
        var subscribed = await Rpc(client, "events/subscribe", subscription);
        Assert.NotNull(subscribed["result"]?["id"]);
        var store = app.Services.GetRequiredService<BridgeStore>();
        store.Write(s => { s.Jobs.RemoveAll(j => j.Kind == "system"); return true; });
        using var inbound = await client.PostAsJsonAsync("/telegram/webhook", new { update_id = 2,
            message = new { message_id = 2, date = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), text = "Real HTTP test",
                from = new { id = 42, is_bot = false }, chat = new { id = 42, type = "private" } } });
        inbound.EnsureSuccessStatusCode();
        var processor = app.Services.GetRequiredService<DeliveryProcessor>();
        await processor.ProcessOnceAsync(default);
        Assert.Single(app.Callbacks.Events);
        var answer = await Rpc(client, "tools/call", new { name = "telegram.send_message",
            arguments = new { source_event_id = "tg_123_2", text = "Round trip complete" } });
        Assert.Equal("reply_queued", ToolJson(answer)["status"]!.GetValue<string>());
        await processor.ProcessOnceAsync(default);
        Assert.Equal(("42", "Round trip complete", "2"), Assert.Single(app.Telegram.Sent));
    }

    [Fact]
    public async Task Local_auth_rejects_missing_token_and_public_hostname()
    {
        using var app = new TestApplication();
        using var client = app.CreateClient();
        using var missing = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestApplication.Token);
        using var publicRequest = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }) };
        publicRequest.Headers.Host = "chatmcp.cuscen.link";
        using var rejected = await client.SendAsync(publicRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
    }

    [Fact]
    public async Task Callback_failure_has_protocol_error_code_and_reason()
    {
        using var app = new TestApplication();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestApplication.Token);
        var store = app.Services.GetRequiredService<BridgeStore>();
        store.Write(s => { s.Links.Add(new("local-developer", "42", "42", "test")); return true; });
        app.Callbacks.FailChallenge = true;
        var response = await Rpc(client, "events/subscribe", new { name = BridgeService.EventName,
            arguments = new { chat_id = "42" }, delivery = new { mode = "webhook", url = "https://callback.example.com/events", secret = app.Callbacks.Secret } });
        Assert.Equal(-32015, response["error"]!["code"]!.GetValue<int>());
        Assert.Equal("challenge_failed", response["error"]!["data"]!["reason"]!.GetValue<string>());
    }

    private static JsonNode ToolJson(JsonNode response)
    {
        Assert.Null(response["error"]);
        Assert.NotEqual(true, response["result"]?["isError"]?.GetValue<bool>());
        return JsonNode.Parse(response["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
    }

    private static async Task<JsonNode> Rpc(HttpClient client, string method, object parameters, string version = "2025-03-26")
    {
        var wireParameters = JsonSerializer.SerializeToNode(parameters)!;
        if (version == "2026-07-28") wireParameters["_meta"] = new JsonObject {
            ["io.modelcontextprotocol/protocolVersion"] = version,
            ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        { Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = wireParameters }), Encoding.UTF8, "application/json") };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", version);
        if (version == "2026-07-28") request.Headers.Add("Mcp-Method", method);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {body}");
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = body.Split('\n').First(line => line.StartsWith("data: ", StringComparison.Ordinal))[6..];
        return JsonNode.Parse(body)!;
    }
}

public sealed class TestApplication(bool auth0 = false, bool authenticationOnly = false) : WebApplicationFactory<Program>
{
    public const string Token = "local-tests-token-012345678901234567890123456789";
    public const string WebhookSecret = "webhook-tests-secret-012345678901234567890";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "telegram-bridge-http", Guid.NewGuid().ToString("N"));
    public FakeCallbacks Callbacks { get; } = new();
    public FakeTelegram Telegram { get; } = new();
    private readonly RSA rsa = RSA.Create(2048);

    public string AccessToken(string subject, string scope, string audience = "https://chatmcp.cuscen.link/mcp")
    {
        var token = new JwtSecurityToken("https://tenant.example.auth0.com/", audience,
            [new Claim("sub", subject), new Claim("scope", scope)], DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "test-key" }, SecurityAlgorithms.RsaSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Bridge:AuthenticationMode"] = auth0 ? "Auth0" : "Development", ["Bridge:DevelopmentToken"] = Token,
            ["Bridge:AuthenticationOnly"] = authenticationOnly.ToString(),
            ["Bridge:Auth0Authority"] = "https://tenant.example.auth0.com/", ["Bridge:AllowedSubject"] = "allowed-owner",
            ["Bridge:DataDirectory"] = directory, ["Bridge:WorkerEnabled"] = "false",
            ["Bridge:AllowedTelegramUserId"] = authenticationOnly ? "0" : "42", ["Bridge:TelegramBotToken"] = authenticationOnly ? "" : "123:fake-test-token",
            ["Bridge:TelegramWebhookSecret"] = authenticationOnly ? "" : WebhookSecret
        }));
        builder.ConfigureServices(services => {
            services.RemoveAll<ICallbackClient>(); services.AddSingleton<ICallbackClient>(Callbacks);
            services.RemoveAll<ITelegramClient>(); services.AddSingleton<ITelegramClient>(Telegram);
            if (auth0) services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => {
                var configuration = new OpenIdConnectConfiguration { Issuer = "https://tenant.example.auth0.com/" };
                configuration.SigningKeys.Add(new RsaSecurityKey(rsa) { KeyId = "test-key" });
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            });
        });
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        rsa.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
