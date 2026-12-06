using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenUI.Lang.Library;
using OpenUI.Lang.Prompting;
using OpenUI.Lang.Runtime;
using OpenUI.Lang.Values;

namespace OpenUI.Lang.Extensions.AI.Tests;

public sealed class OpenUIToolContractTests
{
    public sealed record HotelOffer(string Code, string Name, decimal PricePerNight);

    public sealed record HotelSearchResult(string Destination, IReadOnlyList<HotelOffer> Offers);

    public sealed record Booking(string Id, string HotelCode, int Nights);

    /// <summary>A host's domain tools, written once as plain methods.</summary>
    public sealed class HotelTools
    {
        public List<(string Name, string Args)> Calls { get; } = [];

        [ReadOnlyTool]
        [Description("Hotels on sale at a destination, cheapest first.")]
        public HotelSearchResult SearchHotels(
            [Description("Destination code, such as PMI.")] string destination,
            [Description("Nights of stay; 7 when omitted.")] int nights = 7)
        {
            Calls.Add((nameof(SearchHotels), $"{destination}/{nights}"));
            return new HotelSearchResult(destination, [new HotelOffer("H1", "Sea View", 120.5m), new HotelOffer("H2", "Old Town", 99m)]);
        }

        [Description("Books a hotel for the signed-in customer.")]
        public Task<Booking> BookHotel(string hotelCode, int nights, CancellationToken ct)
        {
            Calls.Add((nameof(BookHotel), $"{hotelCode}/{nights}"));
            return Task.FromResult(new Booking("B-1", hotelCode, nights));
        }

        [HiddenTool]
        public void Reset() => Calls.Clear();
    }

    private static OpenUILibrary Library() => OpenUILibrary.CreateBuilder("hotels")
        .Root("Stack")
        .Add(new ComponentSpec("Stack", "Lays out its children", [new PropSpec("children", new ArrayShape(new ComponentRefShape([])), true)]))
        .Add(new ComponentSpec("Metric", "One headline number", [new PropSpec("label", TypeShape.String, true), new PropSpec("value", TypeShape.Number, true)]))
        .Build();

    [Fact]
    public void Methods_become_tools_with_their_effect_and_schemas()
    {
        var contract = OpenUIToolContract.FromMethods(new HotelTools());

        Assert.Equal(["BookHotel", "SearchHotels"], contract.ToolNames.Order());
        Assert.Equal(OpenUIToolEffect.Read, contract.GetEffect("SearchHotels"));
        Assert.Equal(OpenUIToolEffect.Mutating, contract.GetEffect("BookHotel"));
        Assert.False(contract.Contains("Reset"));

        var search = contract.Descriptors.Single(d => d.Name == "SearchHotels");
        Assert.Equal("Hotels on sale at a destination, cheapest first.", search.Description);
        Assert.Equal(["destination", "nights"], search.InputSchema!.Value.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["destination"], search.InputSchema!.Value.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.NotNull(search.OutputSchema);
        Assert.Contains("offers", search.OutputSchema!.Value.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.True(search.Annotations!.Value.GetProperty("readOnlyHint").GetBoolean());

        var book = contract.Descriptors.Single(d => d.Name == "BookHotel");
        Assert.Null(book.Annotations);
        // The cancellation token is the host's, not a parameter the model fills in.
        Assert.Equal(["hotelCode", "nights"], book.InputSchema!.Value.GetProperty("properties").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void The_prompt_prints_the_same_tools_the_runtime_runs()
    {
        var contract = OpenUIToolContract.FromMethods(new HotelTools());

        var prompt = SystemPrompt.Generate(Library().ToSpec(), contract.Apply());

        Assert.Contains("SearchHotels(destination: string, nights?: number)", prompt, StringComparison.Ordinal);
        Assert.Contains("Hotels on sale at a destination, cheapest first.", prompt, StringComparison.Ordinal);
        Assert.Contains("BookHotel(hotelCode: string, nights: number)", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Reset()", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Program_arguments_bind_to_typed_parameters_and_results_come_back_as_values()
    {
        var tools = new HotelTools();
        var contract = OpenUIToolContract.FromMethods(tools);
        var args = OuiValue.FromJson(JsonDocument.Parse("""{"destination":"PMI","nights":3}""").RootElement);

        var result = await contract.InvokeAsync("SearchHotels", args, CancellationToken.None);

        Assert.Equal([("SearchHotels", "PMI/3")], tools.Calls);
        Assert.True(result.TryGetObject(out var fields));
        Assert.Equal("PMI", fields["destination"].ToString());
        Assert.True(fields["offers"].TryGetArray(out var offers));
        Assert.Equal(2, offers.Items.Length);
        Assert.True(offers.Items[0].TryGetObject(out var first));
        Assert.True(first["pricePerNight"].TryGetNumber(out var price));
        Assert.Equal(120.5, price);
    }

    [Fact]
    public async Task Optional_parameters_take_their_defaults_when_the_program_omits_them()
    {
        var tools = new HotelTools();
        var contract = OpenUIToolContract.FromMethods(tools);

        await contract.InvokeAsync("SearchHotels", OuiValue.FromJson(JsonDocument.Parse("""{"destination":"AYT"}""").RootElement), CancellationToken.None);

        Assert.Equal([("SearchHotels", "AYT/7")], tools.Calls);
    }

    [Fact]
    public async Task A_query_in_a_streamed_program_runs_through_the_contract()
    {
        var tools = new HotelTools();
        var contract = OpenUIToolContract.FromMethods(tools);
        await using var session = OpenUISession.Create(Library(), new OpenUISessionOptions { Tools = contract });

        await session.ConsumeAsync(Reply());
        await session.WhenIdleAsync();

        var page = session.Current;
        Assert.Empty(page.Errors);
        Assert.Equal([("SearchHotels", "PMI/7")], tools.Calls);
        Assert.True(page.Root!["children"].Value.TryGetArray(out var children));
        Assert.True(children.Items[0].TryGetComponent(out var metric));
        Assert.True(metric["value"].Value.TryGetNumber(out var value));
        Assert.Equal(99, value);

        static async IAsyncEnumerable<string> Reply()
        {
            yield return "found = Query(\"SearchHotels\", {destination: \"PMI\"}, {offers: []})\nroot = Stack([Met";
            await Task.Yield();
            yield return "ric(\"Cheapest\", found.offers[1].pricePerNight)])\n";
        }
    }

    [Fact]
    public void Effects_can_come_from_mcp_style_annotations_or_an_override()
    {
        var annotated = AIFunctionFactory.Create(() => 1, new AIFunctionFactoryOptions { Name = "count", AdditionalProperties = new Dictionary<string, object?> { ["readOnlyHint"] = true } });
        var plain = AIFunctionFactory.Create(() => 1, "plain");
        var forced = AIFunctionFactory.Create(() => 1, "forced");

        var contract = OpenUIToolContract.Create([annotated, plain, forced], f => f.Name == "forced" ? OpenUIToolEffect.Read : null);

        Assert.Equal(OpenUIToolEffect.Read, contract.GetEffect("count"));
        Assert.Equal(OpenUIToolEffect.Mutating, contract.GetEffect("plain"));
        Assert.Equal(OpenUIToolEffect.Read, contract.GetEffect("forced"));
    }

    [Fact]
    public void Two_tools_of_one_name_are_refused()
    {
        var a = AIFunctionFactory.Create(() => 1, "same");
        var b = AIFunctionFactory.Create(() => 2, "same");

        Assert.Throws<ArgumentException>(() => OpenUIToolContract.Create(a, b));
    }
}
