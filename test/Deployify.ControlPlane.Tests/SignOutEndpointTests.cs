using System.Threading.Tasks;
using Deployify.ControlPlane.Security;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

/// <summary>Signing out takes a POST with an anti-forgery token, so another site can't sign people out.</summary>
public sealed class SignOutEndpointTests
{
    private readonly IAuthenticationService _auth = Substitute.For<IAuthenticationService>();
    private readonly IAntiforgery _antiforgery = Substitute.For<IAntiforgery>();

    private DefaultHttpContext Request()
        => new() { RequestServices = new ServiceCollection().AddSingleton(_auth).BuildServiceProvider(), Request = { Method = "POST" } };

    [Fact]
    public async Task Without_a_valid_token_nobody_is_signed_out()
    {
        var http = Request();
        _antiforgery.IsRequestValidAsync(http).Returns(false);

        var result = await SignOutEndpoint.HandleAsync(http, _antiforgery);

        result.ShouldBeOfType<BadRequest<string>>();
        await _auth.DidNotReceiveWithAnyArgs().SignOutAsync(default!, default, default);
    }

    [Fact]
    public async Task With_a_valid_token_both_sessions_end()
    {
        var http = Request();
        _antiforgery.IsRequestValidAsync(http).Returns(true);

        await SignOutEndpoint.HandleAsync(http, _antiforgery);

        await _auth.Received(1).SignOutAsync(http, CookieAuthenticationDefaults.AuthenticationScheme, Arg.Any<AuthenticationProperties?>());
        await _auth.Received(1).SignOutAsync(http, OpenIdConnectDefaults.AuthenticationScheme,
            Arg.Is<AuthenticationProperties?>(p => p != null && p.RedirectUri == "/"));
    }
}
