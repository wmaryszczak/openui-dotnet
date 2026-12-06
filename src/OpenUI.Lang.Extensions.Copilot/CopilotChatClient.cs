using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;

namespace OpenUI.Lang.Extensions.Copilot;

/// <summary>
/// A plain-completion <see cref="IChatClient"/> over the GitHub Copilot SDK. Every call opens a throwaway
/// Copilot session with no tools, no MCP servers, no extensions and no repository instructions, replaces
/// the agent's system prompt with the conversation's system messages, sends the conversation as one
/// prompt and streams the reply back. The developer's stored <c>copilot</c> login (or a
/// <c>COPILOT_GITHUB_TOKEN</c>) is used, and each reply counts against that subscription, so this
/// client is for development and internal tools, not for end users.
/// </summary>
public sealed class CopilotChatClient : IChatClient
{
    private static readonly string[] InheritedCliVariables =
    [
        "COPILOT_CLI_PATH", "COPILOT_CLI", "COPILOT_CLI_RESOLVED_DIST_DIR", "COPILOT_CLI_BINARY_VERSION",
        "COPILOT_AGENT_SESSION_ID", "COPILOT_LOADER_PID",
    ];

    private readonly CopilotChatClientOptions _options;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private CopilotClient? _client;
    private bool _started;
    private bool _disposed;

    /// <summary>Creates the client. Nothing is started until the first request.</summary>
    public CopilotChatClient(CopilotChatClientOptions? options = null)
    {
        _options = options ?? new CopilotChatClientOptions();
    }

    /// <summary>Starts the runtime and reports who it is signed in as, for a readiness check.</summary>
    public async Task<CopilotAuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken = default)
    {
        var client = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var status = await client.GetAuthStatusAsync(cancellationToken).ConfigureAwait(false);
        return new CopilotAuthStatus(status.IsAuthenticated, status.Login, status.Host);
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
        {
            updates.Add(update);
        }

        return updates.ToChatResponse();
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var (system, prompt) = Fold(messages);
        if (prompt.Length == 0)
        {
            throw new ArgumentException("The conversation has no user or assistant messages.", nameof(messages));
        }

        var client = await EnsureStartedAsync(cancellationToken).ConfigureAwait(false);
        var model = options?.ModelId ?? _options.Model;
        var session = await client.CreateSessionAsync(CreateSessionOptions(model, system), cancellationToken).ConfigureAwait(false);
        var responseId = session.SessionId;
        var channel = Channel.CreateUnbounded<ChatResponseUpdate>(new UnboundedChannelOptions { SingleReader = true });
        var sawDelta = false;

        try
        {
            using var onDelta = session.On<AssistantMessageDeltaEvent>(e =>
            {
                if (string.IsNullOrEmpty(e.Data.DeltaContent))
                {
                    return;
                }

                sawDelta = true;
                channel.Writer.TryWrite(Update(e.Data.DeltaContent, responseId, model));
            });
            using var onError = session.On<SessionErrorEvent>(e =>
                channel.Writer.TryComplete(new CopilotChatException(e.Data.Message ?? "Copilot reported an error.", e.Data.ErrorType, e.Data.ErrorCode)));

            var pump = PumpAsync(session, prompt, channel.Writer, cancellationToken);

            await foreach (var update in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return update;
            }

            var final = await pump.ConfigureAwait(false);
            if (!sawDelta && !string.IsNullOrEmpty(final?.Data.Content))
            {
                yield return Update(final.Data.Content, responseId, final.Data.Model ?? model);
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, Array.Empty<AIContent>())
            {
                ResponseId = responseId,
                ModelId = final?.Data.Model ?? model,
                FinishReason = ChatFinishReason.Stop,
            };
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
            try
            {
                await client.DeleteSessionAsync(responseId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort: a leftover session directory is not worth failing the reply.
            }
        }
    }

    private async Task<AssistantMessageEvent?> PumpAsync(CopilotSession session, string prompt, ChannelWriter<ChatResponseUpdate> writer, CancellationToken ct)
    {
        try
        {
            var final = await session.SendAndWaitAsync(new MessageOptions { Prompt = prompt }, _options.ResponseTimeout, ct).ConfigureAwait(false);
            writer.TryComplete();
            return final;
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
            return null;
        }
    }

    private CreateSessionOptions CreateSessionOptions(string model, string? system)
    {
        var options = new CreateSessionOptions
        {
            Model = model,
            WorkingDirectory = _options.WorkingDirectory ?? DefaultWorkingDirectory(),
            EnableConfigDiscovery = false,
            Instructions = new CreateSessionInstructionOptions { SkipCustomInstructions = true },
            Extensions = new SessionExtensionOptions { Enabled = false },
            Skills = new SessionSkillOptions { Enabled = false },
            Hooks = new SessionHookOptions { EnableRepositoryHooks = false, EnableHostHooks = false },
            Tools = new SessionToolOptions { AvailableTools = [] },
            Mcp = new SessionMcpOptions { Servers = new Dictionary<string, McpServerConfig>() },
            Permissions = new SessionPermissionOptions
            {
                OnRequest = (_, _) => Task.FromResult(PermissionDecision.Reject("This session has no tools.")),
            },
            Events = new SessionEventOptions { Streaming = true },
        };
        var configDirectory = ResolveConfigDirectory(_options);
        if (configDirectory is not null)
        {
            Directory.CreateDirectory(configDirectory);
            options.ConfigDirectory = configDirectory;
        }

        if (!string.IsNullOrWhiteSpace(system))
        {
            options.SystemMessage = new SystemMessageConfig { Mode = SystemMessageMode.Replace, Content = system };
        }

        _options.ConfigureSession?.Invoke(options);
        return options;
    }

    internal static string? ResolveConfigDirectory(CopilotChatClientOptions options) =>
        !string.IsNullOrWhiteSpace(options.ConfigDirectory) ? options.ConfigDirectory
        : string.IsNullOrWhiteSpace(options.GitHubToken) ? null
        : Path.Combine(Path.GetTempPath(), "openui-copilot", Environment.ProcessId.ToString(), "config");

    private static string DefaultWorkingDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "openui-copilot", Environment.ProcessId.ToString());
        Directory.CreateDirectory(path);
        return path;
    }

    private async Task<CopilotClient> EnsureStartedAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_started && _client is not null)
        {
            return _client;
        }

        await _startLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started && _client is not null)
            {
                return _client;
            }

            if (_options.IgnoreInheritedCliEnvironment)
            {
                foreach (var name in InheritedCliVariables)
                {
                    Environment.SetEnvironmentVariable(name, null);
                }
            }

            var clientOptions = new CopilotClientOptions { Mode = CopilotClientMode.CodingAgent };
            if (!string.IsNullOrWhiteSpace(_options.GitHubToken))
            {
                clientOptions.GitHub = new ClientGitHubOptions { Token = _options.GitHubToken, UseLoggedInUser = false };
            }

            _options.ConfigureClient?.Invoke(clientOptions);
            var client = new CopilotClient(clientOptions);
            await client.StartAsync(ct).ConfigureAwait(false);
            _client = client;
            _started = true;
            return client;
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>
    /// System messages become the replaced system prompt; the remaining turns become one prompt, with
    /// the latest user turn last. A single user message is sent verbatim.
    /// </summary>
    internal static (string? System, string Prompt) Fold(IEnumerable<ChatMessage> messages)
    {
        var system = new StringBuilder();
        var turns = new List<ChatMessage>();
        foreach (var m in messages)
        {
            if (m.Role == ChatRole.System)
            {
                if (system.Length > 0)
                {
                    system.Append("\n\n");
                }

                system.Append(m.Text);
            }
            else if (!string.IsNullOrWhiteSpace(m.Text))
            {
                turns.Add(m);
            }
        }

        if (turns.Count == 0)
        {
            return (system.Length > 0 ? system.ToString() : null, string.Empty);
        }

        if (turns.Count == 1 && turns[0].Role == ChatRole.User)
        {
            return (system.Length > 0 ? system.ToString() : null, turns[0].Text);
        }

        var prompt = new StringBuilder();
        prompt.AppendLine("Conversation so far, oldest first. Reply to the last user turn only.");
        foreach (var m in turns)
        {
            prompt.AppendLine();
            prompt.Append(m.Role == ChatRole.Assistant ? "Assistant: " : "User: ").AppendLine(m.Text);
        }

        return (system.Length > 0 ? system.ToString() : null, prompt.ToString());
    }

    private static ChatResponseUpdate Update(string text, string responseId, string model) =>
        new(ChatRole.Assistant, text) { ResponseId = responseId, ModelId = model };

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        ArgumentNullException.ThrowIfNull(serviceType);
        if (serviceKey is not null)
        {
            return null;
        }

        if (serviceType == typeof(ChatClientMetadata))
        {
            return new ChatClientMetadata("github-copilot-sdk", defaultModelId: _options.Model);
        }

        if (serviceType == typeof(CopilotClient))
        {
            return _client;
        }

        return serviceType.IsInstanceOfType(this) ? this : null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client?.Dispose();
        _startLock.Dispose();
    }
}

/// <summary>Who the Copilot runtime is signed in as.</summary>
/// <param name="IsAuthenticated">Whether any credential was accepted.</param>
/// <param name="Login">The GitHub login, when known.</param>
/// <param name="Host">The GitHub host.</param>
public sealed record CopilotAuthStatus(bool IsAuthenticated, string? Login, string? Host);

/// <summary>An error the Copilot runtime reported while producing a reply.</summary>
public sealed class CopilotChatException : Exception
{
    /// <summary>Creates the exception.</summary>
    public CopilotChatException(string message, string? errorType, string? errorCode) : base(message)
    {
        ErrorType = errorType;
        ErrorCode = errorCode;
    }

    /// <summary>The runtime's error category, when given.</summary>
    public string? ErrorType { get; }

    /// <summary>The runtime's error code, when given.</summary>
    public string? ErrorCode { get; }
}
