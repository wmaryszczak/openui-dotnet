using OpenUI.Lang.Runtime;

namespace OpenUI.Lang.Extensions.AI;

/// <summary>
/// Marks a tool method as <see cref="OpenUIToolEffect.Read"/>, so a program's <c>Query</c> may call it
/// on load (language.md, section 6.1). A method without it counts as mutating, which only
/// <c>Mutation</c> calls after a user action (section 6.2).
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class ReadOnlyToolAttribute : Attribute;
