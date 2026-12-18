# Auth0 connection profile

Use Auth0 to authenticate the owner of the Cuscen MCP Bridge. Keep actual account identifiers and credentials in ignored local configuration. This guide contains no deployment-specific user, client, conversation, or subscription IDs.

| Setting | Configuration |
| --- | --- |
| Public bridge | `https://chatmcp.cuscen.link/mcp` for the supplied deployment scripts |
| Auth0 issuer | Your exact HTTPS tenant issuer, including its trailing slash |
| API audience | `https://chatmcp.cuscen.link/mcp` |
| Signing algorithm | RS256 |
| Permission | `bridge:access` |
| Authorized owner | Your immutable Auth0 subject in `Bridge:AllowedSubject` |
| Access grant | User-delegated access for the ChatGPT client |

Leave machine-to-machine and anonymous access ungranted. Enable Auth0's MCP resource parameter compatibility profile so the requested resource maps to the API audience. Configure the login connection for the authorized user and client.

Register the ChatGPT client using the supported CIMD, DCR, or predefined-client flow available in your tenant. Use the redirect URL supplied by ChatGPT. For the tested public-client configuration, token endpoint authentication is `none`, the scope is `bridge:access`, and OIDC is disabled. A public client ID is not a client secret. Replace the placeholder in `plugin/cuscen-mcp-bridge/mcp.json` before packaging for your deployment.

The bridge validates issuer, audience, signature, expiry, subject, and scope. It does not need an Auth0 Management API credential or client secret to validate tokens.

## Verify login

1. Copy `src/TelegramChatGptBridge/appsettings.Local.example.json` to `appsettings.Local.json` in the same directory and supply your own values.
2. Set `Bridge:AuthenticationOnly` to `true` for the initial login check. Start the bridge and configure the tunnel.
3. Connect the MCP plugin in ChatGPT, complete Auth0 login, and call only `telegram.get_linked_chat`.
4. Confirm the read succeeds. Do not use linking or reply tools as authentication probes.
5. Configure Telegram locally, set `AuthenticationOnly` to `false` and `WorkerEnabled` to `true`, and restart before linking and monitoring.

Never put bot tokens, access or refresh tokens, webhook signing secrets, local settings, database files, or protection keys into Git. Keep the database and matching protection keys backed up together. Detailed deployment records belong in ignored `.local/` storage.

Continue with [setup](setup.md) and [Dot new-chat configuration](telegram-new-chat.md). References: [OpenAI authentication](https://developers.openai.com/plugins/build/auth), [MCP Events](https://developers.openai.com/plugins/build/mcp-events).
