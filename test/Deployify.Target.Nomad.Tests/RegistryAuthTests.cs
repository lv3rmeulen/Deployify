using Shouldly;
using Xunit;

namespace Deployify.Target.Nomad.Tests;

/// <summary>
/// Registry credentials go only to images on the registry they are for: anywhere else they make
/// the pull fail, even for a public image.
/// </summary>
public sealed class RegistryAuthTests
{
    private static string? ServerFor(string image, string? server = null, string? containerRegistry = null)
        => JobGenerator.RegistryAuth(image, "bob", "pw", server, containerRegistry) is [var auth]
            ? auth["server_address"]
            : null;

    [Theory]
    [InlineData("docker.io/library/postgres:17.6")] // how Aspire writes its container images
    [InlineData("postgres:17")]
    [InlineData("rabbitmq:4")]
    [InlineData("mcr.microsoft.com/dotnet/aspire-dashboard:9")]
    [InlineData("ghcr.io/someone-else/tool:1")]
    public void ImagesOnAnotherRegistry_GetNoCredentials(string image)
        => ServerFor(image, containerRegistry: "myacr.azurecr.io/shop").ShouldBeNull();

    [Theory]
    [InlineData("ghcr.io/me/api:1", "ghcr.io/me", "https://ghcr.io")]
    [InlineData("quay.io/me/api:1", "quay.io/me", "https://quay.io")]
    [InlineData("gcr.io/project/api:1", "gcr.io/project", "https://gcr.io")]
    [InlineData("myacr.azurecr.io/shop/api:1", "myacr.azurecr.io/shop", "https://myacr.azurecr.io")]
    [InlineData("localhost:5000/api:1", "localhost:5000", "https://localhost:5000")]
    [InlineData("MyAcr.AzureCR.io/shop/api:1", "myacr.azurecr.io", "https://myacr.azurecr.io")]
    public void ImagesOnThePushRegistry_GetCredentials_EvenOnRegistriesThatAreOftenPublic(
        string image, string containerRegistry, string serverAddress)
        => ServerFor(image, containerRegistry: containerRegistry).ShouldBe(serverAddress);

    [Fact]
    public void RegistryServer_DecidesWhichImagesGetCredentials()
    {
        ServerFor("other.example.com/api:1", "https://other.example.com", "reg.example.com/app")
            .ShouldBe("https://other.example.com");
        ServerFor("reg.example.com/app/api:1", "https://other.example.com", "reg.example.com/app").ShouldBeNull();
    }

    [Theory]
    [InlineData("postgres:17")]
    [InlineData("docker.io/library/postgres:17")]
    [InlineData("index.docker.io/library/postgres:17")]
    [InlineData("me/api:1")]
    public void WithoutARegistry_TheCredentialsAreForDockerHub(string image)
        => ServerFor(image).ShouldBe("https://index.docker.io/v1/");

    [Fact]
    public void ADockerHubNamespace_AsContainerRegistry_MeansDockerHub()
    {
        ServerFor("me/api:1", containerRegistry: "me").ShouldBe("https://index.docker.io/v1/");
        ServerFor("ghcr.io/me/api:1", containerRegistry: "me").ShouldBeNull();
    }

    [Fact]
    public void NoUsernameOrPassword_NoCredentials()
    {
        JobGenerator.RegistryAuth("ghcr.io/me/api:1", null, "pw", null, "ghcr.io/me").ShouldBeNull();
        JobGenerator.RegistryAuth("ghcr.io/me/api:1", "bob", "env:DEPLOYIFY_TEST_UNSET_REGISTRY_PW", null, "ghcr.io/me")
            .ShouldBeNull();
    }
}
