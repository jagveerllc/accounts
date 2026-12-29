using System.Text.Json;
using Accounts.Application.Billing;
using Accounts.Application.Common;
using Accounts.Application.Profiles;
using Accounts.Infrastructure.Persistence;
using Accounts.Infrastructure.Stripe;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ProblemException = Jagveer.Platform.Contracts.Problems.ProblemException;

namespace Accounts.Api.Errors;

/// <summary>
/// Turns exceptions into RFC 9457 problem details. Business-rule failures carry a stable <c>code</c> extension
/// (also the last segment of <c>type</c>) that clients match on; <c>detail</c> is for people.
/// </summary>
public sealed class ApiExceptionHandler : IExceptionHandler
{
    private readonly IProblemDetailsService _problems;
    private readonly AppOptions _app;
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(IProblemDetailsService problems, IOptions<AppOptions> app, ILogger<ApiExceptionHandler> logger)
    {
        _problems = problems;
        _app = app.Value;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var problem = exception switch
        {
            ValidationException validation => Validation(validation),
            ProfileSupportUnavailable => Problem(StatusCodes.Status503ServiceUnavailable, "support-unavailable",
                "Support unavailable", "The support service could not confirm this report. Retry shortly."),
            WorkspaceLimitException limit => WorkspaceLimit(limit),
            DomainException domain => Domain(domain),
            ProblemException refusal => Problem(refusal.Status, refusal.Code, refusal.Title, refusal.Message),
            UsageLimitException limit => UsageLimit(limit),
            FeatureNotIncludedException feature => FeatureNotIncluded(feature),
            StripeSignatureException => Problem(StatusCodes.Status400BadRequest, "invalid-signature", "Invalid signature",
                "The webhook signature is missing, wrong or too old."),
            BillingProviderException { AuthenticationRequired: true } => Problem(StatusCodes.Status402PaymentRequired,
                "payment-authentication-required", "Authentication needed",
                "Your bank asks you to confirm this payment (3D Secure), which the account center can't do yet. Nothing changed. " +
                "Add a card that doesn't need it under Manage payment methods, or ask your bank, then try again."),
            BillingProviderException { CardError: true } card => Problem(StatusCodes.Status402PaymentRequired, "payment-failed",
                "Payment declined", $"{card.Message} Nothing changed. Update the payment method under Manage payment methods and try again."),
            BillingProviderException => Problem(StatusCodes.Status502BadGateway, "billing-unavailable", "Billing unavailable",
                "Stripe didn't complete the request. Try again shortly."),
            // Only what reads the request itself says so: a JsonException from anywhere else is an answer this service
            // couldn't read (Stripe's, Keycloak's), so it stays a server error.
            BadHttpRequestException { InnerException: JsonException } => Problem(StatusCodes.Status400BadRequest, "invalid-request",
                "Invalid request", "The request body isn't valid JSON for this request."),
            BadHttpRequestException bad => Problem(bad.StatusCode, "invalid-request", "Invalid request", bad.Message),
            _ when DatabaseContention.Is(exception) => Problem(StatusCodes.Status503ServiceUnavailable, "busy", "Busy",
                "Too many simultaneous requests for this workspace. Retry shortly."),
            OperationCanceledException when context.RequestAborted.IsCancellationRequested => null,
            _ => null
        };

        if (problem is null)
        {
            if (context.RequestAborted.IsCancellationRequested)
                return true;
            _logger.LogError(exception, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);
            problem = Problem(StatusCodes.Status500InternalServerError, "internal-error", "Unexpected error",
                "Something went wrong. Please try again.");
        }
        else if (problem.Status == StatusCodes.Status503ServiceUnavailable)
        {
            _logger.LogWarning("Request refused as busy after retries ({Exception})", exception.GetType().Name);
        }
        else if (problem.Status >= 500)
        {
            _logger.LogError(exception, "Request failed: {Detail}", problem.Detail);
        }
        else
        {
            _logger.LogInformation("Request refused ({Status} {Code}): {Detail}", problem.Status,
                problem.Extensions.TryGetValue("code", out var code) ? code : null, problem.Detail);
        }

        context.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        if (problem.Status == StatusCodes.Status503ServiceUnavailable)
            context.Response.Headers.RetryAfter = "1";
        return await _problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = problem,
            Exception = exception
        });
    }

    private ProblemDetails Validation(ValidationException exception)
    {
        var problem = Problem(StatusCodes.Status400BadRequest, "validation", "Invalid request",
            string.Join(" ", exception.Errors.Select(e => e.ErrorMessage).Distinct()));
        problem.Extensions["errors"] = exception.Errors
            .GroupBy(e => JsonNamingPolicy.CamelCase.ConvertName(e.PropertyName))
            .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).Distinct().ToArray());
        return problem;
    }

    private ProblemDetails Domain(DomainException exception)
    {
        var (status, title) = exception.Kind switch
        {
            DomainErrorKind.Forbidden => (StatusCodes.Status403Forbidden, "Not allowed"),
            DomainErrorKind.NotFound => (StatusCodes.Status404NotFound, "Not found"),
            DomainErrorKind.Conflict => (StatusCodes.Status409Conflict, "Conflict"),
            DomainErrorKind.TooMany => (StatusCodes.Status429TooManyRequests, "Too many requests"),
            _ => (StatusCodes.Status400BadRequest, "Invalid request")
        };
        return Problem(status, exception.Code, title, exception.Message);
    }

    /// <summary><c>member-limit</c> and <c>seat-limit</c>, with a link to the workspace's members page.</summary>
    private ProblemDetails WorkspaceLimit(WorkspaceLimitException exception)
    {
        var problem = Domain(exception);
        problem.Extensions["links"] = new Dictionary<string, string>
        {
            ["manageWorkspace"] = _app.BuildUrl($"/w/{Uri.EscapeDataString(exception.WorkspaceId)}/members")
        };
        problem.Extensions["workspaceId"] = exception.WorkspaceId;
        return problem;
    }

    private ProblemDetails FeatureNotIncluded(FeatureNotIncludedException exception)
    {
        var problem = Problem(StatusCodes.Status402PaymentRequired, "feature-not-included", "Feature not included", exception.Message);
        problem.Extensions["links"] = new Dictionary<string, string>
        {
            ["upgrade"] = _app.BuildUrl(
                $"/w/{Uri.EscapeDataString(exception.WorkspaceId)}/billing?product={Uri.EscapeDataString(exception.Product)}")
        };
        problem.Extensions["workspaceId"] = exception.WorkspaceId;
        problem.Extensions["product"] = exception.Product;
        problem.Extensions["feature"] = exception.Feature;
        return problem;
    }

    private ProblemDetails UsageLimit(UsageLimitException exception)
    {
        var problem = Problem(StatusCodes.Status402PaymentRequired, "usage-limit", "Usage limit reached", exception.Message);
        var product = Uri.EscapeDataString(exception.Product);
        var workspace = Uri.EscapeDataString(exception.WorkspaceId);
        problem.Extensions["links"] = new Dictionary<string, string>
        {
            ["usage"] = _app.BuildUrl($"/w/{workspace}/usage?product={product}"),
            ["upgrade"] = _app.BuildUrl($"/w/{workspace}/billing?product={product}")
        };
        problem.Extensions["workspaceId"] = exception.WorkspaceId;
        problem.Extensions["product"] = exception.Product;
        problem.Extensions["requestedUsd"] = Money.FormatUsd(exception.RequestedMicros);
        problem.Extensions["availableUsd"] = Money.FormatUsd(exception.AvailableMicros);
        return problem;
    }

    private ProblemDetails Problem(int status, string code, string title, string? detail)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Type = code,
            Title = title,
            Detail = detail
        };
        problem.Extensions["code"] = code;
        return problem;
    }
}
