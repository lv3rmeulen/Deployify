using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.SecretBackends;
using Deployify.Target.Kubernetes;

namespace Deployify.Target.GitOps;

/// <summary>
/// The environment's folder as it goes into the config repository: one folder per service with
/// the Kubernetes target's manifests and a <c>kustomization.yaml</c>, the controller's objects
/// under <c>_registration/</c>, and a root <c>kustomization.yaml</c> listing the services.
/// Argo CD and Flux both read plain Kustomize, so the service folders are the same for both.
/// </summary>
public static class GitOpsTree
{
    /// <summary>Folder holding the controller's objects; never a service.</summary>
    public const string RegistrationFolder = "_registration";

    /// <summary>File in <see cref="RegistrationFolder"/> for objects shared by every service (a Flux GitRepository).</summary>
    public const string EnvironmentFile = "_environment.yaml";

    public const string KustomizationFile = "kustomization.yaml";

    /// <summary>Where generate writes the tree, before apply copies it into the clone.</summary>
    public static string TreeDirectory(string outputDirectory) => Path.Combine(outputDirectory, "gitops", "tree");

    public static string RegistrationFile(string environmentDirectory, string service)
        => Path.Combine(environmentDirectory, RegistrationFolder, service + ".yaml");

    /// <summary>
    /// Writes the tree from scratch. Throws when a service would put a secret value in a file,
    /// since everything here ends up in git history.
    /// </summary>
    public static async Task<IReadOnlyList<string>> WriteAsync(
        IReadOnlyList<KubernetesServiceManifest> services,
        Func<KubernetesServiceManifest, string> serviceRegistration,
        string? environmentRegistration,
        string treeDirectory,
        CancellationToken ct = default,
        Func<KubernetesServiceManifest, IReadOnlyList<(string FileName, string Content)>, IReadOnlyList<(string FileName, string Content)>>? adjust = null)
    {
        var inline = services.Where(s => s.WritesSecretManifest).Select(s => s.ServiceName).ToList();
        if (inline.Count > 0)
        {
            throw new InvalidOperationException(
                $"{string.Join(", ", inline)} would commit secret values to git. The GitOps targets need an external " +
                "secret backend: set secrets.backend to KubernetesSecret, Vault or KeyVault.");
        }

        if (Directory.Exists(treeDirectory))
        {
            Directory.Delete(treeDirectory, recursive: true);
        }

        var paths = new List<string>();
        foreach (var svc in services)
        {
            paths.AddRange(await WriteServiceAsync(svc, treeDirectory, adjust, ct));
        }

        var registration = Path.Combine(treeDirectory, RegistrationFolder);
        Directory.CreateDirectory(registration);
        foreach (var svc in services)
        {
            paths.Add(await KubernetesManifestGenerator.WriteAsync(registration, svc.ServiceName + ".yaml", serviceRegistration(svc), ct));
        }

        if (environmentRegistration is not null)
        {
            paths.Add(await KubernetesManifestGenerator.WriteAsync(registration, EnvironmentFile, environmentRegistration, ct));
        }

        paths.Add(await KubernetesManifestGenerator.WriteAsync(treeDirectory, KustomizationFile,
            RenderKustomization(services.Select(s => s.ServiceName)), ct));
        return paths;
    }

    /// <summary>
    /// Writes one service's folder of the tree, replacing what is there: its manifests and their
    /// <c>kustomization.yaml</c>. Throws when it would put a secret value in a file.
    /// </summary>
    public static async Task<IReadOnlyList<string>> WriteServiceAsync(
        KubernetesServiceManifest svc,
        string treeDirectory,
        Func<KubernetesServiceManifest, IReadOnlyList<(string FileName, string Content)>, IReadOnlyList<(string FileName, string Content)>>? adjust,
        CancellationToken ct = default)
    {
        var dir = Path.Combine(treeDirectory, svc.ServiceName);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        Directory.CreateDirectory(dir);
        var files = new List<string>();
        var rendered = KubernetesManifestGenerator.Render(svc);
        foreach (var (name, content) in adjust is null ? rendered : adjust(svc, rendered))
        {
            files.Add(await KubernetesManifestGenerator.WriteAsync(dir, name, content, ct));
        }

        files.Add(await KubernetesManifestGenerator.WriteAsync(dir, KustomizationFile,
            RenderKustomization(files.Select(f => Path.GetFileName(f)).OfType<string>()), ct));
        if (svc.HasSecret)
        {
            SecretLeakScanner.EnsureClean(files, svc.SecretData);
        }

        return files;
    }

    /// <summary>
    /// The <see cref="KubernetesServiceManifest.SecretsUpdatedAnnotation"/> of the Deployment in a
    /// service folder, or null when it has none.
    /// </summary>
    public static string? SecretsUpdated(string serviceFolder)
    {
        var file = Path.Combine(serviceFolder, "deployment.yaml");
        if (!File.Exists(file))
        {
            return null;
        }

        var key = KubernetesServiceManifest.SecretsUpdatedAnnotation + ":";
        foreach (var line in File.ReadLines(file))
        {
            var text = line.Trim();
            if (text.StartsWith(key, StringComparison.Ordinal))
            {
                return text[key.Length..].Trim().Trim('"', '\'') is { Length: > 0 } value ? value : null;
            }
        }

        return null;
    }

    /// <summary>A Kustomization listing <paramref name="resources"/>; files that aren't YAML (a Vault policy) are left out.</summary>
    internal static string RenderKustomization(IEnumerable<string> resources)
    {
        var sb = new StringBuilder();
        sb.Append("apiVersion: kustomize.config.k8s.io/v1beta1\n");
        sb.Append("kind: Kustomization\n");
        var list = resources
            .Where(r => r != KustomizationFile)
            .Where(r => !Path.HasExtension(r) || r.EndsWith(".yaml", StringComparison.Ordinal))
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();
        if (list.Count == 0)
        {
            sb.Append("resources: []\n");
            return sb.ToString();
        }

        sb.Append("resources:\n");
        foreach (var r in list)
        {
            sb.Append("  - ").Append(r).Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// True when <paramref name="folder"/> is an environment's folder: every environment keeps its
    /// controller's objects in <see cref="RegistrationFolder"/>. Environments may share a
    /// repository with nested paths (<c>deployify</c> and <c>deployify/staging</c>), so a folder
    /// like this inside another environment is never one of that environment's services.
    /// </summary>
    internal static bool IsEnvironmentFolder(string folder) => Directory.Exists(Path.Combine(folder, RegistrationFolder));

    /// <summary>
    /// Throws when <paramref name="environmentDirectory"/> is, or is inside, a service folder of
    /// another environment in the clone: that environment's next apply would replace the folder,
    /// and this environment with it.
    /// </summary>
    public static void CheckPlacement(string repositoryRoot, string environmentDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environmentDirectory));
        while (folder.Length > root.Length && Path.GetDirectoryName(folder) is { } parent)
        {
            if (File.Exists(Path.Combine(folder, KustomizationFile)) && !IsEnvironmentFolder(folder) && IsEnvironmentFolder(parent))
            {
                throw new InvalidOperationException(
                    $"targetConfig.gitops.path puts this environment in {Path.GetRelativePath(root, environmentDirectory).Replace('\\', '/')}, " +
                    $"inside {Path.GetRelativePath(root, folder).Replace('\\', '/')}, which is a service folder of the environment in " +
                    $"{Path.GetRelativePath(root, parent).Replace('\\', '/')}: its next apply would replace it. Give the environments paths " +
                    "that don't overlap, such as deployify/prod and deployify/staging.");
            }

            folder = parent;
        }
    }

    /// <summary>Throws when <paramref name="folder"/>, about to be replaced or removed as a service, is an environment's.</summary>
    private static void EnsureNotAnEnvironment(string folder, string service)
    {
        if (IsEnvironmentFolder(folder))
        {
            throw new InvalidOperationException(
                $"The folder for service '{service}' ({folder}) holds another environment, whose path is nested in this one's: " +
                "nothing was changed. Give the environments paths that don't overlap, or rename the service.");
        }
    }

    /// <summary>
    /// Throws when the service's folder holds files but no registration file: Deployify didn't write it,
    /// and replacing it would throw away what someone else committed there.
    /// </summary>
    private static void EnsureNotSomeoneElses(string environmentDirectory, string service)
    {
        var folder = Path.Combine(environmentDirectory, service);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any() &&
            !File.Exists(RegistrationFile(environmentDirectory, service)))
        {
            throw new InvalidOperationException(
                $"The folder for service '{service}' ({folder}) is in the repository already, but Deployify didn't write it " +
                $"(there is no {RegistrationFolder}/{service}.yaml): nothing was changed. Move that folder, or rename the service.");
        }
    }

    /// <summary>
    /// The service folders Deployify committed in an environment directory: those with a kustomization.yaml
    /// and a registration file in <see cref="RegistrationFolder"/>. Other folders there are someone else's,
    /// never planned for removal, pruned or listed in the root kustomization.yaml.
    /// </summary>
    public static IReadOnlyList<string> ListServices(string environmentDirectory)
    {
        if (!Directory.Exists(environmentDirectory))
        {
            return [];
        }

        return
        [
            .. Directory.GetDirectories(environmentDirectory)
                .Select(f => Path.GetFileName(f))
                .OfType<string>()
                .Where(n => n != RegistrationFolder && !n.StartsWith('.'))
                .Where(n => File.Exists(Path.Combine(environmentDirectory, n, KustomizationFile)))
                // Written together with its registration: a Kustomize folder of someone else's has none.
                .Where(n => File.Exists(RegistrationFile(environmentDirectory, n)))
                .Where(n => !IsEnvironmentFolder(Path.Combine(environmentDirectory, n)))
                .OrderBy(n => n, StringComparer.Ordinal)
        ];
    }

    /// <summary>
    /// Files that differ between a service as generated and as committed: added, changed or
    /// removed, by name. Line endings don't count, so a checkout with autocrlf compares equal.
    /// </summary>
    public static IReadOnlyList<string> Compare(string treeDirectory, string environmentDirectory, string service)
    {
        var changed = new SortedSet<string>(StringComparer.Ordinal);
        var desired = Files(Path.Combine(treeDirectory, service));
        var current = Files(Path.Combine(environmentDirectory, service));
        foreach (var name in desired.Keys.Union(current.Keys))
        {
            if (!desired.TryGetValue(name, out var a) || !current.TryGetValue(name, out var b) || !SameText(a, b))
            {
                changed.Add(name);
            }
        }

        var desiredRegistration = RegistrationFile(treeDirectory, service);
        var currentRegistration = RegistrationFile(environmentDirectory, service);
        if (File.Exists(desiredRegistration) != File.Exists(currentRegistration) ||
            (File.Exists(desiredRegistration) && !SameText(desiredRegistration, currentRegistration)))
        {
            changed.Add($"{RegistrationFolder}/{service}.yaml");
        }

        return [.. changed];

        static Dictionary<string, string> Files(string dir)
            => Directory.Exists(dir)
                ? Directory.GetFiles(dir).ToDictionary(f => Path.GetFileName(f), f => f, StringComparer.Ordinal)
                : [];
    }

    /// <summary>
    /// Puts the generated services into the clone: each service folder and its registration file
    /// are replaced; services the manifest no longer has are left alone (prune removes them).
    /// The root kustomization.yaml is rewritten to list every service folder present.
    /// </summary>
    public static async Task CopyIntoAsync(
        string treeDirectory, string environmentDirectory, IEnumerable<string> services, CancellationToken ct = default)
    {
        var names = services.ToList();
        foreach (var service in names)
        {
            EnsureNotAnEnvironment(Path.Combine(environmentDirectory, service), service);
            EnsureNotSomeoneElses(environmentDirectory, service);
        }

        Directory.CreateDirectory(Path.Combine(environmentDirectory, RegistrationFolder));
        foreach (var service in names)
        {
            var target = Path.Combine(environmentDirectory, service);
            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: true);
            }

            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(Path.Combine(treeDirectory, service)))
            {
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: true);
            }

            File.Copy(RegistrationFile(treeDirectory, service), RegistrationFile(environmentDirectory, service), overwrite: true);
        }

        var environmentFile = Path.Combine(treeDirectory, RegistrationFolder, EnvironmentFile);
        var committedEnvironmentFile = Path.Combine(environmentDirectory, RegistrationFolder, EnvironmentFile);
        if (File.Exists(environmentFile))
        {
            File.Copy(environmentFile, committedEnvironmentFile, overwrite: true);
        }
        else if (File.Exists(committedEnvironmentFile))
        {
            File.Delete(committedEnvironmentFile);
        }

        await WriteRootKustomizationAsync(environmentDirectory, ct);
    }

    /// <summary>Removes a service's folder and registration file from the clone and relists the rest.</summary>
    public static async Task RemoveAsync(string environmentDirectory, string service, CancellationToken ct = default)
    {
        var folder = Path.Combine(environmentDirectory, service);
        EnsureNotAnEnvironment(folder, service);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        var registration = RegistrationFile(environmentDirectory, service);
        if (File.Exists(registration))
        {
            File.Delete(registration);
        }

        await WriteRootKustomizationAsync(environmentDirectory, ct);
    }

    private static async Task WriteRootKustomizationAsync(string environmentDirectory, CancellationToken ct)
    {
        Directory.CreateDirectory(environmentDirectory);
        await KubernetesManifestGenerator.WriteAsync(environmentDirectory, KustomizationFile,
            RenderKustomization(ListServices(environmentDirectory)), ct);
    }

    private static bool SameText(string pathA, string pathB)
        => File.ReadAllText(pathA).ReplaceLineEndings("\n") == File.ReadAllText(pathB).ReplaceLineEndings("\n");

    // ── Which environment a folder belongs to ─────────────────────────────────

    /// <summary>
    /// File in <see cref="RegistrationFolder"/> that names the environment the folder belongs to.
    /// Not YAML, so an app-of-apps pointed at <see cref="RegistrationFolder"/> doesn't read it.
    /// </summary>
    public const string OwnerFile = ".deployify-environment";

    /// <summary>
    /// Throws unless the environment folder in the clone is <paramref name="environment"/>'s, or no
    /// environment's yet. Two environments with the same <c>gitops.path</c> (a PR environment that
    /// inherited its base's) would otherwise replace each other's services: the base's Application
    /// would sync the PR's manifests and prune the base's objects, and destroying the PR
    /// environment would remove the base's folders.
    /// </summary>
    /// <param name="registrationName">The name this environment gives a service's Application or Kustomization.</param>
    public static void CheckOwner(string environmentDirectory, string repoPath, string environment, Func<string, string> registrationName)
    {
        var registration = Path.Combine(environmentDirectory, RegistrationFolder);
        var ownerFile = Path.Combine(registration, OwnerFile);
        if (File.Exists(ownerFile))
        {
            var owner = File.ReadAllText(ownerFile).Trim();
            if (!string.Equals(owner, environment, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The folder {repoPath} belongs to environment '{owner}', not '{environment}' " +
                    $"({RegistrationFolder}/{OwnerFile} says so): nothing was changed. Give '{environment}' a folder of " +
                    "its own in targetConfig.gitops.path, such as the path of the environment it extends followed by " +
                    $"-{environment}. Any Applications or Kustomizations '{environment}' registered point at the other " +
                    "environment's folder: remove them without deleting what they deployed (Argo CD: take off the resources " +
                    "finalizer first; Flux: set prune to false first), not with destroy.");
            }

            return;
        }

        // Written before the owner file existed: the registrations say whose it is.
        if (!Directory.Exists(registration))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(registration, "*.yaml").Order(StringComparer.Ordinal))
        {
            var service = Path.GetFileNameWithoutExtension(file);
            if (Path.GetFileName(file) == EnvironmentFile || ObjectName(File.ReadAllText(file)) is not { } name)
            {
                continue;
            }

            var expected = registrationName(service);
            if (!string.Equals(name, expected, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The folder {repoPath} was written by another environment: its {RegistrationFolder}/{service}.yaml " +
                    $"registers {service} as {name}, where '{environment}' would name it {expected}. Nothing was changed. " +
                    $"If the folder is another environment's (one that '{environment}' extends, say), give '{environment}' a " +
                    "folder of its own in targetConfig.gitops.path. If it is this environment's (its namespace " +
                    $"prefix changed, or an environment that extends it wrote over it), commit a file {RegistrationFolder}/{OwnerFile} holding '{environment}' to claim it.");
            }
        }
    }

    /// <summary>Marks the environment folder in the clone as <paramref name="environment"/>'s; committed with the services.</summary>
    public static async Task ClaimAsync(string environmentDirectory, string environment, CancellationToken ct = default)
    {
        var registration = Path.Combine(environmentDirectory, RegistrationFolder);
        Directory.CreateDirectory(registration);
        await File.WriteAllTextAsync(Path.Combine(registration, OwnerFile), environment + "\n", ct);
    }

    /// <summary><c>metadata.name</c> of an object Deployify rendered: its first <c>name:</c> indented two spaces.</summary>
    private static string? ObjectName(string yaml)
    {
        foreach (var line in yaml.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("  name:", StringComparison.Ordinal))
            {
                return line["  name:".Length..].Trim().Trim('"', '\'') is { Length: > 0 } name ? name : null;
            }
        }

        return null;
    }
}
