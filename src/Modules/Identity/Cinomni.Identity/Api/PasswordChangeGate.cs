using System.Text.Json;
using Cinomni.Kernel.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;

namespace Cinomni.Identity.Api;

/// <summary>
/// Part of every authorization policy: a session whose account has to choose a new password may call
/// the three account routes that let it do so — read who it is, change the password, sign out — and
/// nothing else. It is a requirement rather than a middleware so that every host that wires the
/// policies gets it, and no route can be mapped outside it.
/// </summary>
public sealed class PasswordChangeRequirement : IAuthorizationRequirement;

public sealed class PasswordChangeHandler : AuthorizationHandler<PasswordChangeRequirement>
{
    public const string ErrorCode = "identity.password_change_required";

    private static readonly string[] Allowed =
    [
        "/api/identity/me",
        "/api/identity/password",
        "/api/identity/logout",
    ];

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PasswordChangeRequirement requirement)
    {
        if (!context.User.HasClaim(AuthorizationClaims.MustChangePassword, "true")
            || context.Resource is not HttpContext http
            || Allowed.Contains(http.Request.Path.Value?.TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>Answers that refusal in the error envelope instead of a bare 403, so a client can tell it apart.</summary>
public sealed class PasswordChangeResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden
            && authorizeResult.AuthorizationFailure?.FailedRequirements.OfType<PasswordChangeRequirement>().Any() == true)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                JsonSerializer.Serialize(new
                {
                    error = PasswordChangeHandler.ErrorCode,
                    message = "Choose a new password before doing anything else.",
                }),
                context.RequestAborted);
            return;
        }

        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}
