using Deployify.Core.SecretBackends;
using Deployify.Core.SecretBackends.KeyVault;

namespace Deployify.Target.AzureContainerApps;

/// <summary>Key Vault naming for Container Apps.</summary>
public static class AcaKeyVault
{
    /// <summary>
    /// The prefix secret names start with: <c>secretPrefix</c>, or <c>deployify-{environment}</c> where
    /// the environment is Deployify's (<see cref="AcaTargetConfig.DeployifyEnvironment"/>), so that
    /// environments sharing a vault, PR environments included, never write each other's secrets.
    /// </summary>
    public static string Prefix(KeyVaultConfig keyVault, AcaTargetConfig aca)
        => string.IsNullOrWhiteSpace(keyVault.SecretPrefix)
            ? DefaultPrefix(string.IsNullOrWhiteSpace(aca.DeployifyEnvironment) ? aca.EnvironmentName : aca.DeployifyEnvironment)
            : KeyVaultSecrets.SecretName(keyVault.SecretPrefix);

    /// <summary>
    /// The prefix earlier releases used by default, <c>deployify-{Container Apps environment}</c>,
    /// when it differs from <see cref="Prefix"/>; null otherwise. Environments that shared a Container
    /// Apps environment name (the default is <c>deployify-env</c>) shared these names in one vault.
    /// </summary>
    public static string? EarlierPrefix(KeyVaultConfig keyVault, AcaTargetConfig aca)
    {
        if (!string.IsNullOrWhiteSpace(keyVault.SecretPrefix))
        {
            return null;
        }

        var earlier = DefaultPrefix(aca.EnvironmentName);
        return earlier == Prefix(keyVault, aca) ? null : earlier;
    }

    private static string DefaultPrefix(string environment) => KeyVaultSecrets.SecretName($"deployify-{environment}");

    /// <summary>Key Vault secret holding one secret env var of an app.</summary>
    public static string AppSecretName(KeyVaultConfig keyVault, AcaTargetConfig aca, string app, string acaSecretName)
        => KeyVaultSecrets.SecretName(Prefix(keyVault, aca), app, acaSecretName);

}
