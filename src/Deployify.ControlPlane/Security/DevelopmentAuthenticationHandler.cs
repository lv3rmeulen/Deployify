using System.Linq;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Deployify.ControlPlane.Options;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.Security;

/// <summary>
/// <see cref="AuthMode.Development"/>: every request is the configured development user, without
/// signing in. Program refuses this mode outside the Development environment.
/// </summary>
internal sealed class DevelopmentAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IOptions<ControlPlaneOptions> controlPlane)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Development";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var auth = controlPlane.Value.Auth;
        var identity = new ClaimsIdentity(
            [
                new Claim(auth.NameClaimType, auth.DevelopmentUser),
                new Claim(Actor.IdClaimType, auth.DevelopmentUser),
                .. auth.DevelopmentRoles.Select(r => new Claim(auth.RoleClaimType, r))
            ],
            SchemeName, auth.NameClaimType, auth.RoleClaimType);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
