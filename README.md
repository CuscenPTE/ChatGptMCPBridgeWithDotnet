# Telegram ↔ ChatGPT MCP bridge

A small .NET 10 service for one authorized private Telegram chat. Telegram text becomes an MCP Event; a subscribed ChatGPT cloud conversation calls `telegram.send_message` to return the answer.

Implemented: authenticated MCP tools and event methods, signed callback verification/delivery, single-use account linking, encrypted SQLite persistence, a durable worker, idempotent replies, expiry/unsubscribe/unlink, retries, Unicode chunking, and automated HTTP integration tests.

**Live round trip verified:** Telegram → bridge → ChatGPT event task → Telegram reply succeeded. Deployment-specific records are kept outside Git. See [Auth0 configuration](docs/auth0-configuration.md) for the connection requirements. The API alternative in the plan is not implemented or automatically selected.

Start locally, with no external credentials or deliveries:

```powershell
cd C:\path\to\ChatGptMCPBridgeWithDotnet
.\scripts\start-local.ps1
```

In another PowerShell terminal:

```powershell
cd C:\path\to\ChatGptMCPBridgeWithDotnet
.\scripts\smoke-local.ps1
dotnet test
```

The service listens at `http://127.0.0.1:5080`. Local mode disables deliveries and rejects authentication through the public hostname. Stop it with Ctrl+C before starting the live configuration.

For **Auth0 + your local Cloudflare Tunnel**, follow [docs/setup.md](docs/setup.md). Route `https://chatmcp.cuscen.link` to `http://127.0.0.1:5080`.

See [the project plan](TELEGRAM_CHATGPT_MCP_PLAN.md), [Cloudflare configuration example](deploy/cloudflared.example.yml), and [local configuration template](src/TelegramChatGptBridge/appsettings.Local.example.json).

**Live `/new` through Dot passed on 18 December 2026.** A real Telegram `/new` automatically created a separate visible ChatGPT cloud conversation and activated its conversation-scoped monitor. Two subsequent messages were answered in that same chat, including recall of a test word omitted from the follow-up question. Both replies were confirmed delivered by the bridge and received by the user. The ordinary standalone MCP destination remains unavailable; Dot provides the working orchestration path. All 40 automated bridge tests pass. No OpenAI API integration is used.

Send `/new` to your configured bot, wait for the new-chat acknowledgment, then keep messaging normally. Dot event dispatch and continuation can take several minutes; set `Bridge:ReplyTimeoutSeconds` to `600` in local configuration so replies can complete after the original two-minute limit. Keep Windows, the bridge process, and Cloudflare Tunnel running; configure operating-system startup separately if required. See [the Dot setup and acceptance guide](docs/telegram-new-chat.md).

Copy the example settings to ignored `appsettings.Local.json` and provide your own Auth0 issuer, allowed user, bot token, and webhook secret. The plugin manifest uses a placeholder public Auth0 client ID; configure it for your own connection before packaging. Runtime configuration, credentials, databases, keys, backups, and private deployment records belong under the ignored local paths, not in Git.

This prototype runs one process and one linked chat. Persistence uses an encrypted transactional SQLite state snapshot rather than separate relational tables; migrate storage before expanding volume or running multiple instances. Keep both the database and its protection keys private and backed up together. Message payload retention defaults to seven days. Ambiguous Telegram sends require review and are not retried automatically.
