using Microsoft.Copilot;

namespace OpenUI.Lang.Extensions.Copilot;

/// <summary>Settings for <see cref="CopilotChatClient"/>.</summary>
public sealed class CopilotChatClientOptions
{
    /// <summary>The Copilot model id, such as <c>auto</c> or <c>gpt-5</c>. Defaults to <c>auto</c>; <c>ChatOptions.ModelId</c> overrides it per call.</summary>
    public string Model { get; set; } = "auto";

    /// <summary>How long one reply may take before it is abandoned. Defaults to three minutes.</summary>
    public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// The directory the Copilot session is told it works in. The session has no tools, so this only
    /// keeps the runtime away from the host's own working directory. Defaults to a per-process temp directory.
    /// </summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>
    /// Whether to ignore <c>COPILOT_CLI_PATH</c> and the other variables an interactive Copilot CLI
    /// session exports to its children. Those point at the CLI's own runtime, which the SDK cannot load,
    /// so a host started from a Copilot CLI shell would fail to start. Defaults to true.
    /// </summary>
    public bool IgnoreInheritedCliEnvironment { get; set; } = true;

    /// <summary>
    /// A GitHub token (for example a fine-grained personal access token with the <c>Copilot Requests</c>
    /// permission) used instead of the user signed in to the Copilot CLI. When set, the runtime never reads
    /// the stored CLI login, so on macOS no Keychain prompt appears. Keep it out of source control: supply it
    /// through user secrets or an environment variable. Null (default) uses the logged-in user.
    /// </summary>
    public string? GitHubToken { get; set; }

    /// <summary>Last-word customization of the client, after the defaults are set.</summary>
    public Action<CopilotClientOptions>? ConfigureClient { get; set; }

    /// <summary>Last-word customization of each session, after the no-tools defaults are set.</summary>
    public Action<CreateSessionOptions>? ConfigureSession { get; set; }
}
