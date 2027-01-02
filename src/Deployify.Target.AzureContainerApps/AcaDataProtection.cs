using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>
/// ASP.NET Core's data protection keys, which Container Apps can keep for all replicas and revisions of a .NET app
/// (<c>configuration.runtime.dotnet.autoConfigureDataProtection</c>). Otherwise each replica makes its own, and cookies and
/// antiforgery tokens of one don't work on another. An app that stores its keys somewhere itself isn't affected.
/// </summary>
public sealed partial class AcaDeploymentTarget
{
    /// <summary>Waits between looks at an app that Azure is updating. Replaced in tests.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DataProtectionPollDelay { get; init; } = Task.Delay;

    private static readonly TimeSpan s_dataProtectionPoll = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Makes the app's setting what its spec says. The Azure CLI leaves the property out of a spec without saying so, so this
    /// comes after the deploy, which could also have undone it. The app only reads it when it starts: its newest revision is
    /// restarted after a change. A failure is a warning, as the app itself runs.
    /// </summary>
    private async Task EnsureDataProtectionAsync(AcaApp app, string specPath, AcaCliClient client, CancellationToken ct)
    {
        var spec = JsonNode.Parse(await File.ReadAllTextAsync(specPath, ct));
        if (spec?["properties"]?["configuration"]?["runtime"]?["dotnet"]?["autoConfigureDataProtection"] is not JsonValue value ||
            !value.TryGetValue<bool>(out var wanted))
        {
            return;
        }

        string? problem;
        try
        {
            if (await client.GetDataProtectionAsync(app.Name, ct) is not { } before || before.Enabled == wanted)
            {
                return;
            }

            await client.SetDataProtectionAsync(app.Name, wanted, ct);
            var after = before;
            for (var i = 0; i < 40 && (after.IsUpdating || after.Enabled != wanted); i++)
            {
                await DataProtectionPollDelay(s_dataProtectionPoll, ct);
                after = await client.GetDataProtectionAsync(app.Name, ct) ?? after;
            }

            problem = after.IsUpdating || after.Enabled != wanted ? "Azure didn't take over the setting"
                : after.Revision is null ? null
                : await client.RestartRevisionAsync(app.Name, after.Revision, ct) is { } error ? $"revision {after.Revision} could not be restarted, and only reads it when it starts: {error}"
                : null;
            if (problem is null)
            {
                logger.LogInformation("Turned {State} shared data protection keys for {Name}.", wanted ? "on" : "off", app.Name);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            problem = ex.Message;
        }

        if (problem is not null)
        {
            logger.LogWarning(
                "Could not turn {State} shared data protection keys for {Name}: {Reason}. Without them, sign-in cookies and forms of one replica fail on another. " +
                "The next apply tries again.", wanted ? "on" : "off", app.Name, problem);
        }
    }
}

/// <summary>What Azure says of an app's shared data protection keys, and whether it is still working on the app.</summary>
internal sealed record AcaDataProtection(bool Enabled, bool IsUpdating, string? Revision);
