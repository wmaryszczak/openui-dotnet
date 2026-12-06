using OpenUI.Lang.Core.Tests.Conformance;
using OpenUI.Lang.Library;
using OpenUI.Lang.Runtime;
using OpenUI.Lang.Values;

namespace OpenUI.Lang.Core.Tests.Runtime;

public class ToolCallLogTests
{
    private static OpenUILibrary Library { get; } = ConformanceAdapter.CreateLibrary(FixtureCatalog.LoadLibrary());

    [Fact]
    public async Task Records_the_calls_a_program_makes_with_their_arguments_and_results()
    {
        var tools = new OpenUITools()
            .Add("ok", OpenUIToolEffect.Read, (args, _) => ValueTask.FromResult<OuiValue>("found"))
            .Add("bad", OpenUIToolEffect.Read, (_, _) => throw new OpenUIToolException("No access.", Diagnostics.OpenUIErrorCode.ToolError));
        var log = new OpenUIToolCallLog(tools);
        var changes = new List<OpenUIToolCall>();
        log.Changed += changes.Add;
        await using var session = OpenUISession.Create(Library, new OpenUISessionOptions { Tools = log });

        session.Load("a = Query(\"ok\", {id: 1})\nb = Query(\"bad\", {id: 2})\nroot = Stack([])\n");
        await session.WhenIdleAsync();

        var calls = log.Calls.OrderBy(c => c.Name).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(("bad", OpenUIToolCallStatus.Failed, "No access."), (calls[0].Name, calls[0].Status, calls[0].Error?.Message));
        Assert.Equal(("ok", OpenUIToolCallStatus.Succeeded), (calls[1].Name, calls[1].Status));
        Assert.Equal((OuiValue)"found", calls[1].Result);
        Assert.True(calls[1].Args.TryGetObject(out var args) && args["id"].Equals((OuiValue)1));
        Assert.All(calls, c => Assert.NotNull(c.Duration));
        Assert.Equal(4, changes.Count);
        Assert.Equal(2, changes.Count(c => c.Status == OpenUIToolCallStatus.Running));
    }

    [Fact]
    public async Task Records_a_cancelled_call_as_cancelled()
    {
        var log = new OpenUIToolCallLog(new OpenUITools().Add("slow", OpenUIToolEffect.Read, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return OuiValue.Null;
        }));
        using var cts = new CancellationTokenSource();

        var call = log.InvokeAsync("slow", OuiValue.Null, cts.Token);
        Assert.Equal(OpenUIToolCallStatus.Running, Assert.Single(log.Calls).Status);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call);
        Assert.Equal(OpenUIToolCallStatus.Cancelled, Assert.Single(log.Calls).Status);
    }
}
