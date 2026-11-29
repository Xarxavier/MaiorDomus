using System.Net;
using Maiordomus.Application.Common.Abstractions;

namespace Maiordomus.Application.Features.Auth.RequestLoginCode;

/// <summary>Builds the sign-in code email.</summary>
public static class LoginCodeEmail
{
    public const string Subject = "Your Maiordomus sign-in code";

    public static EmailMessage Create(string to, string code, int validMinutes, string? publicBaseUrl)
    {
        var expiry = $"It expires in {validMinutes} minute{(validMinutes == 1 ? string.Empty : "s")}.";
        const string ignore = "If you did not ask for it, you can ignore this email.";
        var site = string.IsNullOrWhiteSpace(publicBaseUrl) ? null : publicBaseUrl.Trim();

        var text = string.Join(Environment.NewLine,
            "Your Maiordomus sign-in code is:", string.Empty, code, string.Empty, expiry, ignore);
        if (site is not null)
        {
            text += Environment.NewLine + site;
        }

        var html = $"<p>Your Maiordomus sign-in code is:</p>"
            + $"<p style=\"font-size:24px;font-weight:bold;letter-spacing:4px\">{WebUtility.HtmlEncode(code)}</p>"
            + $"<p>{expiry}</p><p>{ignore}</p>"
            + (site is null ? string.Empty : $"<p>{WebUtility.HtmlEncode(site)}</p>");

        return new EmailMessage(to, Subject, text, html);
    }
}
