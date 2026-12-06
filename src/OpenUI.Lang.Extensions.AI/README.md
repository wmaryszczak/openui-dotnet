# OpenUI.Lang.Extensions.AI

One tool contract between the model and your data, built on [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai). You write a tool once as a plain method; the package reads it two ways:

- as the `IOpenUIToolProvider` a program's `Query` and `Mutation` call at runtime, and
- as the `ToolDescriptor`s the system prompt prints, so the model knows the tool's name, parameters and result shape and binds the page to it.

The model is never handed the tools to call during generation. It writes `offers = Query("SearchHotels", {destination: "PMI"}, {offers: []})` and the renderer runs that through your code after the fact, so your data never passes through the model's tokens and is always current.

```sh
dotnet add package OpenUI.Lang.Extensions.AI
```

## Writing the contract

```csharp
public sealed class HotelTools(IHotelSearch search, IBookings bookings)
{
    [ReadOnlyTool]                                     // Query may call it on load
    [Description("Hotels on sale at a destination, cheapest first.")]
    public Task<HotelSearchResult> SearchHotels(
        [Description("Destination code, such as PMI.")] string destination,
        [Description("Nights of stay; 7 when omitted.")] int nights = 7,
        CancellationToken ct = default) => search.FindAsync(destination, nights, ct);

    [Description("Books a hotel for the signed-in customer.")]   // mutating: only Mutation, after a click
    public Task<Booking> BookHotel(string hotelCode, int nights, CancellationToken ct) => bookings.CreateAsync(hotelCode, nights, ct);
}

var contract = OpenUIToolContract.FromMethods(new HotelTools(search, bookings));
```

`FromMethods` turns every public method into an `AIFunction` with `AIFunctionFactory`, so the JSON Schemas come from the parameter and return types, `[Description]` supplies the text, and a `CancellationToken` parameter is the host's, not the model's. Mark a method `[HiddenTool]` to leave it out. You can also pass functions you already have, including ones an MCP client exposes, to `OpenUIToolContract.Create(...)`; a `readOnlyHint` annotation counts as `Read`.

## Using it

```csharp
// The prompt prints the tools as signatures: SearchHotels(destination: string, nights?: number)
var prompt = SystemPrompt.Generate(components.Spec, contract.Apply());

// Or let the stream do that and feed the renderer.
var stream = new OpenUIReplyStream(chatClient, components, contract);
await foreach (var piece in stream.StreamAsync(conversation, ct: ct))
{
    text += piece;   // <OpenUIProgram Program="@text" IsStreaming="true" Tools="stream.Tools" />
}
```

`OpenUIReplyStream` puts the library's prompt first, drops the caller's own system messages, and clears `ChatOptions.Tools` so the model cannot call tools mid-reply. Any `IChatClient` works: Azure OpenAI or Microsoft Foundry, OpenAI, GitHub Models, Ollama, or the Copilot SDK.

## Serving the same tools over MCP

The functions in `contract.Functions` are ordinary `AIFunction`s, so the [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) can serve them to an outside agent unchanged:

```csharp
builder.Services.AddMcpServer().WithTools(contract.Functions.Select(f => McpServerTool.Create(f)));
```

The renderer calls them in process; an external agent calls them over MCP; both see one definition.

## Guardrails

A `Query` or `Mutation` is written by the model, so treat its arguments as you would a request from the browser: validate them and check the user's permissions inside the method. Keep mutations behind a user action and a confirmation in the page. Return stable view-model DTOs rather than raw supplier responses, since the model binds to the field names the prompt printed.

This is an independent project, not part of upstream OpenUI. MIT license. See `THIRD_PARTY_NOTICES.md` in the package for the upstream material.
