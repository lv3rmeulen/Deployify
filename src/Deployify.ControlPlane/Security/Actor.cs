using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace Deployify.ControlPlane.Security;

/// <summary>
/// A signed-in user as the access rules see them: a stable ID, a name to show, and roles.
/// Access depends on the ID and the roles, never on the name.
/// </summary>
/// <param name="Name">Shown on the pages and in release records.</param>
public sealed record Actor(string Name, IReadOnlyList<string> Roles)
{
    public const string RolePrefix = "role:";
    public const string UserPrefix = "user:";

    /// <summary>A <see cref="Options.EnvironmentPolicy.Deployers"/> entry for every signed-in user.</summary>
    public const string Everyone = "*";

    /// <summary>
    /// The claim sign-in puts the user's ID in, copied from
    /// <see cref="Options.ControlPlaneAuthOptions.UserIdClaimType"/>, so the rest of the app needn't know which claim that is.
    /// </summary>
    public const string IdClaimType = "deployify:user-id";

    /// <summary>The user's ID: the <see cref="Options.ControlPlaneAuthOptions.UserIdClaimType"/> claim. Defaults to the name only in tests.</summary>
    public string Id { get; init; } = Name;

    /// <summary>The actor <paramref name="principal"/> is, or null when it isn't signed in or has no user ID.</summary>
    public static Actor? From(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            identity.FindFirst(IdClaimType)?.Value is not { Length: > 0 } id)
        {
            return null;
        }

        var roles = identity.FindAll(identity.RoleClaimType).Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new Actor(string.IsNullOrWhiteSpace(identity.Name) ? id : identity.Name, roles) { Id = id };
    }

    /// <summary>
    /// True when any of <paramref name="entries"/> names this actor: <c>user:&lt;id&gt;</c> for its
    /// ID (exactly), <c>role:&lt;name&gt;</c> for a role it has (case ignored), or <c>*</c>.
    /// Anything else, a bare user name included, names nobody.
    /// </summary>
    public bool Matches(IEnumerable<string> entries)
        => entries.Any(entry =>
        {
            var e = entry.Trim();
            if (e == Everyone)
            {
                return true;
            }

            if (e.StartsWith(RolePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Roles.Contains(e[RolePrefix.Length..].Trim(), StringComparer.OrdinalIgnoreCase);
            }

            return e.StartsWith(UserPrefix, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(e[UserPrefix.Length..].Trim(), Id, StringComparison.Ordinal);
        });

    /// <summary>True when this actor is the user recorded with ID <paramref name="id"/>.</summary>
    public bool Is(string? id) => id is not null && string.Equals(id, Id, StringComparison.Ordinal);
}
