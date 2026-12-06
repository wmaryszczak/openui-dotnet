using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpenUI.Lang.Library;
using OpenUI.Lang.Prompting;

namespace OpenUI.Lang.Extensions.AI;

/// <summary>
/// Asks an <see cref="IChatClient"/> for an OpenUI Lang program and hands back its text as it arrives,
/// for a renderer such as <c>OpenUIProgram</c> to draw while streaming. The model is not given the
/// tools to call itself: the prompt prints them as signatures, the model writes <c>Query</c> and
/// <c>Mutation</c> against them, and the renderer runs those through the <see cref="OpenUIToolContract"/>
/// after the fact. Data therefore never passes through the model's tokens.
/// </summary>
public sealed class OpenUIReplyStream
{
    private readonly IChatClient _client;

    /// <summary>Creates the stream over <paramref name="client"/> with the prompt of <paramref name="library"/> and <paramref name="tools"/>.</summary>
    /// <param name="client">The model.</param>
    /// <param name="library">The components the model may use.</param>
    /// <param name="tools">The tools the model may bind to, or null for none.</param>
    /// <param name="promptOptions">The rest of the prompt options; <see cref="PromptOptions.Tools"/> is replaced by <paramref name="tools"/>.</param>
    public OpenUIReplyStream(IChatClient client, LibrarySpec library, OpenUIToolContract? tools = null, PromptOptions? promptOptions = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(library);
        _client = client;
        Tools = tools ?? OpenUIToolContract.Empty;
        SystemPrompt = Prompting.SystemPrompt.Generate(library, Tools.Apply(promptOptions));
    }

    /// <summary>Creates the stream for the library of a component source, such as the Blazor <c>OpenUIComponents</c>.</summary>
    public OpenUIReplyStream(IChatClient client, IComponentSource components, OpenUIToolContract? tools = null, PromptOptions? promptOptions = null)
        : this(client, (components ?? throw new ArgumentNullException(nameof(components))).Spec, tools, promptOptions)
    {
    }

    /// <summary>The tools, to pass to the renderer as its tool provider.</summary>
    public OpenUIToolContract Tools { get; }

    /// <summary>The system prompt sent before every conversation.</summary>
    public string SystemPrompt { get; }

    /// <summary>
    /// Streams the model's reply to <paramref name="conversation"/> as pieces of text, in order. System
    /// messages in the conversation are dropped: the library's prompt always leads.
    /// </summary>
    /// <param name="conversation">The user and assistant turns so far, oldest first.</param>
    /// <param name="options">Options for the model, or null. <see cref="ChatOptions.Tools"/> is cleared so the model cannot call tools during generation.</param>
    /// <param name="ct">Ends the reply.</param>
    public async IAsyncEnumerable<string> StreamAsync(IEnumerable<ChatMessage> conversation, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        List<ChatMessage> messages = [new(ChatRole.System, SystemPrompt), .. conversation.Where(m => m.Role != ChatRole.System)];
        var chatOptions = options is null ? null : options.Clone();
        if (chatOptions is not null)
        {
            chatOptions.Tools = null;
            chatOptions.ToolMode = null;
        }

        await foreach (var update in _client.GetStreamingResponseAsync(messages, chatOptions, ct).ConfigureAwait(false))
        {
            if (update.Text is { Length: > 0 } text)
            {
                yield return text;
            }
        }
    }

    /// <summary>Streams the reply to a single user message.</summary>
    public IAsyncEnumerable<string> StreamAsync(string userMessage, ChatOptions? options = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(userMessage);
        return StreamAsync([new ChatMessage(ChatRole.User, userMessage)], options, ct);
    }
}
