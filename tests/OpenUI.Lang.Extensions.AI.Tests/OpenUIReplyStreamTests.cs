using Microsoft.Extensions.AI;
using OpenUI.Lang.Library;

namespace OpenUI.Lang.Extensions.AI.Tests;

public sealed class OpenUIReplyStreamTests
{
    private static LibrarySpec Spec() => OpenUILibrary.CreateBuilder("hotels")
        .Root("Stack")
        .Add(new ComponentSpec("Stack", "Lays out its children", [new PropSpec("children", new ArrayShape(new ComponentRefShape([])), true)]))
        .Build()
        .ToSpec();

    /// <summary>Records what it was asked and streams a fixed program back in pieces.</summary>
    private sealed class RecordingChatClient : IChatClient
    {
        public IList<ChatMessage>? Messages { get; private set; }

        public ChatOptions? Options { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Messages = messages.ToList();
            Options = options;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "root = Sta");
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, []);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ck([])\n");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task The_library_prompt_leads_and_the_callers_system_messages_are_dropped()
    {
        var client = new RecordingChatClient();
        var stream = new OpenUIReplyStream(client, Spec());

        var pieces = new List<string>();
        await foreach (var piece in stream.StreamAsync([new ChatMessage(ChatRole.System, "ignore me"), new ChatMessage(ChatRole.User, "A page")]))
        {
            pieces.Add(piece);
        }

        Assert.Equal(["root = Sta", "ck([])\n"], pieces);
        Assert.Equal([ChatRole.System, ChatRole.User], client.Messages!.Select(m => m.Role));
        Assert.Equal(stream.SystemPrompt, client.Messages![0].Text);
        Assert.Contains("Stack(children: ", stream.SystemPrompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_model_is_not_handed_the_tools_to_call_during_generation()
    {
        var client = new RecordingChatClient();
        var contract = OpenUIToolContract.Create(AIFunctionFactory.Create(() => 1, "count"));
        var stream = new OpenUIReplyStream(client, Spec(), contract);
        var options = new ChatOptions { ModelId = "m", Tools = [.. contract.Functions], ToolMode = ChatToolMode.Auto };

        await foreach (var _ in stream.StreamAsync("A page", options))
        {
        }

        Assert.Contains("count()", stream.SystemPrompt, StringComparison.Ordinal);
        Assert.Equal("m", client.Options!.ModelId);
        Assert.Null(client.Options.Tools);
        Assert.Null(client.Options.ToolMode);
        Assert.NotNull(options.Tools);
    }
}
