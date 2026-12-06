# OpenUI.Lang.Extensions.Copilot

A plain-completion `IChatClient` over the [GitHub Copilot SDK](https://github.com/microsoft/copilot-sdk),
so `OpenUIReplyStream` (from `OpenUI.Lang.Extensions.AI`) can be driven by a developer's own Copilot
subscription while prototyping generative UI.

```csharp
var copilot = new CopilotChatClient(new CopilotChatClientOptions { Model = "auto" });
var reply = new OpenUIReplyStream(copilot, components, tools);
await session.ConsumeAsync(reply.StreamAsync("Hotels in Palma next weekend"));
```

## What it does, and does not, do

- Every call opens a throwaway Copilot session with **no tools, no MCP servers, no extensions, no
  skills, no hooks and no repository instructions**, and rejects any permission request. The model can
  only write text, which is exactly what an OpenUI program is. Data stays behind the renderer's
  `OpenUIToolContract`.
- The conversation's system messages **replace** the agent's system prompt. User and assistant turns
  are folded into one prompt (a single user message is sent verbatim).
- The session is deleted after the reply; nothing about the conversation is kept on disk by this client.
- Authentication is whatever the SDK resolves: `COPILOT_GITHUB_TOKEN`/`GH_TOKEN`, then the stored
  `copilot login`. **Each reply counts against that subscription**, so use it for development and
  internal tools and switch to `Microsoft.Extensions.AI.OpenAI`/Azure for anything end users touch.

## Known limitations

- **macOS keychain and the `dotnet` muxer.** The stored login lives in the system keychain and macOS
  only releases it to an app host. Starting the app with `dotnet run` or the built executable works;
  `dotnet MyApp.dll` and test hosts report "Not authenticated" after about a minute, and every
  rebuilt executable is a new application to the keychain, so a password prompt reappears after each
  build. Set `CopilotChatClientOptions.GitHubToken` (a fine-grained personal access token with the
  **Copilot Requests** permission, supplied through user secrets or an environment variable) to skip
  the stored login altogether.
- **Shells spawned by an interactive Copilot CLI** export `COPILOT_CLI_PATH`, which makes the SDK look
  for the CLI's runtime instead of its own and fail to start. The client clears those variables
  process-wide before starting (`IgnoreInheritedCliEnvironment`).
- **The user's MCP servers.** The runtime starts the servers in `~/.copilot/mcp-config.json` for every
  session, even with an empty `Mcp.Servers`, so each reply would spawn them again. With `GitHubToken`
  set the client points sessions at a private configuration directory and none start; with the stored
  login it cannot (the login is read from the user's directory) unless you set `ConfigDirectory`.
- The SDK downloads a pinned native runtime at **build** time for the build machine's RID; publish with a
  RID matching where the app runs.
