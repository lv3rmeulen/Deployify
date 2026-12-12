using System;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Deployify.ControlPlane.Security;

/// <summary>
/// Short-lived tokens that let the pages, which run on the server, connect to the SignalR hub as
/// the signed-in user: the hub connection is a separate HTTP connection that doesn't carry the
/// browser's sign-in cookie. Protected with ASP.NET Core data protection, so only this app can
/// make or read one.
/// </summary>
public sealed class HubTokenService(IDataProtectionProvider protection, TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    private readonly IDataProtector _protector = protection.CreateProtector("Deployify.ControlPlane.HubToken.v1");

    public string Issue(Actor actor)
        => _protector.Protect(JsonSerializer.Serialize(new Payload(actor.Id, actor.Name, [.. actor.Roles], time.GetUtcNow() + Lifetime)));

    /// <summary>The actor the token was issued to, or null when it is invalid or expired.</summary>
    public Actor? Read(string token)
    {
        try
        {
            return JsonSerializer.Deserialize<Payload>(_protector.Unprotect(token)) is { Id.Length: > 0, Name.Length: > 0 } p &&
                   p.Expires > time.GetUtcNow()
                ? new Actor(p.Name, p.Roles ?? []) { Id = p.Id }
                : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }

    private sealed record Payload(string? Id, string Name, string[]? Roles, DateTimeOffset Expires);
}

/// <summary>Authenticates hub connections that carry a <see cref="HubTokenService"/> token.</summary>
internal sealed class HubTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    HubTokenService tokens,
    IOptions<Options.ControlPlaneOptions> controlPlane)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "HubToken";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // WebSockets and server-sent events can't send headers: SignalR puts the token in the query.
        string? token = Request.Query["access_token"];
        if (string.IsNullOrEmpty(token) &&
            Request.Headers.Authorization.ToString() is { } header &&
            header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = header["Bearer ".Length..].Trim();
        }

        if (string.IsNullOrEmpty(token))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        if (tokens.Read(token) is not { } actor)
        {
            return Task.FromResult(AuthenticateResult.Fail("The hub token is invalid or has expired."));
        }

        var auth = controlPlane.Value.Auth;
        var identity = new ClaimsIdentity(
            [
                new Claim(Actor.IdClaimType, actor.Id),
                new Claim(auth.NameClaimType, actor.Name),
                .. actor.Roles.Select(r => new Claim(auth.RoleClaimType, r))
            ],
            SchemeName, auth.NameClaimType, auth.RoleClaimType);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }
}
