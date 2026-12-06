using Microsoft.Extensions.AI;
using OpenUI.Lang.Extensions.Copilot;

namespace OpenUI.Lang.Extensions.Copilot.Tests;

public class CopilotChatClientTests
{
    [Fact]
    public void Config_directory_is_private_with_a_token_and_the_users_own_without_one()
    {
        Assert.Null(CopilotChatClient.ResolveConfigDirectory(new CopilotChatClientOptions()));
        Assert.Equal("/cfg", CopilotChatClient.ResolveConfigDirectory(new CopilotChatClientOptions { ConfigDirectory = "/cfg" }));

        var isolated = CopilotChatClient.ResolveConfigDirectory(new CopilotChatClientOptions { GitHubToken = "t" });
        Assert.StartsWith(Path.GetTempPath(), isolated);
    }

    [Fact]
    public void Fold_sends_a_single_user_message_verbatim_and_joins_system_messages()
    {
        var (system, prompt) = CopilotChatClient.Fold(
        [
            new ChatMessage(ChatRole.System, "You write OpenUI."),
            new ChatMessage(ChatRole.System, "Never invent data."),
            new ChatMessage(ChatRole.User, "Hotels in Palma"),
        ]);

        Assert.Equal("You write OpenUI.\n\nNever invent data.", system);
        Assert.Equal("Hotels in Palma", prompt);
    }

    [Fact]
    public void Fold_turns_a_multi_turn_conversation_into_a_transcript_ending_with_the_last_user_turn()
    {
        var (system, prompt) = CopilotChatClient.Fold(
        [
            new ChatMessage(ChatRole.User, "Hotels in Palma"),
            new ChatMessage(ChatRole.Assistant, "root = Text(\"...\")"),
            new ChatMessage(ChatRole.User, "Only 4 stars"),
        ]);

        Assert.Null(system);
        Assert.StartsWith("Conversation so far", prompt);
        Assert.Contains("User: Hotels in Palma", prompt);
        Assert.Contains("Assistant: root = Text(\"...\")", prompt);
        Assert.EndsWith("User: Only 4 stars" + Environment.NewLine, prompt);
    }

    [Fact]
    public void Fold_skips_blank_turns()
    {
        var (_, prompt) = CopilotChatClient.Fold([new ChatMessage(ChatRole.Assistant, "  "), new ChatMessage(ChatRole.User, "Hi")]);
        Assert.Equal("Hi", prompt);
    }

    [Fact]
    public async Task Streaming_requires_a_user_or_assistant_message()
    {
        using var client = new CopilotChatClient();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.System, "only system")]))
            {
            }
        });
    }

    [Fact]
    public void Metadata_names_the_provider_and_default_model()
    {
        using var client = new CopilotChatClient(new CopilotChatClientOptions { Model = "gpt-5" });
        var metadata = client.GetService<ChatClientMetadata>();
        Assert.Equal("github-copilot-sdk", metadata?.ProviderName);
        Assert.Equal("gpt-5", metadata?.DefaultModelId);
    }
}
