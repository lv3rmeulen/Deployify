using System.Collections.Generic;
using Deployify.Core.Services;
using Shouldly;
using Xunit;

namespace Deployify.Core.Tests;

public sealed class SecretDigestTests
{
    private static KeyValuePair<string, string>[] Secrets(string value) => [new("DB_PASSWORD", value), new("API_KEY", "k")];

    [Fact]
    public void SameSecretsAndSalt_GiveTheSameDigest_InAnyOrder()
    {
        var digest = SecretDigest.Of(Secrets("pw"), "prod/api");

        SecretDigest.Of([new("API_KEY", "k"), new("DB_PASSWORD", "pw")], "prod/api").ShouldBe(digest);
        digest.Length.ShouldBe(64);
    }

    [Fact]
    public void AnotherValueOrSalt_GivesAnotherDigest()
    {
        var digest = SecretDigest.Of(Secrets("pw"), "prod/api");

        SecretDigest.Of(Secrets("pw2"), "prod/api").ShouldNotBe(digest);
        SecretDigest.Of(Secrets("pw"), "staging/api").ShouldNotBe(digest);
    }

    [Fact]
    public void IsNotAFastHashOfTheValues()
    {
        var text = "API_KEY=k\nDB_PASSWORD=pw";
        var fast = System.Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

        SecretDigest.Of(Secrets("pw"), "prod/api").ShouldNotBe(fast);
    }

    [Fact]
    public void NoSecrets_GiveNoDigest() => SecretDigest.Of([], "prod/api").ShouldBe("");
}
