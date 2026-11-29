using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;

namespace Maiordomus.Agent.Infrastructure.Hooks;

/// <summary>
/// Maps hooks to MCP tools: one tool per hook, all parameters required strings. Kept separate from
/// the SDK server wiring so listing and calling can be tested without a transport.
/// </summary>
internal sealed class HooksToolCatalog(IReadOnlyList<HookDefinition> hooks, IHookExecutor executor)
{
    private readonly Dictionary<string, HookDefinition> _byName = hooks.ToDictionary(h => h.Name, StringComparer.Ordinal);

    public IReadOnlyList<Tool> ListTools() => hooks.Select(ToTool).ToList();

    public async Task<CallToolResult> CallAsync(string name, IEnumerable<KeyValuePair<string, JsonElement>>? arguments, CancellationToken ct)
    {
        if (!_byName.TryGetValue(name, out var hook))
        {
            return Error($"Unknown hook '{name}'.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in arguments ?? [])
        {
            if (value.ValueKind != JsonValueKind.String)
            {
                return Error($"Parameter '{key}' must be a string.");
            }

            values[key] = value.GetString()!;
        }

        IReadOnlyList<string> args;
        try
        {
            args = HookArguments.Build(hook, values);
        }
        catch (HookArgumentException ex)
        {
            return Error(ex.Message);
        }

        HookExecutionResult result;
        try
        {
            result = await executor.ExecuteAsync(hook, args, ct);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return Error($"Hook '{name}' could not start: {ex.Message}");
        }

        var text = new StringBuilder()
            .Append("exitCode: ").Append(result.ExitCode).Append('\n')
            .Append(result.TimedOut ? $"timedOut: true (after {hook.Timeout.TotalSeconds:0} s)\n" : string.Empty)
            .Append("stdout:\n").Append(result.StandardOutput).Append('\n')
            .Append("stderr:\n").Append(result.StandardError)
            .ToString();

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text }],
            IsError = result.TimedOut || result.ExitCode != 0,
        };
    }

    private static Tool ToTool(HookDefinition hook)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (name, description) in hook.Parameters)
        {
            properties[name] = new JsonObject { ["type"] = "string", ["description"] = description };
            required.Add(name);
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = required,
            ["additionalProperties"] = false,
        };

        return new Tool
        {
            Name = hook.Name,
            Description = hook.Description,
            InputSchema = JsonSerializer.SerializeToElement(schema),
        };
    }

    private static CallToolResult Error(string message) => new()
    {
        Content = [new TextContentBlock { Text = message }],
        IsError = true,
    };
}
