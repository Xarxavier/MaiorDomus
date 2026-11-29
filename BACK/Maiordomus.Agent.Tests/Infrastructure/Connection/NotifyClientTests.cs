using System.Net;
using System.Text.Json;
using Maiordomus.Agent.Infrastructure.Connection;

namespace Maiordomus.Agent.Tests.Infrastructure.Connection;

public class NotifyClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Posts_the_text_to_api_notify_with_the_bearer_token()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"delivered":true}""");

        var result = await NotifyClient.SendAsync("https://maiordomus.example.com/base", "mdt_secret", "build done", handler, Ct);

        Assert.Equal(NotifyOutcome.Delivered, result);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://maiordomus.example.com/base/api/notify", request.Uri);
        Assert.Equal("Bearer mdt_secret", request.Authorization);
        Assert.Equal("build done", JsonDocument.Parse(request.Body).RootElement.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"delivered":false}""", NotifyOutcome.NoChat)]
    [InlineData(HttpStatusCode.TooManyRequests, "", NotifyOutcome.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, "", NotifyOutcome.Rejected)]
    [InlineData(HttpStatusCode.OK, """{"code":400,"message":"msnNotifyTextTooLong","msn":"msnBusinessException"}""", NotifyOutcome.Rejected)]
    public async Task Server_answers_map_to_outcomes(HttpStatusCode status, string body, NotifyOutcome expected)
    {
        var result = await NotifyClient.SendAsync("https://maiordomus.example.com", "mdt_x", "hi", new RecordingHandler(status, body), Ct);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_or_too_long_text_is_refused_before_any_request(string text)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, """{"delivered":true}""");

        Assert.Equal(NotifyOutcome.InvalidText, await NotifyClient.SendAsync("https://maiordomus.example.com", "mdt_x", text, handler, Ct));
        Assert.Equal(NotifyOutcome.InvalidText, await NotifyClient.SendAsync("https://maiordomus.example.com", "mdt_x", new string('x', NotifyClient.MaxTextLength + 1), handler, Ct));
        Assert.Empty(handler.Requests);
    }

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Uri, string? Authorization, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(),
                request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        }
    }
}
