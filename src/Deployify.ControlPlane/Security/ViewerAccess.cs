using System.Linq;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.Security;

/// <summary>The signed-in user may open the control plane (<see cref="AccessPolicy.CanView"/>).</summary>
public sealed class ViewerRequirement : IAuthorizationRequirement;

/// <summary>Meets <see cref="ViewerRequirement"/> for users that <see cref="AccessPolicy.CanView"/> lets in.</summary>
public sealed class ViewerAuthorizationHandler(IOptionsMonitor<ControlPlaneOptions> options)
    : AuthorizationHandler<ViewerRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ViewerRequirement requirement)
    {
        if (Actor.From(context.User) is { } actor && AccessPolicy.CanView(actor, options.CurrentValue))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Answers a signed-in user who isn't a viewer with a page that says so, and a way to sign out as
/// someone else. Without it, sign-in would send them to an access-denied page they can't open
/// either. Everything else is left to the default handling.
/// </summary>
public sealed class ViewerDeniedResultHandler(IOptions<ControlPlaneOptions> options, IAntiforgery antiforgery)
    : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(
        RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (!authorizeResult.Forbidden ||
            authorizeResult.AuthorizationFailure?.FailedRequirements.OfType<ViewerRequirement>().Any() != true ||
            context.User.Identity?.IsAuthenticated != true)
        {
            await _default.HandleAsync(next, context, policy, authorizeResult);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        if (context.Request.Path.StartsWithSegments(Hubs.ControlPlaneHub.Path))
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
            <p>You are signed in as <strong>{{name}}</strong>, who isn't one of the control plane's viewers.
            Ask whoever runs it to add you to <code>ControlPlane:Viewers</code>, or to an environment's deployers or approvers.</p>
            {{signOut}}
            </body>
            </html>
            """);
    }
}
