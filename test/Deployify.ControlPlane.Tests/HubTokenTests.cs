using System;
using Deployify.ControlPlane.Security;
using Microsoft.AspNetCore.DataProtection;
using Shouldly;
using Xunit;

namespace Deployify.ControlPlane.Tests;

public sealed class HubTokenTests
{
    private readonly ManualTime _time = ManualTime.At2026();
    private readonly HubTokenService _tokens;

    public HubTokenTests() => _tokens = new HubTokenService(new EphemeralDataProtectionProvider(), _time);

    [Fact]
    public void A_token_carries_the_user_and_roles()
    {
        var token = _tokens.Issue(new Actor("marie", ["release-managers"]) { Id = "0f3c-marie" });

        var actor = _tokens.Read(token).ShouldNotBeNull();
        actor.Id.ShouldBe("0f3c-marie");
        actor.Name.ShouldBe("marie");
        actor.Roles.ShouldBe(["release-managers"]);
    }

    [Fact]
    public void An_expired_token_is_refused()
    {
        var token = _tokens.Issue(new Actor("marie", []));
        _time.Now += HubTokenService.Lifetime + TimeSpan.FromMinutes(1);

        _tokens.Read(token).ShouldBeNull();
    }

    [Fact]
    public void A_changed_or_foreign_token_is_refused()
    {
        var token = _tokens.Issue(new Actor("marie", []));

        _tokens.Read(token[..^4] + "AAAA").ShouldBeNull();
        _tokens.Read("not-a-token").ShouldBeNull();
        new HubTokenService(new EphemeralDataProtectionProvider(), _time).Read(token).ShouldBeNull();
    }
}
