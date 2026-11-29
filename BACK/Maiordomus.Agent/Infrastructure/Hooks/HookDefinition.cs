namespace Maiordomus.Agent.Infrastructure.Hooks;

/// <summary>
/// One local command the user chose to expose to Claude. <see cref="Args"/> is a fixed list in
/// which <c>{param}</c> placeholders are replaced by tool arguments; the argument count never changes.
/// </summary>
internal sealed record HookDefinition(
    string Name,
    string Description,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Parameters,
    TimeSpan Timeout);

internal sealed class HooksFileException(string message) : Exception(message);

internal sealed class HookArgumentException(string message) : Exception(message);
