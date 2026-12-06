using OpenUI.Lang.Values;

namespace OpenUI.Lang.Runtime;

/// <summary>Where a tool call is (language.md, section 6.4).</summary>
public enum OpenUIToolCallStatus
{
    /// <summary>Called and not answered yet (section 6.4).</summary>
    Running,

    /// <summary>Returned a value (section 6.4).</summary>
    Succeeded,

    /// <summary>Threw; <see cref="OpenUIToolCall.Error"/> says what (section 8.2).</summary>
    Failed,

    /// <summary>Cancelled before it answered, as when the program changed what it asks for (section 6.1).</summary>
    Cancelled,
}

/// <summary>One call a program made to a host tool, as <see cref="OpenUIToolCallLog"/> saw it. Immutable: each change is a new record (language.md, section 6.4).</summary>
/// <param name="Id">The call's number in its log, from 1.</param>
/// <param name="Name">The tool.</param>
/// <param name="Args">The arguments the program passed.</param>
/// <param name="StartedAt">When it was called.</param>
/// <param name="Status">Where it is.</param>
/// <param name="Duration">How long it took; null while it runs.</param>
/// <param name="Result">What it returned, once it succeeded.</param>
/// <param name="Error">What it threw, once it failed. Only an <see cref="OpenUIToolException"/>'s message is meant for users.</param>
public sealed record OpenUIToolCall(
    int Id,
    string Name,
    OuiValue Args,
    DateTimeOffset StartedAt,
    OpenUIToolCallStatus Status,
    TimeSpan? Duration = null,
    OuiValue? Result = null,
    Exception? Error = null);

/// <summary>
/// A tool provider that passes every call to another and records it, so a host can show which tools a program
/// called, how long each took and what came back: progress while they run and a report after.
/// Pass it to the renderer instead of the provider it wraps; use one per rendered program (language.md, section 6.4).
/// </summary>
public sealed class OpenUIToolCallLog : IOpenUIToolProvider
{
    private readonly IOpenUIToolProvider _inner;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly List<OpenUIToolCall> _calls = [];

    /// <param name="inner">The tools that answer (section 6.4).</param>
    /// <param name="time">The clock; the system clock by default.</param>
    public OpenUIToolCallLog(IOpenUIToolProvider inner, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised, on the calling thread, when a call starts or ends. Handlers must not throw (section 6.4).</summary>
    public event Action<OpenUIToolCall>? Changed;

    /// <summary>The calls so far, in the order they started (section 6.4).</summary>
    public IReadOnlyList<OpenUIToolCall> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> ToolNames => _inner.ToolNames;

    /// <inheritdoc />
    public bool Contains(string name) => _inner.Contains(name);

    /// <inheritdoc />
    public OpenUIToolEffect GetEffect(string name) => _inner.GetEffect(name);

    /// <inheritdoc />
    public async ValueTask<OuiValue> InvokeAsync(string name, OuiValue args, CancellationToken ct)
    {
        var start = _time.GetTimestamp();
        OpenUIToolCall call;
        lock (_gate)
        {
            call = new OpenUIToolCall(_calls.Count + 1, name, args, _time.GetUtcNow(), OpenUIToolCallStatus.Running);
            _calls.Add(call);
        }

        Changed?.Invoke(call);
        try
        {
            var result = await _inner.InvokeAsync(name, args, ct);
            Update(call with { Status = OpenUIToolCallStatus.Succeeded, Duration = _time.GetElapsedTime(start), Result = result });
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Update(call with { Status = OpenUIToolCallStatus.Cancelled, Duration = _time.GetElapsedTime(start) });
            throw;
        }
        catch (Exception ex)
        {
            Update(call with { Status = OpenUIToolCallStatus.Failed, Duration = _time.GetElapsedTime(start), Error = ex });
            throw;
        }
    }

    private void Update(OpenUIToolCall call)
    {
        lock (_gate)
        {
            _calls[call.Id - 1] = call;
        }

        Changed?.Invoke(call);
    }
}
