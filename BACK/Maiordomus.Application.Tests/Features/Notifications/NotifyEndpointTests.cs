using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Maiordomus.Application.Common.Abstractions;
using Maiordomus.Application.Common.Entities;
using Maiordomus.Application.Features.Notifications.SendNotification;
using Maiordomus.Application.Tests.Support;
using Maiordomus.Host.Endpoints.Notify;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Maiordomus.Application.Tests.Features.Notifications;

public class NotifyEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RecordingNotifier _notifier = new();

    private TestHostFactory Factory()
    {
        var factory = new TestHostFactory();
        factory.TestServices = services =>
        {
            services.RemoveAll<IUserNotifier>();
            services.AddSingleton<IUserNotifier>(_notifier);
        };
        return factory;
    }

    private static async Task<(HttpClient Session, HttpClient Bearer, Guid UserId)> ClientsAsync(TestHostFactory factory, string email)
    {
        var session = await factory.SignedInClientAsync(email);
        var created = await (await session.PostAsJsonAsync("/api/tokens", new { name = "pc" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);
        var bearer = factory.CreateHttpsClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.GetProperty("token").GetString());
        await using var db = factory.Db();
        return (session, bearer, db.Set<User>().Single(u => u.Email == email).Id);
    }

    [Fact]
    public async Task A_token_sends_the_text_to_its_owners_chat_marked_as_a_notification()
    {
        using var factory = Factory();
        var (_, bearer, userId) = await ClientsAsync(factory, "ana@example.com");

        var response = await bearer.PostAsJsonAsync("/api/notify", new { text = "  build finished  " }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("delivered").GetBoolean());
        Assert.Equal([(userId, SendNotificationHandler.Prefix + "build finished")], _notifier.Sent);
    }

    [Fact]
    public async Task Without_a_linked_chat_it_answers_not_delivered()
    {
        using var factory = Factory();
        var (_, bearer, _) = await ClientsAsync(factory, "ana@example.com");
        _notifier.Deliver = false;

        var body = await (await bearer.PostAsJsonAsync("/api/notify", new { text = "x" }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.False(body.GetProperty("delivered").GetBoolean());
    }

    [Fact]
    public async Task The_session_cookie_is_rejected()
    {
        using var factory = Factory();
        var (session, _, _) = await ClientsAsync(factory, "ana@example.com");

        var response = await session.PostAsJsonAsync("/api/notify", new { text = "x" }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public async Task Anonymous_requests_are_rejected()
    {
        using var factory = Factory();

        var response = await factory.CreateHttpsClient().PostAsJsonAsync("/api/notify", new { text = "x" }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("   ", "msnNotifyTextRequired")]
    [InlineData(null, "msnNotifyTextRequired")]
    [InlineData("1001", "msnNotifyTextTooLong")]
    public async Task Blank_or_too_long_text_is_a_business_error(string? text, string code)
    {
        using var factory = Factory();
        var (_, bearer, _) = await ClientsAsync(factory, "ana@example.com");
        var sent = text == "1001" ? new string('x', SendNotificationHandler.MaxTextLength + 1) : text;

        var body = await (await bearer.PostAsJsonAsync("/api/notify", new { text = sent }, Ct)).Content.ReadFromJsonAsync<JsonElement>(Ct);

        Assert.Equal(code, body.GetProperty("message").GetString());
        Assert.Empty(_notifier.Sent);
    }

    [Fact]
    public async Task Exactly_1000_characters_are_accepted()
    {
        using var factory = Factory();
        var (_, bearer, _) = await ClientsAsync(factory, "ana@example.com");

        var response = await bearer.PostAsJsonAsync("/api/notify", new { text = new string('x', SendNotificationHandler.MaxTextLength) }, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(_notifier.Sent);
    }

    [Fact]
    public async Task Each_user_gets_30_notifications_per_hour_and_the_limit_is_per_user()
    {
        using var factory = Factory();
        var (_, ana, _) = await ClientsAsync(factory, "ana@example.com");
        var (_, bob, _) = await ClientsAsync(factory, "bob@example.com");

        for (var i = 0; i < NotifyEndpoint.PermitsPerHour; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await ana.PostAsJsonAsync("/api/notify", new { text = $"n{i}" }, Ct)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await ana.PostAsJsonAsync("/api/notify", new { text = "one too many" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bob.PostAsJsonAsync("/api/notify", new { text = "bob" }, Ct)).StatusCode);
        Assert.Equal(NotifyEndpoint.PermitsPerHour + 1, _notifier.Sent.Count);
    }

    private sealed class RecordingNotifier : IUserNotifier
    {
        public bool Deliver { get; set; } = true;
        public List<(Guid UserId, string Text)> Sent { get; } = [];

        public Task<bool> NotifyAsync(Guid userId, string text, CancellationToken ct)
        {
            lock (Sent)
            {
                Sent.Add((userId, text));
            }

            return Task.FromResult(Deliver);
        }
    }
}
