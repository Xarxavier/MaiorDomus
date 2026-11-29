using System.Text.Json;
using Maiordomus.Application.Exceptions;
using Maiordomus.Host.Security;
using Maiordomus.Host.Serialization;
using ModelContextProtocol;

namespace Maiordomus.Host.Mcp;

/// <summary>Shared plumbing of every MCP tool class: who is calling, and how results and errors look.</summary>
public static class McpCaller
{
    private static readonly JsonSerializerOptions Json = CreateJson();

    /// <summary>
    /// The token owner of the current request. The endpoint requires a token, so a missing user here is
    /// a wiring bug, never a client error; it is the only user id any tool may act for.
    /// </summary>
    public static Guid UserId(IHttpContextAccessor accessor) =>
        (accessor.HttpContext ?? throw new InvalidOperationException("MCP tools run only inside an HTTP request.")).User.GetUserId();

    /// <summary>
    /// Runs a use case and returns its result as compact JSON (the API's camelCase contract). Business
    /// errors become tool errors carrying the stable <c>msn*</c> code, which the model can read and act on;
    /// anything else stays a generic failure so internals never reach the model.
    /// </summary>
    public static async Task<string> RunAsync<T>(Func<Task<T>> useCase)
    {
        try
        {
            return JsonSerializer.Serialize(await useCase(), Json);
        }
        catch (BusinessException ex)
        {
            throw new McpException(ex.Code);
        }
    }

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        JsonSetup.Configure(options);
        return options;
    }
}
