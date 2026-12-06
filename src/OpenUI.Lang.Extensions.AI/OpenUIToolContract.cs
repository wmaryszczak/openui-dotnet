using System.Collections.Immutable;
using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenUI.Lang.Prompting;
using OpenUI.Lang.Runtime;
using OpenUI.Lang.Values;

namespace OpenUI.Lang.Extensions.AI;

/// <summary>
/// The tools of a host written once, as <see cref="AIFunction"/>s, and read two ways: as the
/// <see cref="IOpenUIToolProvider"/> a program's <c>Query</c> and <c>Mutation</c> call (language.md,
/// section 6.4) and as the <see cref="ToolDescriptor"/>s the system prompt prints so the model can bind
/// a page to them (prompt.md, section 4.2). The names, descriptions and JSON Schemas come from the
/// functions, so the prompt and the runtime cannot disagree. The same functions can also be served over
/// MCP by the host, which keeps one contract across the renderer and any outside agent.
/// </summary>
public sealed class OpenUIToolContract : IOpenUIToolProvider
{
    private readonly ImmutableDictionary<string, Tool> _tools;

    private OpenUIToolContract(ImmutableDictionary<string, Tool> tools, ImmutableArray<AIFunction> functions, ImmutableArray<ToolDescriptor> descriptors)
    {
        _tools = tools;
        Functions = functions;
        Descriptors = descriptors;
    }

    /// <summary>An empty contract: no tools, nothing printed.</summary>
    public static OpenUIToolContract Empty { get; } = new(ImmutableDictionary<string, Tool>.Empty.WithComparers(StringComparer.Ordinal), [], []);

    /// <summary>The functions, in the order given.</summary>
    public ImmutableArray<AIFunction> Functions { get; }

    /// <summary>The same tools as the system prompt describes them, for <see cref="PromptOptions.Tools"/>.</summary>
    public ImmutableArray<ToolDescriptor> Descriptors { get; }

    /// <inheritdoc/>
    public IReadOnlyCollection<string> ToolNames => _tools.Keys.ToArray();

    /// <summary>
    /// Builds the contract from functions. Each one's effect is the first of: <paramref name="effectOf"/>
    /// when given and not null; <see cref="ReadOnlyToolAttribute"/> on its method; a true
    /// <c>readOnlyHint</c> in its <see cref="AITool.AdditionalProperties"/>, as MCP annotations carry;
    /// otherwise mutating.
    /// </summary>
    /// <param name="functions">The tools. Two with the same name is an error.</param>
    /// <param name="effectOf">An override of the effect per function, or null to decide as above.</param>
    public static OpenUIToolContract Create(IEnumerable<AIFunction> functions, Func<AIFunction, OpenUIToolEffect?>? effectOf = null)
    {
        ArgumentNullException.ThrowIfNull(functions);
        var tools = ImmutableDictionary.CreateBuilder<string, Tool>(StringComparer.Ordinal);
        var list = ImmutableArray.CreateBuilder<AIFunction>();
        var descriptors = ImmutableArray.CreateBuilder<ToolDescriptor>();
        foreach (var function in functions)
        {
            ArgumentNullException.ThrowIfNull(function, nameof(functions));
            if (tools.ContainsKey(function.Name))
            {
                throw new ArgumentException($"Two tools are named '{function.Name}'.", nameof(functions));
            }

            var effect = effectOf?.Invoke(function) ?? EffectOf(function);
            tools.Add(function.Name, new Tool(function, effect));
            list.Add(function);
            descriptors.Add(Describe(function, effect));
        }

        return new OpenUIToolContract(tools.ToImmutable(), list.ToImmutable(), descriptors.ToImmutable());
    }

    /// <summary>Builds the contract from functions.</summary>
    public static OpenUIToolContract Create(params AIFunction[] functions) => Create((IEnumerable<AIFunction>)functions);

    /// <summary>
    /// Builds the contract from the public instance methods <paramref name="target"/> declares, each
    /// turned into a function by <see cref="AIFunctionFactory"/>. Its <see cref="DescriptionAttribute"/>
    /// is the tool's description and those of its parameters theirs; <see cref="ReadOnlyToolAttribute"/>
    /// marks the ones a <c>Query</c> may call. Methods marked <see cref="HiddenToolAttribute"/> and
    /// those of <see cref="object"/> are skipped.
    /// </summary>
    /// <typeparam name="T">The class whose methods are the tools.</typeparam>
    /// <param name="target">The instance the methods run on.</param>
    /// <param name="options">Passed to <see cref="AIFunctionFactory"/> for every method, or null for the defaults.</param>
    public static OpenUIToolContract FromMethods<T>(T target, AIFunctionFactoryOptions? options = null) where T : class
    {
        ArgumentNullException.ThrowIfNull(target);
        var methods = typeof(T)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttribute<HiddenToolAttribute>() is null)
            .OrderBy(m => m.MetadataToken);
        return Create(methods.Select(m => AIFunctionFactory.Create(m, target, options)));
    }

    /// <summary>
    /// <paramref name="options"/> with these tools printed, or fresh options when null. The prompt then
    /// tells the model to bind pages to them through <c>Query</c> and <c>Mutation</c> rather than to
    /// write the data itself.
    /// </summary>
    public PromptOptions Apply(PromptOptions? options = null) => (options ?? new PromptOptions()) with { Tools = Descriptors };

    /// <inheritdoc/>
    public bool Contains(string name) => _tools.ContainsKey(name);

    /// <inheritdoc/>
    public OpenUIToolEffect GetEffect(string name) => _tools[name].Effect;

    /// <inheritdoc/>
    public async ValueTask<OuiValue> InvokeAsync(string name, OuiValue args, CancellationToken ct)
    {
        var function = _tools[name].Function;
        var result = await function.InvokeAsync(ToArguments(args), ct).ConfigureAwait(false);
        return ToValue(result, function);
    }

    /// <summary>The effect a function declares, as <see cref="Create(IEnumerable{AIFunction}, Func{AIFunction, Nullable{OpenUIToolEffect}})"/> decides it without an override.</summary>
    public static OpenUIToolEffect EffectOf(AIFunction function)
    {
        ArgumentNullException.ThrowIfNull(function);
        if (function.UnderlyingMethod?.GetCustomAttribute<ReadOnlyToolAttribute>() is not null)
        {
            return OpenUIToolEffect.Read;
        }

        if (function.AdditionalProperties.TryGetValue("readOnlyHint", out var hint) && IsTrue(hint))
        {
            return OpenUIToolEffect.Read;
        }

        return OpenUIToolEffect.Mutating;
    }

    private static bool IsTrue(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        _ => false,
    };

    private static ToolDescriptor Describe(AIFunction function, OpenUIToolEffect effect) => new(
        function.Name,
        string.IsNullOrWhiteSpace(function.Description) ? null : function.Description,
        function.JsonSchema,
        function.ReturnJsonSchema,
        effect == OpenUIToolEffect.Read ? ReadOnlyAnnotations : null);

    private static readonly JsonElement ReadOnlyAnnotations = JsonDocument.Parse("""{"readOnlyHint":true}""").RootElement;

    // The program's argument object becomes one JsonElement per parameter, which AIFunctionFactory binds to the method's types.
    private static AIFunctionArguments ToArguments(OuiValue args)
    {
        var arguments = new AIFunctionArguments();
        if (!args.TryGetObject(out var fields))
        {
            return arguments;
        }

        foreach (var (key, value) in fields)
        {
            arguments[key] = ToElement(value);
        }

        return arguments;
    }

    private static JsonElement ToElement(OuiValue value)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            value.WriteTo(writer);
        }

        var reader = new Utf8JsonReader(buffer.WrittenSpan);
        return JsonElement.ParseValue(ref reader);
    }

    private static OuiValue ToValue(object? result, AIFunction function) => result switch
    {
        null => OuiValue.Null,
        OuiValue value => value,
        JsonElement element => OuiValue.FromJson(element),
        _ => OuiValue.FromJson(JsonSerializer.SerializeToElement(result, result.GetType(), function.JsonSerializerOptions)),
    };

    private readonly record struct Tool(AIFunction Function, OpenUIToolEffect Effect);
}

/// <summary>Keeps a public method out of <see cref="OpenUIToolContract.FromMethods{T}"/>.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class HiddenToolAttribute : Attribute;
