using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;

namespace Deployify.ControlPlane.Security;

/// <summary>A signed-in user as the access rules see them: a name and roles.</summary>
public sealed record Actor(string Name, IReadOnlyList<string> Roles)
{
    public const string RolePrefix = "role:";

    /// <summary>The actor <paramref name="principal"/> is, or null when it isn't signed in or has no name.</summary>
    public static Actor? From(ClaimsPrincipal? principal)
    {
        if (principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            string.IsNullOrWhiteSpace(identity.Name))
        {
            return null;
        }

        var roles = identity.FindAll(identity.RoleClaimType).Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new Actor(identity.Name, roles);
    }

    /// <summary>
    /// True when any of <paramref name="entries"/> names this actor: a user name, or
    /// <c>role:name</c> for a role it has. Case is ignored.
    /// </summary>
    public bool Matches(IEnumerable<string> entries)
        => entries.Any(entry =>
        {
            var e = entry.Trim();
            return e.StartsWith(RolePrefix, StringComparison.OrdinalIgnoreCase)
                ? Roles.Contains(e[RolePrefix.Length..].Trim(), StringComparer.OrdinalIgnoreCase)
                : string.Equals(e, Name, StringComparison.OrdinalIgnoreCase);
        });

    public bool Is(string? name) => string.Equals(name, Name, StringComparison.OrdinalIgnoreCase);
}
