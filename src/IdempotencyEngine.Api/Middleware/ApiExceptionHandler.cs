using System.Diagnostics;
using IdempotencyEngine.Domain.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace IdempotencyEngine.Api.Middleware;

/// <summary>
/// Centralized exception handler mapping domain and PostgreSQL exceptions to RFC 7807 ProblemDetails
/// without leaking internal database details.
/// </summary>
public sealed class ApiExceptionHandler : IExceptionHandler
{
    private readonly IProblemDetailsService _problemDetailsService;
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(
        IProblemDetailsService problemDetailsService,
        ILogger<ApiExceptionHandler> logger)
    {
        _problemDetailsService = problemDetailsService ?? throw new ArgumentNullException(nameof(problemDetailsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;
        var pgEx = FindPostgresException(exception);

        ProblemDetails problem;
        int statusCode;

        switch (exception)
        {
            case AdvisoryLockTimeoutException lockEx:
                statusCode = StatusCodes.Status503ServiceUnavailable;
                httpContext.Response.Headers["Retry-After"] = lockEx.RetryAfterSeconds.ToString();
                _logger.LogWarning(lockEx, "Advisory lock timeout for request {Path} (TraceId={TraceId})", httpContext.Request.Path, traceId);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Service Unavailable",
                    Status = statusCode,
                    Detail = "The service is temporarily busy acquiring a resource lock. Please retry.",
                    Instance = httpContext.Request.Path
                };
                break;

            // Raised by Kestrel, for example 413 when a body exceeds [RequestSizeLimit]; keep its status code.
            case BadHttpRequestException badRequest:
                statusCode = badRequest.StatusCode;
                _logger.LogWarning("Request rejected with {StatusCode} on {Path} (TraceId={TraceId})", statusCode, httpContext.Request.Path, traceId);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = statusCode == StatusCodes.Status413PayloadTooLarge ? "Payload Too Large" : "Bad Request",
                    Status = statusCode,
                    Detail = statusCode == StatusCodes.Status413PayloadTooLarge
                        ? "The request body is larger than this endpoint accepts."
                        : "The request could not be read.",
                    Instance = httpContext.Request.Path
                };
                break;

            case UnknownDomainException domainEx:
                statusCode = StatusCodes.Status422UnprocessableEntity;
                _logger.LogWarning("Unknown domain '{Domain}' on {Path} (TraceId={TraceId})", domainEx.Domain, httpContext.Request.Path, traceId);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Unknown domain",
                    Status = statusCode,
                    Detail = domainEx.Message,
                    Instance = httpContext.Request.Path
                };
                problem.Extensions["valid_domains"] = domainEx.ValidDomains;
                problem.Extensions["valid_kinds"] = new[] { "error", "problem", "decision" };
                break;

            case DomainValidationException validationEx:
                statusCode = StatusCodes.Status422UnprocessableEntity;
                _logger.LogWarning("Validation failed on {Path} (TraceId={TraceId}): {Errors}", httpContext.Request.Path, traceId, validationEx.Message);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Validation failed",
                    Status = statusCode,
                    Detail = validationEx.Message,
                    Instance = httpContext.Request.Path
                };
                problem.Extensions["errors"] = validationEx.Errors;
                break;

            case ResourceNotFoundException notFoundEx:
                statusCode = StatusCodes.Status404NotFound;
                _logger.LogInformation("Resource not found on {Path} (TraceId={TraceId}): {Message}", httpContext.Request.Path, traceId, notFoundEx.Message);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Not Found",
                    Status = statusCode,
                    Detail = notFoundEx.Message,
                    Instance = httpContext.Request.Path
                };
                break;

            case ConflictException conflictEx:
                statusCode = StatusCodes.Status409Conflict;
                _logger.LogWarning("Conflict on {Path} (TraceId={TraceId}): {Message}", httpContext.Request.Path, traceId, conflictEx.Message);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Conflict",
                    Status = statusCode,
                    Detail = conflictEx.Message,
                    Instance = httpContext.Request.Path
                };
                if (conflictEx.CurrentId.HasValue)
                {
                    problem.Extensions["current_solution_id"] = conflictEx.CurrentId.Value;
                }
                break;

            case not null when pgEx is not null && pgEx.SqlState == PostgresErrorCodes.UniqueViolation:
                statusCode = StatusCodes.Status409Conflict;
                _logger.LogWarning(pgEx, "Unique constraint conflict on {Path} (TraceId={TraceId})", httpContext.Request.Path, traceId);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Conflict",
                    Status = statusCode,
                    Detail = "A concurrent update conflicted with this operation. Re-fetch and retry.",
                    Instance = httpContext.Request.Path
                };
                break;

            case not null when pgEx is not null && (
                pgEx.SqlState == PostgresErrorCodes.ForeignKeyViolation ||
                pgEx.SqlState == PostgresErrorCodes.CheckViolation ||
                pgEx.SqlState == PostgresErrorCodes.NotNullViolation ||
                pgEx.SqlState == PostgresErrorCodes.NumericValueOutOfRange ||
                // NUL bytes: Postgres rejects them in text (22021) and jsonb (22P05).
                pgEx.SqlState == PostgresErrorCodes.CharacterNotInRepertoire ||
                pgEx.SqlState == PostgresErrorCodes.UntranslatableCharacter):
                statusCode = StatusCodes.Status422UnprocessableEntity;
                _logger.LogWarning(pgEx, "Database constraint violation {SqlState} on {Path} (TraceId={TraceId})", pgEx.SqlState, httpContext.Request.Path, traceId);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Unprocessable Entity",
                    Status = statusCode,
                    Detail = "The request could not be processed because it violated a data validation rule.",
                    Instance = httpContext.Request.Path
                };
                break;

            default:
                statusCode = StatusCodes.Status500InternalServerError;
                _logger.LogError(exception, "Unhandled exception on {Path} (TraceId={TraceId})", httpContext.Request.Path, traceId);
                problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                    Title = "Internal Server Error",
                    Status = statusCode,
                    Detail = "An unexpected internal error occurred.",
                    Instance = httpContext.Request.Path
                };
                break;
        }

        problem.Extensions["traceId"] = traceId;
        httpContext.Response.StatusCode = statusCode;

        return await _problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception
        }).ConfigureAwait(false);
    }

    private static PostgresException? FindPostgresException(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is PostgresException pgEx)
            {
                return pgEx;
            }
        }
        return null;
    }
}
