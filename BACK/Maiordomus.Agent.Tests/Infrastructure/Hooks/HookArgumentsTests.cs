using Maiordomus.Agent.Infrastructure.Hooks;

namespace Maiordomus.Agent.Tests.Infrastructure.Hooks;

public class HookArgumentsTests
{
    private static readonly HookDefinition Hook = new(
        "greet",
        "Greets someone.",
        "echo",
        ["--name={name}", "{greeting}", "fixed {literal braces}"],
        new Dictionary<string, string> { ["name"] = "Who.", ["greeting"] = "What to say." },
        TimeSpan.FromSeconds(5));

    [Fact]
    public void Placeholders_are_substituted_inside_fixed_arguments()
    {
        var args = HookArguments.Build(Hook, new Dictionary<string, string> { ["name"] = "Ada", ["greeting"] = "hello world" });

        Assert.Equal(["--name=Ada", "hello world", "fixed {literal braces}"], args);
    }

    [Fact]
    public void Values_never_split_into_extra_arguments_or_get_re_expanded()
    {
        var args = HookArguments.Build(Hook, new Dictionary<string, string> { ["name"] = "{greeting}", ["greeting"] = "a; rm -rf / && b" });

        Assert.Equal(3, args.Count);
        Assert.Equal("--name={greeting}", args[0]);
        Assert.Equal("a; rm -rf / && b", args[1]);
    }

    [Fact]
    public void Missing_parameter_is_rejected()
    {
        var error = Assert.Throws<HookArgumentException>(() =>
            HookArguments.Build(Hook, new Dictionary<string, string> { ["name"] = "Ada" }));

        Assert.Contains("greeting", error.Message);
    }

    [Fact]
    public void Unknown_parameter_is_rejected()
    {
        var error = Assert.Throws<HookArgumentException>(() => HookArguments.Build(Hook,
            new Dictionary<string, string> { ["name"] = "Ada", ["greeting"] = "hi", ["extra"] = "x" }));

        Assert.Contains("extra", error.Message);
    }

    [Fact]
    public void Nul_characters_are_rejected()
    {
        var error = Assert.Throws<HookArgumentException>(() => HookArguments.Build(Hook,
            new Dictionary<string, string> { ["name"] = "Ada\0x", ["greeting"] = "hi" }));

        Assert.Contains("NUL", error.Message);
    }
}
