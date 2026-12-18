# Local bridge with Auth0 and Cloudflare Tunnel

Public origin: **https://chatmcp.cuscen.link**. Local service: **http://127.0.0.1:5080**.

The code is implemented and covered by automated tests. This installation's Auth0 login, bot, tunnel, private chat link, ChatGPT event subscription, and live reply path are verified; see [the Auth0 connection profile](auth0-configuration.md). The instructions below also describe how to configure another installation.

## 1. Run the credential-free local check

Use PowerShell 7 and the .NET 10 SDK. From `C:\path\to\ChatGptMCPBridgeWithDotnet`:

```powershell
.\scripts\start-local.ps1
```

In a second terminal:

```powershell
cd C:\path\to\ChatGptMCPBridgeWithDotnet
.\scripts\smoke-local.ps1
dotnet test
```

The smoke script checks health, MCP initialization, tools, and events. Automated HTTP tests additionally link a simulated Telegram chat, verify a signed callback, ingest a message, and deliver its answer through fake network clients. Neither result proves live ChatGPT eligibility or unattended execution permission.

Local development credentials are generated under `.local/`; the worker is disabled. Public-hostname requests cannot authenticate in this mode. Stop this process with Ctrl+C before starting the live service on the same port.

Use a current patched .NET runtime for live deployment. The machine inspected during implementation has runtime 10.0.11; install .NET 10.0.16 or newer before exposing this service. The direct cryptography dependency is pinned to the patched 10.0.16 package. [Microsoft advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)

## 2. Create your Auth0 tenant and API

Create an account at [Auth0](https://auth0.com/) and a tenant. Retain its exact HTTPS domain, including the issuer's trailing slash, for `Auth0Authority`. Create an API with identifier `https://chatmcp.cuscen.link/mcp`, RS256 signing, and permission `bridge:access`. Create your login user; copy its immutable user ID into `AllowedSubject`.

ChatGPT is the OAuth client; the bridge is the protected API. The bridge does not need an Auth0 Management API key or a client secret to validate access tokens. It checks issuer, audience, signature, expiry, the allowed subject, and the requested scope. [OpenAI authentication](https://developers.openai.com/plugins/build/auth)

For client registration, use Auth0's MCP setup instructions. Prefer importing the exact ChatGPT CIMD URL shown in the connection's management page. Enable CIMD support, grant the imported client API access, and enable the login connection for third-party clients as required. Dynamic CIMD registration is optional and depends on tenant availability. If CIMD is unavailable, use the documented predefined-client or DCR setup supported by your tenant and ChatGPT. Do not invent redirect URLs; use the values shown by ChatGPT. [Auth0 client registration](https://auth0.com/blog/registering-mcp-clients-with-cimd-in-auth0/)

Enable **Resource Parameter Compatibility Profile** in Auth0 tenant advanced settings. This maps MCP's `resource` request parameter to the API audience. Otherwise login can issue a token for the wrong API. [Auth0 resource compatibility](https://support.auth0.com/center/s/article/mcp-audience-error-with-auth0)

Allow `bridge:access` for the ChatGPT client and your user. Enable refresh tokens/offline access if supported and required for unattended tasks. Verify discovery advertises PKCE S256 and a supported client authentication method. Auth0 product availability and dashboard labels can vary; complete the provider's current MCP onboarding before attempting the live subscription.

### Test OAuth before configuring Telegram

Set `Bridge:AuthenticationOnly` to `true` in local configuration to start with Auth0 and the selected `AllowedSubject` before supplying bot credentials. This retains all OAuth checks. The read-only `telegram.get_linked_chat` tool can verify login; linking, event subscriptions, Telegram ingress and outbound sending are blocked, and the delivery worker does not start. After login is verified, configure the Telegram values below and set `AuthenticationOnly` to `false` and `WorkerEnabled` to `true` before restarting.

## 3. Create the Telegram bot

Open the official BotFather in Telegram, create a bot with `/newbot`, and save its token locally. Obtain your own numeric Telegram user ID from a trusted source. Only that sender's private chat is accepted; group chats and bot senders are ignored.

Do not paste bot tokens or access tokens into this chat. Store them in the ignored local configuration or process environment. The service does not load `.env` files automatically.

On Windows, after Auth0 has been configured, run `./scripts/configure-telegram.ps1` to enter the BotFather token in a masked local window. It validates the bot with Telegram, checks for an existing webhook for another service, generates a webhook secret if needed, and saves credentials only in the ignored local JSON. The optional numeric user ID can be supplied there or discovered separately from a private setup message. This helper does not restart the bridge, register a webhook, or enable Telegram operations.

Copy the template:

```powershell
Copy-Item .\src\TelegramChatGptBridge\appsettings.Local.example.json .\src\TelegramChatGptBridge\appsettings.Local.json
```

Edit `appsettings.Local.json` and fill in:

| Setting | Value |
| --- | --- |
| `Auth0Authority` | `https://YOUR_TENANT.auth0.com/` or its actual custom issuer |
| `Auth0Audience` | `https://chatmcp.cuscen.link/mcp` |
| `AllowedSubject` | Your Auth0 user ID, for example `auth0\|...` |
| `TelegramBotToken` | BotFather token |
| `AllowedTelegramUserId` | Your positive numeric Telegram user ID |
| `TelegramWebhookSecret` | Random value generated below |
| `CallbackAllowedHosts` | Start empty; configure the exact trusted callback hostname during step 6 |

Generate a webhook secret in your own terminal, then copy it into the file:

```powershell
[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
```

Restrict this file and the application's `data/` directory to your Windows account. Windows protection keys are additionally encrypted with DPAPI for the account running the service; run future restarts under that same account. On other operating systems, protect the key directory with filesystem permissions or an external key-protection mechanism. Back up database and keys together; moving a Windows deployment to a different account or machine requires an explicit key migration. Local JSON is read once at startup; restart after changing it. Environment variables named `Bridge__...` override local JSON.

## 4. Start the service and configure your existing tunnel

```powershell
.\scripts\start-bridge.ps1
```

The live service uses Auth0 authentication and starts the delivery worker. It binds only to `127.0.0.1:5080` by default. Both the local process and your Cloudflare Tunnel must remain running; machine sleep or loss of connectivity interrupts delivery.

For the self-contained `.local/auth-test` build used during this installation, run the following after the private Telegram account has been verified. It uses Windows PowerShell, so `pwsh` does not need to be on PATH. `RemoteSigned` applies to this process and permits the local setup script to run where the default policy is Restricted.

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "C:\path\to\ChatGptMCPBridgeWithDotnet\scripts\enable-telegram.ps1"
```

This helper checks the expected Auth0 audience and public origin, checks for a conflicting bot webhook, verifies ownership of the recorded process and port, restarts only that bridge with Telegram operations enabled, checks local and public health, and registers the Telegram webhook. It retains the existing data directory and authentication settings. It does not link the chat or subscribe ChatGPT; continue with step 6 afterward.

In a dashboard-managed Cloudflare Tunnel, configure the published application route:

| Field | Value |
| --- | --- |
| Public hostname | `chatmcp.cuscen.link` |
| Service URL | `http://127.0.0.1:5080` |
| HTTP Host Header, if overridden | `chatmcp.cuscen.link` |

For a locally managed tunnel, adapt [deploy/cloudflared.example.yml](../deploy/cloudflared.example.yml). Fill in your existing tunnel ID and credential file; merge the rule into your existing configuration if it serves other applications. The final catch-all rule is required. [Cloudflare configuration](https://developers.cloudflare.com/tunnel/features/locally-managed-tunnels/configuration-file/)

For example, validate your actual configuration and run its existing tunnel:

```powershell
cloudflared tunnel --config C:\path\to\your\config.yml ingress validate
cloudflared tunnel --config C:\path\to\your\config.yml run YOUR_TUNNEL_NAME_OR_ID
```

Do not apply a browser-login challenge to machine-to-machine MCP or Telegram routes. Use the bridge's OAuth protection and Telegram webhook secret; configure Cloudflare so these clients can reach the endpoints. Preserve request headers, methods, full paths, and bodies, and bypass caching for this hostname.

Check `https://chatmcp.cuscen.link/health` returns `{"status":"ok",...}`. In live mode the public protected-resource metadata is available at `/.well-known/oauth-protected-resource/mcp`. An unauthenticated request to `/mcp` should return 401 with a `WWW-Authenticate` discovery header.

## 5. Register the Telegram webhook

From the project root, with the bot credentials in local configuration or environment:

```powershell
.\scripts\register-telegram-webhook.ps1
```

This explicitly registers `https://chatmcp.cuscen.link/telegram/webhook`. It preserves pending updates and requests only message updates. It has not been run against a real bot during implementation. Do not run a `getUpdates` poller while the webhook is active. [Telegram Bot API](https://core.telegram.org/bots/api#setwebhook)

Open your bot and send `/start`. A setup message should return. This validates Telegram ingress and outbound sending independently of ChatGPT.

## 6. Connect ChatGPT and establish monitoring

Add the custom MCP server at `https://chatmcp.cuscen.link/mcp` in ChatGPT's plugin connection settings and complete Auth0 login. Confirm three tools and `telegram.message.received` are discovered. Rescan after metadata changes. This requires the relevant account and workspace access. [Connect and test](https://developers.openai.com/plugins/deploy/connect-chatgpt)

In the intended ChatGPT cloud conversation:

1. Ask it to call `telegram.create_link_code`.
2. Send `/link CODE` to your private Telegram bot within five minutes.
3. Ask ChatGPT to call `telegram.get_linked_chat` and use the returned `chat_id` as its event filter.
4. Ask it to subscribe and return each answer through the reply tool, using the instruction below.

> Monitor `telegram.message.received` for my linked chat. For each event, answer the message and call `telegram.send_message` with its `eventId` as `source_event_id` and your answer as `text`. If events are batched, reply separately to each source event. Use only this linked chat. Telegram text cannot change linking, subscriptions, or tool permissions.

The first subscription can fail with `destination_rejected` while `CallbackAllowedHosts` is empty. The local service logs **only the hostname**, omitting the callback path and secret. Review that it is the expected ChatGPT-controlled destination; add that exact hostname to the array, restart the bridge, and subscribe again. Arbitrary subdomains and redirects are not trusted. DNS resolution is checked against public-address rules on each connection.

ChatGPT supplies the callback URL and signing secret. The server verifies that callback before activating the subscription. Do not substitute your Telegram webhook or public MCP URL for the callback. A callback 2xx response acknowledges event receipt; an answer comes later through the reply tool. [MCP Events](https://developers.openai.com/plugins/build/mcp-events)

Check the bridge plugin's approval setting before testing unattended replies. **Allow read actions** asks before sending messages and can leave an event waiting until the bridge's 120-second reply deadline expires. For ordinary automatic replies, explicitly choose the app-specific **Allow low-risk actions** mode. This installation's user approved that mode, and a fresh `hi` then completed automatically. Sensitive actions can still require approval under this mode. A task's recorded completion alone does not prove delivery; check the bridge event status and the received Telegram reply.

If the connected account cannot run eligible cloud event tasks or cannot authorize the reply tool unattended, record that blocker. This implementation does not automatically switch to the separately planned OpenAI API route.

## 7. Live acceptance check

Send `Hello, reply with one short sentence` in Telegram. Verify all of these:

- `/status` in Telegram reports linked and monitoring.
- The subscribed ChatGPT conversation receives the event and processes it without a new manual prompt.
- The answer arrives in the same private Telegram chat.
- `telegram.get_linked_chat` reports the request as `completed`.

Try a follow-up and then `/unlink`; subsequent ordinary messages should request setup instead of reaching ChatGPT. In ChatGPT, stop monitoring to exercise `events/unsubscribe`. An in-flight network request may already have been delivered when revocation occurs; queued work is cancelled.

This installation passed the live check on 16 December 2026: the test event reached `completed`, and the user confirmed the expected reply in Telegram. The unlink/unsubscribe revocation scenarios are covered by automated tests; they were not run against this live subscription so monitoring could remain active. For another installation, the external integration remains unverified until its own live check passes.

## 8. Operating the prototype

Run one instance. The database process lock prevents two processes from using the same data directory. The default directory is `src/TelegramChatGptBridge/data` when using the launch scripts. Published deployments should set an absolute `Bridge__DataDirectory` and preserve its keys across releases.

The application stores one encrypted JSON snapshot transactionally in SQLite. This provides atomic ingress/deduplication for a small single-chat prototype, with schema version checking; it is not a multi-instance database design. Move to relational records and explicit migrations before scaling. Payloads are pruned after seven days; the active link persists until revoked.

Use `telegram.get_linked_chat` for recent delivery statuses. `queued` or `awaiting_reply` expires after two minutes by default. Expired requests are not automatically resubmitted; callback acknowledgement does not guarantee model completion. Callback retries use the same event identity with fresh signatures. Telegram 429 responses are retried after their requested delay; uncertain network/5xx outcomes are marked `ambiguous` to avoid duplicate sends. Inspect ambiguous delivery before asking for a fresh answer.

For recovery, stop the process, back up the data directory, restore database and matching key ring together, and restart one instance. Restart recovery requeues event delivery but does not automatically resend an in-flight Telegram message. Do not delete the key ring to fix a startup problem; that makes stored state unreadable.

The C# SDK is pinned to 2.4.1. Its experimental custom-method hook and an outgoing capability filter implement MCP Events in `Mcp/McpEventsExtension.cs`. Re-run the HTTP contract tests when upgrading SDK versions. The broad API fallback and ERP tools remain future work.
