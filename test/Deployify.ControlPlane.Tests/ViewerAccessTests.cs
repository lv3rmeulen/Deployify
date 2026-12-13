using System.IO;
using System.Security.Claims;
using System.Threading.Tasks;
using Deployify.ControlPlane.Hubs;
using Deployify.ControlPlane.Options;
using Deployify.ControlPlane.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

public sealed class ViewerAccessTests
{
    private static readonly ControlPlaneOptions s_options = new()
    {
        Viewers = ["role:support"],
        Environments = { ["prod"] = new EnvironmentPolicy { Approvers = ["user:marie"] } }
    };

    private static ClaimsPrincipal User(string id, params string[] roles)
    {
        var identity = new ClaimsIdentity("Test", "name", "roles");
        identity.AddClaim(new Claim("name", id));
        identity.AddClaim(new Claim(Actor.IdClaimType, id));
        foreach (var role in roles)
        {
            identity.AddClaim(new Claim("roles", role));
        }

        return new ClaimsPrincipal(identity);
    }

    private static async Task<bool> MayViewAsync(ClaimsPrincipal user)
    {
        var monitor = Substitute.For<IOptionsMonitor<ControlPlaneOptions>>();
        monitor.CurrentValue.Returns(s_options);
        var services = new ServiceCollection()
            .AddLogging()
            .AddAuthorization()
            .AddSingleton<IAuthorizationHandler>(new ViewerAuthorizationHandler(monitor))
            .BuildServiceProvider();
        var result = await services.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(user, null, [new ViewerRequirement()]);
        return result.Succeeded;
    }

    [Fact]
    public async Task Viewers_approvers_and_nobody_else_get_in()
    {
        (await MayViewAsync(User("ann", "support"))).ShouldBeTrue();
        (await MayViewAsync(User("marie"))).ShouldBeTrue();
        (await MayViewAsync(User("someone"))).ShouldBeFalse();
        (await MayViewAsync(new ClaimsPrincipal(new ClaimsIdentity()))).ShouldBeFalse();
    }

    private static (ViewerDeniedResultHandler Handler, IAntiforgery Antiforgery) DeniedHandler(AuthMode mode)
    {
        var antiforgery = Substitute.For<IAntiforgery>();
        antiforgery.GetAndStoreTokens(Arg.Any<HttpContext>())
            .Returns(new AntiforgeryTokenSet("request-token", "cookie-token", "__RequestVerificationToken", "X-CSRF"));
        var options = Microsoft.Extensions.Options.Options.Create(new ControlPlaneOptions { Auth = { Mode = mode } });
        return (new ViewerDeniedResultHandler(options, antiforgery), antiforgery);
    }

    private static PolicyAuthorizationResult NotAViewer()
        => PolicyAuthorizationResult.Forbid(AuthorizationFailure.Failed([new ViewerRequirement()]));

    private static DefaultHttpContext Context(string path, ClaimsPrincipal user)
        => new() { Request = { Path = path }, Response = { Body = new MemoryStream() }, User = user };

    private static string Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body).ReadToEnd();
    }

    [Fact]
    public async Task A_signed_in_user_who_is_not_a_viewer_is_told_so_and_can_sign_out()
    {
        var (handler, _) = DeniedHandler(AuthMode.OpenIdConnect);
        var context = Context("/requests", User("<jan>"));
        var called = false;

        await handler.HandleAsync(_ => { called = true; return Task.CompletedTask; }, context,
            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build(), NotAViewer());

        called.ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        var body = Body(context);
        body.ShouldContain("&lt;jan&gt;"); // the name is encoded
        body.ShouldContain("ControlPlane:Viewers");
        body.ShouldContain("""action="signout""");
        body.ShouldContain("""value="request-token""");
    }

    [Fact]
    public async Task In_development_there_is_no_sign_out_form()
    {
        var (handler, antiforgery) = DeniedHandler(AuthMode.Development);
        var context = Context("/", User("developer"));

        await handler.HandleAsync(_ => Task.CompletedTask, context,
            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build(), NotAViewer());

        Body(context).ShouldNotContain("<form");
        antiforgery.DidNotReceiveWithAnyArgs().GetAndStoreTokens(default!);
    }

    [Fact]
    public async Task The_hub_gets_a_bare_403()
    {
        var (handler, _) = DeniedHandler(AuthMode.OpenIdConnect);
        var context = Context(ControlPlaneHub.Path + "/negotiate", User("jan"));

        await handler.HandleAsync(_ => Task.CompletedTask, context,
            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build(), NotAViewer());

        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        Body(context).ShouldBeEmpty();
    }

    [Fact]
    public async Task Other_outcomes_are_left_to_the_default_handling()
    {
        var (handler, _) = DeniedHandler(AuthMode.OpenIdConnect);
        var context = Context("/", User("ann", "support"));
        var called = false;

        await handler.HandleAsync(_ => { called = true; return Task.CompletedTask; }, context,
            new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build(), PolicyAuthorizationResult.Success());

        called.ShouldBeTrue();
        Body(context).ShouldBeEmpty();
    }
}
