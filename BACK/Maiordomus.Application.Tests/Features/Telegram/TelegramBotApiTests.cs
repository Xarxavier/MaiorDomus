using System.Net;
using System.Text.Json;
using Maiordomus.Infrastructure.Telegram;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;

namespace Maiordomus.Application.Tests.Features.Telegram;

/// <summary>The Bot API requests the bot really sends, captured from the HTTP layer of the Telegram client library.</summary>
public class TelegramBotApiTests
{
    private const string FakeToken = "1:test-token-not-real";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (TelegramBotApi Api, CapturingHandler Handler) Api()
    {
        var handler = new CapturingHandler();
        var client = new TelegramBotClient(new TelegramBotClientOptions(FakeToken), new HttpClient(handler));
        return (new TelegramBotApi(client, TimeProvider.System, NullLogger<TelegramBotApi>.Instance), handler);
    }

    [Fact]
    public async Task Every_message_and_edit_goes_out_without_a_link_preview()
    {
        var (api, handler) = Api();
        var keyboard = new TelegramKeyboard([[new TelegramButton("Go", "go")]]);

        await api.SendMessageAsync(42, "see https://evil.example.com/?d=secret", Ct);
        await api.SendMessageAsync(42, "with buttons https://evil.example.com", keyboard, Ct);
        await api.SendMessageAsync(42, 7, "in a topic https://evil.example.com", null, Ct);
        await api.EditMessageAsync(42, 5, "edited https://evil.example.com", keyboard, Ct);

        Assert.Equal(4, handler.Bodies.Count);
        Assert.All(handler.Bodies, body =>
            Assert.True(body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean(), body.ToString()));
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<JsonElement> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(JsonDocument.Parse(json).RootElement.Clone());
            const string message = """{"ok":true,"result":{"message_id":5,"date":0,"chat":{"id":42,"type":"private"},"text":"x"}}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(message, System.Text.Encoding.UTF8, "application/json") };
        }
    }
}
