using Maiordomus.Application.Exceptions;
using Microsoft.AspNetCore.Diagnostics;

namespace Maiordomus.Host.Endpoints;

/// <summary>
/// One error contract for the whole API. A broken rule is HTTP 200 with a stable code in
/// <c>message</c>; "not found" is 404 and a lost optimistic-concurrency race 409, with the same envelope; anything unexpected is logged
/// (path only, never the query) and answered with a fixed code, never the exception text.
/// </summary>
public static class ApiExceptionHandler
{
    public static WebApplication UseApiExceptionHandler(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            // Without this the middleware rethrows when the handler answers 404.
            AllowStatusCode404Response = true,
            ExceptionHandler = async context =>
            {
                var exception = context.Features.Get<IExceptionHandlerPathFeature>()?.Error;

                switch (exception)
                {
                    case NotFoundException notFound:
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        await context.Response.WriteAsJsonAsync(ErrorResponse.Business(notFound.Code));
                        return;
                    case ConflictException conflict:
                        context.Response.StatusCode = StatusCodes.Status409Conflict;
                        await context.Response.WriteAsJsonAsync(ErrorResponse.Business(conflict.Code));
                        return;
                    case BusinessException business:
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsJsonAsync(ErrorResponse.Business(business.Code));
                        return;
                    case BadHttpRequestException:
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        await context.Response.WriteAsJsonAsync(ErrorResponse.Business(ErrorCodes.BadRequest));
                        return;
                }

                var request = context.Request;
                context.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(nameof(ApiExceptionHandler))
                    .LogError(exception, "Unhandled error on {Method} {Path}", request.Method, request.Path);

                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsJsonAsync(new ErrorResponse
                {
                    Code = 400,
                    Message = ErrorCodes.GeneralError,
                    Msn = ErrorCodes.GeneralError
                });
            }
        });

        return app;
    }
}

public sealed class ErrorResponse
{
    public int Code { get; init; }
    public string? Message { get; init; }
    public string Msn { get; init; } = string.Empty;

    public static ErrorResponse Business(string code) => new()
    {
        Code = 400,
        Message = code,
        Msn = ErrorCodes.BusinessException
    };
}
