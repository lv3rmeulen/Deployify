using System;
using System.Linq;
using System.Text.Json.Nodes;
using Deployify.Target.Nomad.Api;

namespace Deployify.Target.Nomad;

/// <summary>How a job's tasks get the password of a private registry.</summary>
public enum RegistryAuthMode
{
    /// <summary>
    /// The password goes to a Nomad Variable that the task reads with a <c>secret</c> block (Nomad
    /// 1.11 or later) when it pulls; the job spec holds only <c>${secret.registry.password}</c>.
    /// </summary>
    Secret,

    /// <summary>The password is written into the job when it is submitted, where anyone who can read the job sees it.</summary>
    JobSpec,

    /// <summary>
    /// No <c>auth</c> block: the Nomad clients pull with the credentials of their Docker or Podman
    /// plugin configuration (<c>auth { config = ... }</c> or a credential helper).
    /// </summary>
    Client
}

/// <summary>
/// Registry credentials for the Nomad and Nomad + Consul targets, kept out of the job spec where
/// the cluster allows it (see <see cref="RegistryAuthMode"/>).
/// </summary>
public static class RegistryCredentials
{
    /// <summary>The name of the task's <c>secret</c> block, as <c>${secret.registry.password}</c> refers to it.</summary>
    public const string SecretName = "registry";

    /// <summary>The item of the variable that holds the password.</summary>
    public const string PasswordKey = "password";

    /// <summary>What the job's <c>auth</c> block says for the password in <see cref="RegistryAuthMode.Secret"/> mode.</summary>
    public const string PasswordReference = "${secret." + SecretName + "." + PasswordKey + "}";

    /// <summary>The first Nomad version with the task <c>secret</c> block.</summary>
    public static readonly Version SecretBlockVersion = new(1, 11, 0);

    /// <summary>
    /// The variable the password is kept in: the job's group path, which the task's workload identity
    /// may read without an ACL policy. It is apart from the job's other secrets
    /// (<c>nomad/jobs/{job}</c>) because Nomad's <c>secret</c> block reads every item of a variable.
    /// </summary>
    public static string VariablePath(string job, string group) => $"nomad/jobs/{job}/{group}";

    /// <summary>The task's <c>secret</c> block that reads the password.</summary>
    public static NomadSecret Secret(string job, string group) => new()
    {
        Name = SecretName,
        Provider = "nomad",
        Path = VariablePath(job, group)
    };

    /// <summary>
    /// Throws when Nomad's secret block can't carry <paramref name="password"/> as it is. Nomad writes
    /// each item into an env file without quotes, so a <c>#</c> would cut it short, quotes would be
    /// taken out, spaces at either end dropped, and a control character would fail the task.
    /// </summary>
    public static void CheckPassword(string password)
    {
        if (password.Length > 0 && (char.IsWhiteSpace(password[0]) || char.IsWhiteSpace(password[^1])))
        {
            throw Unsupported("starts or ends with a space");
        }

        if (password.IndexOfAny(['#', '"', '\'']) >= 0)
        {
            throw Unsupported("contains # or a quote");
        }

        if (password.Any(char.IsControl))
        {
            throw Unsupported("contains a control character");
        }

        static InvalidOperationException Unsupported(string why) => new(
            $"The registry password {why}, which Nomad's secret block can't pass on as it is. Use a password or token " +
            "without it, or set registryAuth to \"Client\" (credentials in the Nomad clients' plugin configuration) or " +
            "\"JobSpec\" (the password in the job, where anyone who can read the job sees it).");
    }

    /// <summary>
    /// The paths of the registry variables the job's tasks read (<see cref="RegistryAuthMode.Secret"/>),
    /// from its <c>secret</c> blocks.
    /// </summary>
    public static string[] VariablePaths(JsonObject job)
        => [.. (job["TaskGroups"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(g => (g["Tasks"] as JsonArray ?? []).OfType<JsonObject>())
            .SelectMany(t => (t["Secrets"] as JsonArray ?? []).OfType<JsonObject>())
            .Where(s => (string?)s["Name"] == SecretName && (string?)s["Provider"] == "nomad")
            .Select(s => (string?)s["Path"])
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)];
}
