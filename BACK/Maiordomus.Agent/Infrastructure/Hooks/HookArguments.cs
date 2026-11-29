namespace Maiordomus.Agent.Infrastructure.Hooks;

/// <summary>
/// Fills a hook's fixed argument template. Each template entry stays exactly one process argument
/// and values are substituted in a single pass, so a value can neither add arguments nor inject
/// another placeholder. No shell is ever involved.
/// </summary>
internal static class HookArguments
{
    public static IReadOnlyList<string> Build(HookDefinition hook, IReadOnlyDictionary<string, string> values)
    {
        foreach (var name in values.Keys)
        {
            if (!hook.Parameters.ContainsKey(name))
            {
                throw new HookArgumentException($"Hook '{hook.Name}' has no parameter '{name}'.");
            }
        }

        foreach (var name in hook.Parameters.Keys)
        {
            if (!values.TryGetValue(name, out var value))
            {
                throw new HookArgumentException($"Hook '{hook.Name}' requires parameter '{name}'.");
            }

            // NUL truncates arguments in native argv handling, which could change what actually runs.
            if (value.Contains('\0'))
            {
                throw new HookArgumentException($"Parameter '{name}' contains a NUL character.");
            }
        }

        return hook.Args
            .Select(template => HooksFile.Placeholder.Replace(
                template,
                match => hook.Parameters.ContainsKey(match.Groups[1].Value) ? values[match.Groups[1].Value] : match.Value))
            .ToList();
    }
}
