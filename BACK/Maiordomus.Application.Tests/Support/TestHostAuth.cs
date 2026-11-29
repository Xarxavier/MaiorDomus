using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Maiordomus.Application.Common.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Maiordomus.Application.Tests.Support;

/// <summary>Sign-in helpers for host tests: seed users, read emailed codes from the outbox, get a signed-in client.</summary>
public static partial class TestHostAuth
{
    /// <summary>HTTPS so the Secure session cookie is stored and sent back, as a browser would.</summary>
    public static HttpClient CreateHttpsClient(this TestHostFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = true });

    public static async Task<User> SeedUserAsync(this TestHostFactory factory, string email, bool isAdmin = false)
    {
        var user = new User { Id = Guid.NewGuid(), Email = email, IsAdmin = isAdmin, CreatedAt = DateTimeOffset.UtcNow };
        await using var db = factory.Db();
        db.Add(user);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return user;
    }

    /// <summary>The 6-digit code in the newest outbox email to <paramref name="email"/>.</summary>
    public static async Task<string> LatestCodeForAsync(this TestHostFactory factory, string email)
    {
        await using var db = factory.Db();
        var message = await db.Set<EmailOutboxMessage>()
            .Where(m => m.ToAddress == email)
            .OrderByDescending(m => m.CreatedAt)
            .FirstAsync(TestContext.Current.CancellationToken);
        return SixDigits().Match(message.TextBody).Value;
    }

    /// <summary>A client holding a session cookie of <paramref name="email"/>, signed in through the real endpoints.</summary>
    public static async Task<HttpClient> SignedInClientAsync(this TestHostFactory factory, string email, bool isAdmin = false)
    {
        await using (var db = factory.Db())
        {
            if (!await db.Set<User>().AnyAsync(u => u.Email == email, TestContext.Current.CancellationToken))
            {
                await factory.SeedUserAsync(email, isAdmin);
            }
        }

        var client = factory.CreateHttpsClient();
        var ct = TestContext.Current.CancellationToken;
        (await client.PostAsJsonAsync("/api/auth/request-code", new { email }, ct)).EnsureSuccessStatusCode();
        var code = await factory.LatestCodeForAsync(email);
        (await client.PostAsJsonAsync("/api/auth/verify", new { email, code }, ct)).EnsureSuccessStatusCode();
        return client;
    }

    [GeneratedRegex(@"\b\d{6}\b")]
    private static partial Regex SixDigits();
}
