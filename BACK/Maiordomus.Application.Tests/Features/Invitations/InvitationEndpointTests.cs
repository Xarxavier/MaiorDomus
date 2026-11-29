using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Application.Tests.Support;

namespace Maiordomus.Application.Tests.Features.Invitations;

public class InvitationEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Anonymous_callers_get_401_and_non_admins_403()
    {
        using var factory = new TestHostFactory();
        var user = await factory.SignedInClientAsync("ana@example.com");

        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateHttpsClient().GetAsync("/api/admin/invitations", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/invitations", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync("/api/admin/invitations", new { }, Ct)).StatusCode);
    }

    [Fact]
    public async Task An_admin_creates_and_lists_invitations()
    {
        using var factory = new TestHostFactory();
        var admin = await factory.SignedInClientAsync("boss@example.com", isAdmin: true);

        var created = await admin.PostAsJsonAsync("/api/admin/invitations", new { email = "new@example.com", note = "sister" }, Ct);
        var invitation = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var code = invitation.GetProperty("code").GetString();
        Assert.False(string.IsNullOrEmpty(code));
        Assert.True(invitation.TryGetProperty("expiresAt", out _));

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/admin/invitations", Ct);
        var item = Assert.Single(list.EnumerateArray());
        Assert.Equal(code, item.GetProperty("code").GetString());
        Assert.Equal("new@example.com", item.GetProperty("email").GetString());
        Assert.Equal("sister", item.GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("usedAt").ValueKind);
    }

    [Fact]
    public async Task An_invited_address_signs_up_with_the_invitation_code()
    {
        using var factory = new TestHostFactory();
        var admin = await factory.SignedInClientAsync("boss@example.com", isAdmin: true);
        var invitation = await (await admin.PostAsJsonAsync("/api/admin/invitations", new { }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var newcomer = factory.CreateHttpsClient();

        await newcomer.PostAsJsonAsync("/api/auth/request-code", new { email = "new@example.com", invitationCode = invitation.GetProperty("code").GetString() }, Ct);
        var code = await factory.LatestCodeForAsync("new@example.com");
        var verified = await newcomer.PostAsJsonAsync("/api/auth/verify", new { email = "new@example.com", code }, Ct);

        Assert.Equal("new@example.com", (await verified.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("user").GetProperty("email").GetString());
        var list = await admin.GetFromJsonAsync<JsonElement>("/api/admin/invitations", Ct);
        Assert.NotEqual(JsonValueKind.Null, Assert.Single(list.EnumerateArray()).GetProperty("usedAt").ValueKind);
    }
}
