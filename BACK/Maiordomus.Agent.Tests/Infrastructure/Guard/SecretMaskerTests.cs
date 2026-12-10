using System.Reflection;
using System.Text.RegularExpressions;
using Maiordomus.Shared;

namespace Maiordomus.Agent.Tests.Infrastructure.Guard;

/// <summary>
/// The shared secret masker (Shared/SecretMasker.cs), compiled into the agent and the Telegram adapter. Fake secrets are built at
/// run time from repeated characters and split literals, so no secret-shaped literal sits in the repository for scanners to flag.
/// </summary>
public class SecretMaskerTests
{
    private const string M = SecretMasker.Mask;

    private static string Repeat(char c, int count) => new(c, count);

    /// <summary>A PEM boundary line, put together at run time so the repository's own private-key scan never sees one.</summary>
    private static string Pem(string boundary, string kind) =>
        "-----" + boundary + " " + (kind.Length == 0 ? string.Empty : kind + " ") + "PRIVATE" + " KEY-----";

    public static TheoryData<string, string> Tokens() => new()
    {
        { "use sk-" + Repeat('a', 40) + " now", "use " + M + " now" },
        { "key sk-ant-api03-" + Repeat('B', 40), "key " + M },
        { "stripe sk_" + "live_" + Repeat('c', 24), "stripe " + M },
        { "sk_" + "test_" + Repeat('d', 24), M },
        { "rk_" + "live_" + Repeat('e', 24), M },
        { "rk_" + "test_" + Repeat('f', 24) + ".", M + "." },
        { "ghp_" + Repeat('x', 36), M },
        { "gho_" + Repeat('x', 36) + ",", M + "," },
        { "ghs_" + Repeat('x', 36), M },
        { "github_pat_" + Repeat('1', 22) + "_" + Repeat('z', 59), M },
        { "glpat-" + Repeat('q', 20), M },
        { "slack xoxb-" + Repeat('1', 12) + "-" + Repeat('a', 24), "slack " + M },
        { "xapp-1-" + Repeat('A', 11) + "-" + Repeat('9', 13), M },
        { "AKIA" + Repeat('Q', 16) + " is the id", M + " is the id" },
        { "ASIA" + Repeat('7', 16), M },
        { "AIza" + Repeat('k', 35), M },
        { "google ya29." + Repeat('g', 40), "google " + M },
        { "hf_" + Repeat('h', 34), M },
        { "npm_" + Repeat('n', 36), M },
        { "SG." + Repeat('s', 22) + "." + Repeat('t', 43), M },
        { "dop_v1_" + Repeat('a', 32) + Repeat('9', 32), M },
        { "pat " + Repeat('a', 26) + Repeat('7', 26) + " end", "pat " + M + " end" },
        { "eyJ" + Repeat('h', 20) + ".eyJ" + Repeat('p', 30) + "." + Repeat('s', 43), M },
        { "Authorization: Bearer " + Repeat('t', 30) + "==", "Authorization: Bearer " + M },
        { "Authorization: Basic " + Repeat('Q', 20) + "==", "Authorization: Basic " + M },
        { "{\"Authorization\": \"Basic " + Repeat('Q', 20) + "=\"}", "{\"Authorization\": \"Basic " + M + "\"}" },
    };

    [Theory]
    [MemberData(nameof(Tokens))]
    public void Known_token_shapes_are_hidden(string text, string expected)
    {
        var (masked, any) = SecretMasker.MaskSecrets(text);

        Assert.Equal(expected, masked);
        Assert.True(any);
    }

    public static TheoryData<string, string> KeyValues() => new()
    {
        { "password=hunter2 then", "password=" + M + " then" },
        { "DB_PASSWORD: s3cr3t!", "DB_PASSWORD: " + M },
        { "pwd = abc, next", "pwd = " + M + ", next" },
        { "client_secret=\"two words\" ok", "client_secret=\"" + M + "\" ok" },
        { "api-key: 'x y'", "api-key: '" + M + "'" },
        { "apikey=v", "apikey=" + M },
        { "GITHUB_TOKEN=abc123", "GITHUB_TOKEN=" + M },
        { "{\"password\":\"hunter2\"}", "{\"password\":\"" + M + "\"}" },
        { "{\\\"password\\\":\\\"x\\\"}", "{\\\"password\\\":\\\"" + M + "\\\"}" },
        { "{'password': 'x'}", "{'password': '" + M + "'}" },
        { "{\"password\": \"unterminated", "{\"password\": \"" + M },
        { "AWS_SECRET_ACCESS_KEY=" + Repeat('w', 40), "AWS_SECRET_ACCESS_KEY=" + M },
        { "my_secret_key: v1", "my_secret_key: " + M },
        { "private_key=abc", "private_key=" + M },
        { "passphrase: open sesame", "passphrase: " + M + " sesame" },
        { "access-key=abc", "access-key=" + M },
        { "credentials: abc", "credentials: " + M },
        { "auth_header=abc", "auth_header=" + M },
        { "secretKeyId=abc", "secretKeyId=" + M },
        { "ConnectionString=Host", "ConnectionString=" + M },
    };

    [Theory]
    [MemberData(nameof(KeyValues))]
    public void Only_the_value_of_a_key_naming_a_secret_is_hidden(string text, string expected)
    {
        var (masked, any) = SecretMasker.MaskSecrets(text);

        Assert.Equal(expected, masked);
        Assert.True(any);
    }

    [Theory]
    [InlineData("Server=db;User Id=app;Password=p@ss;Port=5432", "Server=db;User Id=app;Password=" + M + ";Port=5432")]
    [InlineData("Server=db;Password=my pass word;Port=1", "Server=db;Password=" + M + ";Port=1")]
    [InlineData("Password=a b c;Server=x", "Password=" + M + ";Server=x")]
    [InlineData("Host=x;Pwd=two words", "Host=x;Pwd=" + M)]
    [InlineData("connection string: \"Host=x;Password=y\"", "connection string: \"" + M + "\"")]
    public void A_connection_string_secret_is_hidden_up_to_the_next_semicolon_spaces_included(string text, string expected) =>
        Assert.Equal(expected, SecretMasker.MaskSecrets(text).Text);

    [Fact]
    public void The_password_of_a_url_is_hidden_and_its_user_and_host_kept()
    {
        var password = "pw" + Repeat('9', 6);

        Assert.Equal("git clone https://me:" + M + "@example.com/r.git",
            SecretMasker.MaskSecrets("git clone https://me:" + password + "@example.com/r.git").Text);
        Assert.Equal("postgres://app:" + M + "@db:5432/x", SecretMasker.MaskSecrets("postgres://app:" + password + "@db:5432/x").Text);
    }

    [Fact]
    public void Private_key_blocks_are_hidden_whole_also_when_cut_before_their_end()
    {
        var block = Pem("BEGIN", "RSA") + "\n" + Repeat('A', 64) + "\n" + Pem("END", "RSA");

        Assert.Equal("before\n" + M + "\nafter", SecretMasker.MaskSecrets("before\n" + block + "\nafter").Text);
        Assert.Equal("cut: " + M, SecretMasker.MaskSecrets("cut: " + Pem("BEGIN", "OPENSSH") + "\n" + Repeat('b', 80)).Text);
    }

    [Theory]
    [InlineData("use ghp_abc")]
    [InlineData("key sk-")]
    [InlineData("token AKIA12")]
    [InlineData("then eyJhbGci")]
    public void A_token_cut_at_the_end_of_a_truncated_prompt_is_hidden_however_short(string text)
    {
        var cut = text[..text.LastIndexOf(' ')] + " " + M;

        Assert.Equal((cut, true), SecretMasker.MaskSecrets(text, truncated: true));
        Assert.Equal((text, false), SecretMasker.MaskSecrets(text, truncated: false));
    }

    [Theory]
    [InlineData("fix the login bug in auth.ts")]
    [InlineData("pip install scikit-learn and sk-learn")]
    [InlineData("the password is hard to remember")]
    [InlineData("AKIA123 is too short")]
    [InlineData("Bearer")]
    [InlineData("see https://example.com/path@v2 for details")]
    [InlineData("password=" + M)]
    [InlineData("{\"password\":\"" + M + "\"}")]
    public void Ordinary_or_already_masked_text_is_left_alone(string text)
    {
        var (masked, any) = SecretMasker.MaskSecrets(text);

        Assert.Equal(text, masked);
        Assert.False(any);
    }

    /// <remarks>
    /// Linear time is a property of the regex engine, so it is checked as such rather than with a wall clock (which fails on a
    /// loaded machine): every pattern must use <see cref="RegexOptions.NonBacktracking"/>. Hostile input must still go through.
    /// </remarks>
    [Fact]
    public void Every_pattern_is_non_backtracking_and_hostile_input_goes_through()
    {
        var patterns = typeof(SecretMasker).GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(Regex)).Select(f => (Regex)f.GetValue(null)!).ToList();
        var hostile = string.Concat(Enumerable.Repeat("password=", 20_000)) + Pem("BEGIN", string.Empty) + Repeat('-', 50_000)
            + string.Concat(Enumerable.Repeat("eyJa.", 20_000)) + string.Concat(Enumerable.Repeat(";pwd=a b", 20_000));

        Assert.True(patterns.Count >= 8);
        Assert.All(patterns, p => Assert.True(p.Options.HasFlag(RegexOptions.NonBacktracking), p.ToString()));
        Assert.True(SecretMasker.MaskSecrets(hostile, truncated: true).Masked);
    }
}
