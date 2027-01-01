using System.Linq;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Security;
using Deployify.MultiControlPlane.Applications;
using Deployify.MultiControlPlane.Hubs;
using Deployify.MultiControlPlane.Options;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Deployify.MultiControlPlane.Security;

public static class MultiControlPlanePolicies
{
    /// <summary>A viewer, signed in through the browser or with a hub token.</summary>
    public const string Hub = "MultiControlPlaneHub";

    /// <summary>Signed in through the browser, viewer or not: for signing out.</summary>
    public const string SignedIn = "MultiControlPlaneSignedIn";
}

/// <summary>The signed-in user may see at least one application, or add one. Which ones is checked by each page and by the hub.</summary>
public sealed class AnyApplicationRequirement : IAuthorizationRequirement;

public sealed class AnyApplicationHandler(ApplicationRegistry applications) : AuthorizationHandler<AnyApplicationRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, AnyApplicationRequirement requirement)
    {
        var actor = Actor.From(context.User);
        if (applications.VisibleTo(actor).Count > 0 || applications.IsAdministrator(actor))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Answers a signed-in user who may not see any application with a page that says so, and a way to
/// sign out as someone else. Everything else is left to the default handling.
/// </summary>
public sealed class NoApplicationsResultHandler(IOptions<MultiControlPlaneOptions> options, IAntiforgery antiforgery)
    : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (!authorizeResult.Forbidden ||
            authorizeResult.AuthorizationFailure?.FailedRequirements.OfType<AnyApplicationRequirement>().Any() != true ||
            context.User.Identity?.IsAuthenticated != true)
        {
            await _default.HandleAsync(next, context, policy, authorizeResult);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (context.Request.Path.StartsWithSegments(MultiControlPlaneHub.Path))
        {
            return;
        }

        var name = HtmlEncoder.Default.Encode(context.User.Identity?.Name ?? "someone");
        var signOut = "";
        if (options.Value.Auth.Mode == AuthMode.OpenIdConnect)
        {
            var tokens = antiforgery.GetAndStoreTokens(context);
            signOut =
                $"""<form method="post" action="{SignOutEndpoint.Path.TrimStart('/')}">""" +
                $"""<input type="hidden" name="{HtmlEncoder.Default.Encode(tokens.FormFieldName)}" value="{HtmlEncoder.Default.Encode(tokens.RequestToken ?? "")}" />""" +
                """<button type="submit">Sign out</button></form>""";
        }

        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsync(
            $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8" />
            <base href="/" />
            <title>Deployify control plane</title>
            <style>
              body { font-family: system-ui, sans-serif; max-width: 36rem; margin: 4rem auto; padding: 0 1rem; line-height: 1.5; }
              button { font: inherit; padding: .3rem .8rem; }
            </style>
            </head>
            <body>
            <h1>No access</h1>
            <p>You are signed in as <strong>{{name}}</strong>, who may not see any application here.
            Ask whoever runs the control plane to add you to an application's viewers, deployers or approvers.</p>
            {{signOut}}
            </body>
            </html>
            """);
    }
}
