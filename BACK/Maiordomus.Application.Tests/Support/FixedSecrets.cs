using Maiordomus.Application.Common.Security;

namespace Maiordomus.Application.Tests.Support;

/// <summary>Hands out known secrets, in order, so tests can type the code that was "emailed".</summary>
public sealed class FixedSecrets : ISecretGenerator
{
    private int _loginCodes;
    private int _invitations;
    private int _tokens;

    public string NewLoginCode() => (123456 + _loginCodes++).ToString("D6");

    public string NewInvitationCode() => $"INVITE{_invitations++:D4}";

    public string NewAccessToken() => $"{AccessTokens.Prefix}test-token-{_tokens++}";
}
