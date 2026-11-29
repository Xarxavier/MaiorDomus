namespace Maiordomus.Application.Features.Telegram.CreateLinkCode;

public interface ICreateLinkCodeHandler
{
    /// <summary>Issues a single-use code the user sends to the bot (<c>/start &lt;code&gt;</c>) to link their chat.</summary>
    Task<CreateLinkCodeResponse> ExecuteAsync(CancellationToken ct, CreateLinkCodeRequest request);
}
