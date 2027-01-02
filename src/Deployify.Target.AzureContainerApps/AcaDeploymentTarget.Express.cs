using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Deployify.Core.Models;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AzureContainerApps;

/// <summary>An AppHost that asks for Container Apps Express (<c>AsExpress</c>), which Deployify doesn't deploy to.</summary>
public sealed partial class AcaDeploymentTarget
{
    private readonly ConcurrentDictionary<string, bool> _expressWarned = new(StringComparer.Ordinal);

    /// <summary>
    /// Says once that <c>AsExpress</c> is left out. Only the environment's Bicep file shows it. Express has no revisions
    /// next to each other, Key Vault references, system-assigned identities or calls by app name, which Deployify builds on.
    /// </summary>
    private void WarnAboutExpress(AspireManifest manifest, IReadOnlyCollection<string> ignore)
    {
        foreach (var (name, resource) in manifest.Resources.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            if (resource.ModuleFile is { } file && !ignore.Contains(name) && ExpressMode().IsMatch(File.ReadAllText(file)) && _expressWarned.TryAdd(name, true))
            {
                logger.LogWarning(
                    "The AppHost makes {Environment} a Container Apps Express environment (AsExpress), which Deployify doesn't support. The apps go to " +
                    "a regular environment, the one in aca.environmentName. Add {Environment} to ignoreResources to leave out this warning.", name, name);
            }
        }
    }

    [GeneratedRegex(@"^\s*environmentMode:\s*'Express'\s*$", RegexOptions.Multiline)]
    private static partial Regex ExpressMode();
}
