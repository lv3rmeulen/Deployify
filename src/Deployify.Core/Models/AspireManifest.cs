using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Deployify.Core.Models;

/// <summary>
/// Minimal representation of the manifest.json produced by
/// <c>dotnet run --publisher manifest --output-path manifest.json</c>
/// in an Aspire AppHost project.
/// </summary>
public sealed class AspireManifest
{
    [JsonPropertyName("resources")]
    public Dictionary<string, AspireResource> Resources { get; set; } = [];

    /// <summary>Absorbs unknown top-level keys (e.g. $schema, version) without throwing.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class AspireResource
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    /// <summary>For project resources: relative path to .csproj</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>For container resources: Docker image name</summary>
    [JsonPropertyName("image")]
    public string? Image { get; set; }

    /// <summary>For dockerfile.v0 resources: the build context folder. <see cref="Path"/> is the Dockerfile.</summary>
    [JsonPropertyName("context")]
    public string? Context { get; set; }

    /// <summary>For dockerfile.v0 resources: <c>--build-arg</c> values.</summary>
    [JsonPropertyName("buildArgs")]
    public Dictionary<string, string>? BuildArgs { get; set; }

    /// <summary>For container.v1 resources made with AddDockerfile or WithDockerfile: how to build the image.</summary>
    [JsonPropertyName("build")]
    public AspireContainerBuild? Build { get; set; }

    [JsonPropertyName("env")]
    public Dictionary<string, string>? Env { get; set; }

    [JsonPropertyName("bindings")]
    public Dictionary<string, AspireBinding>? Bindings { get; set; }

    [JsonPropertyName("connectionString")]
    public string? ConnectionString { get; set; }

    /// <summary>
    /// Other resources this resource depends on. Aspire does not emit this field;
    /// <see cref="AspireManifestExtensions.WithInferredReferences"/> fills it in from the
    /// <c>{resource.…}</c> placeholders used in env values and connection strings.
    /// </summary>
    [JsonPropertyName("references")]
    public List<AspireReference>? References { get; set; }

    /// <summary>Parent resource (e.g. the server a database resource belongs to).</summary>
    [JsonPropertyName("parent")]
    public string? Parent { get; set; }

    /// <summary>
    /// Resource annotations — used by Aspire integrations such as Dapr.
    /// The Aspire Dapr integration emits dapr annotations here.
    /// </summary>
    [JsonPropertyName("annotations")]
    public Dictionary<string, string>? Annotations { get; set; }

    /// <summary>
    /// For dapr.v0 resources: the Dapr sidecar configuration attached to a project.
    /// </summary>
    [JsonPropertyName("dapr")]
    public AspireDaprConfig? Dapr { get; set; }

    /// <summary>
    /// For dapr.component.v0 resources: the Dapr component definition.
    /// </summary>
    [JsonPropertyName("daprComponent")]
    public AspireDaprComponentConfig? DaprComponent { get; set; }

    /// <summary>
    /// For azure.bicep resources: a hash of the Bicep module and the modules next to it that it uses, so that what
    /// approves or compares a manifest also covers the modules' content. Filled in by
    /// <see cref="AspireManifestExtensions.WithAzureModules"/>; Aspire does not emit it.
    /// </summary>
    [JsonPropertyName("moduleHash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModuleHash { get; set; }

    /// <summary>
    /// For the Bicep module of a Container Apps environment in a virtual network: the parameter that holds the ID of its
    /// subnet. Filled in with <see cref="ModuleHash"/>, as the manifest itself doesn't say it.
    /// </summary>
    [JsonPropertyName("containerAppsSubnet")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ContainerAppsSubnet { get; set; }

    /// <summary>With <see cref="ContainerAppsSubnet"/>: the environment can only be reached from its network.</summary>
    [JsonPropertyName("containerAppsInternal")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ContainerAppsInternal { get; set; }

    /// <summary>For azure.bicep resources: the Bicep file on this machine; null when it isn't there.</summary>
    [JsonIgnore]
    public string? ModuleFile { get; set; }

    /// <summary>Absorbs unknown resource properties (inputs, connections, etc.) without throwing.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    // ── Dapr helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// Returns true when the resource has a Dapr sidecar annotation,
    /// either from the manifest (Aspire Dapr integration) or injected by
    /// <see cref="EnvironmentConfig.DeployDapr"/>.
    /// </summary>
    public bool HasDaprSidecar
        => Annotations is not null &&
            Annotations.TryGetValue("dapr/enabled", out var v) &&
            v.Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>App ID for the Dapr sidecar. Falls back to the resource name.</summary>
    public string? DaprAppId
        => Annotations is not null && Annotations.TryGetValue("dapr/app-id", out var id)
            ? id : null;

    /// <summary>App port Dapr's sidecar will use to call back into the service.</summary>
    public int? DaprAppPort
        => Annotations is not null &&
            Annotations.TryGetValue("dapr/app-port", out var p) &&
            int.TryParse(p, out var port)
            ? port : null;

    /// <summary>The protocol the app speaks to its Dapr sidecar (<c>http</c>, <c>grpc</c>, …), when the AppHost says.</summary>
    public string? DaprAppProtocol
        => Annotations is not null && Annotations.TryGetValue(DaprConstants.AppProtocolAnnotation, out var protocol)
            ? protocol : null;

    // ── Type helpers ──────────────────────────────────────────────────────────

    /// <summary>
    /// True for resources that become a running workload: projects, and containers with an image.
    /// Everything else is either an input or reported by <see cref="Deployments.ManifestAudit"/>;
    /// see <see cref="ResourceTypes.Classify(AspireResource)"/>.
    /// </summary>
    [JsonIgnore]
    public bool IsDeployable => ResourceTypes.IsWorkload(this);

    /// <summary>
    /// True for a job: a scheduled one (see <see cref="JobSchedule"/>), or a run-once one (a resource the AppHost waits on with <c>WaitForCompletion</c>, or
    /// one marked <c>RunOnce</c>). Its image is built like a service's, but targets run it to
    /// completion instead of deploying it as a service. See <see cref="Jobs.JobPlan"/>.
    /// </summary>
    [JsonIgnore]
    public bool IsJob
        => Annotations is not null &&
           Annotations.TryGetValue(Jobs.JobAnnotations.Job, out var v) &&
           v.Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The cron expression of a scheduled job; null for a service or a run-once job.</summary>
    [JsonIgnore]
    public string? JobSchedule => IsJob ? Annotations!.GetValueOrDefault(Jobs.JobAnnotations.Schedule) : null;

    /// <summary>True for .NET project resources (<c>project.v0</c>, <c>project.v1</c>).</summary>
    [JsonIgnore]
    public bool IsProject => ResourceTypes.IsProject(Type);

    /// <summary>
    /// How to build this resource's image from a Dockerfile, or null when it isn't built from one:
    /// a <c>dockerfile.v0</c> resource, or a <c>container.v1</c> resource with a <c>build</c> section.
    /// </summary>
    [JsonIgnore]
    public DockerfileBuild? DockerfileBuild
        => Type == ResourceTypes.Dockerfile && !string.IsNullOrEmpty(Path) && !string.IsNullOrEmpty(Context)
            ? new DockerfileBuild(Context, Path, BuildArgs ?? [], [])
            : ResourceTypes.IsContainer(Type) && Build is { Context.Length: > 0 } b
                ? new DockerfileBuild(b.Context,
                    string.IsNullOrEmpty(b.Dockerfile) ? System.IO.Path.Combine(b.Context, "Dockerfile") : b.Dockerfile,
                    b.Args ?? [], BuildSecret.ReadAll(b.Secrets))
                : null;

    /// <summary>
    /// True when Deployify builds and publishes this resource's image: .NET projects and
    /// Dockerfile builds. Such images are named after the resource under the configured registry.
    /// </summary>
    [JsonIgnore]
    public bool IsBuiltImage => IsProject || DockerfileBuild is not null;

    /// <summary>The first HTTP(S) binding, if the resource has one.</summary>
    [JsonIgnore]
    public KeyValuePair<string, AspireBinding>? HttpBinding
        => Bindings?.FirstOrDefault(b => b.Value.IsHttp) is { Value: not null } kv ? kv : null;

    /// <summary>Returns a shallow copy that carries every field, including unknown ones.</summary>
    public AspireResource Copy() => new()
    {
        Type = Type,
        Path = Path,
        Image = Image,
        Context = Context,
        BuildArgs = BuildArgs,
        Build = Build,
        Env = Env is null ? null : new Dictionary<string, string>(Env),
        Bindings = Bindings,
        ConnectionString = ConnectionString,
        References = References,
        ModuleHash = ModuleHash,
        ModuleFile = ModuleFile,
        ContainerAppsSubnet = ContainerAppsSubnet,
        ContainerAppsInternal = ContainerAppsInternal,
        Parent = Parent,
        Annotations = Annotations is null ? null : new Dictionary<string, string>(Annotations),
        Dapr = Dapr,
        DaprComponent = DaprComponent,
        ExtensionData = ExtensionData
    };
}

/// <summary>The <c>build</c> section of a <c>container.v1</c> resource.</summary>
public sealed class AspireContainerBuild
{
    /// <summary>The build context folder, relative to the manifest file.</summary>
    [JsonPropertyName("context")]
    public string Context { get; set; } = string.Empty;

    /// <summary>The Dockerfile, relative to the manifest file.</summary>
    [JsonPropertyName("dockerfile")]
    public string? Dockerfile { get; set; }

    [JsonPropertyName("args")]
    public Dictionary<string, string>? Args { get; set; }

    /// <summary>Build secrets by name; each is an <c>env</c> or a <c>file</c> secret.</summary>
    [JsonPropertyName("secrets")]
    public Dictionary<string, JsonElement>? Secrets { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// A Dockerfile build, from either a <c>dockerfile.v0</c> resource or a <c>container.v1</c>
/// <c>build</c> section. Paths are as the manifest wrote them until
/// <see cref="AspireManifestExtensions.WithProjectPathsRelativeTo"/> makes them absolute.
/// </summary>
/// <param name="Secrets">The build secrets the manifest asks for, in the manifest's order.</param>
public sealed record DockerfileBuild(
    string Context, string Dockerfile, IReadOnlyDictionary<string, string> Args, IReadOnlyList<BuildSecret> Secrets);

/// <summary>How a build secret reaches the build.</summary>
public enum BuildSecretKind
{
    /// <summary>A type the manifest names that Deployify doesn't know.</summary>
    Unknown,

    /// <summary>A value, usually a parameter (<c>WithBuildSecret</c>), passed through an environment variable.</summary>
    Env,

    /// <summary>A file on the machine that builds, passed by path.</summary>
    File
}

/// <summary>
/// One build secret of a Dockerfile build: <c>RUN --mount=type=secret,id={Name}</c> in the
/// Dockerfile reads it. Aspire writes an <c>env</c> secret as
/// <c>{ "type": "env", "value": "{param.value}" }</c> and a <c>file</c> secret as
/// <c>{ "type": "file", "source": "../path" }</c>.
/// </summary>
/// <param name="Name">The secret's id in the Dockerfile.</param>
/// <param name="Kind">How the secret reaches the build.</param>
/// <param name="Type">The type the manifest wrote, for messages about unknown types.</param>
/// <param name="Value">An <see cref="BuildSecretKind.Env"/> secret's value or expression.</param>
/// <param name="Source">A <see cref="BuildSecretKind.File"/> secret's file, relative to the manifest until made absolute.</param>
public sealed record BuildSecret(string Name, BuildSecretKind Kind, string? Type, string? Value, string? Source)
{
    /// <summary>Reads the <c>secrets</c> of a <c>build</c> section, in the manifest's order.</summary>
    public static IReadOnlyList<BuildSecret> ReadAll(IReadOnlyDictionary<string, JsonElement>? secrets)
        => secrets is null ? [] : [.. secrets.Select(s => Read(s.Key, s.Value))];

    /// <summary>Reads one secret. Anything that isn't an object reads as an unknown type.</summary>
    public static BuildSecret Read(string name, JsonElement element)
    {
        string? Field(string field)
            => element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;

        var type = Field("type");
        var kind = type?.ToLowerInvariant() switch
        {
            "env" => BuildSecretKind.Env,
            "file" => BuildSecretKind.File,
            _ => BuildSecretKind.Unknown
        };
        return new BuildSecret(name, kind, type, Field("value"), Field("source"));
    }
}

public sealed class AspireBinding
{
    [JsonPropertyName("scheme")]
    public string? Scheme { get; set; }

    [JsonPropertyName("protocol")]
    public string? Protocol { get; set; }

    [JsonPropertyName("transport")]
    public string? Transport { get; set; }

    /// <summary>
    /// Port the workload listens on inside its container. Aspire emits this as
    /// <c>targetPort</c>; older manifests and hand-written fixtures use <c>containerPort</c>.
    /// </summary>
    [JsonPropertyName("containerPort")]
    public int? ContainerPort { get; set; }

    /// <summary>
    /// Aspire's name for the container port. Setting it fills <see cref="ContainerPort"/>
    /// unless that was set explicitly, so every target can keep reading ContainerPort.
    /// </summary>
    [JsonPropertyName("targetPort")]
    public int? TargetPort
    {
        get;
        set
        {
            field = value;
            ContainerPort ??= value;
        }
    }

    /// <summary>Host / public port, when Aspire specifies one.</summary>
    [JsonPropertyName("port")]
    public int? Port { get; set; }

    [JsonPropertyName("external")]
    public bool IsExternal { get; set; }

    /// <summary>
    /// True when the binding carries HTTP traffic. Aspire always sets <c>protocol</c> to
    /// <c>tcp</c> and puts http/https in <c>scheme</c> (and <c>transport</c>).
    /// </summary>
    [JsonIgnore]
    public bool IsHttp
        => Scheme is "http" or "https" ||
            Transport is "http" or "http2" ||
            Protocol is "http" or "https";

    /// <summary>True when the binding is a UDP port, which a TCP health check can't connect to.</summary>
    [JsonIgnore]
    public bool IsUdp => string.Equals(Protocol, "udp", System.StringComparison.OrdinalIgnoreCase);

    /// <summary>The URL scheme to use when building addresses for this binding.</summary>
    [JsonIgnore]
    public string EffectiveScheme => Scheme ?? (IsHttp ? "http" : "tcp");

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

public sealed class AspireReference
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// Dapr sidecar config from a <c>dapr.v0</c> resource in the Aspire manifest.
/// </summary>
public sealed class AspireDaprConfig
{
    /// <summary>The project resource this sidecar is attached to (e.g. "weatherapi").</summary>
    [JsonPropertyName("application")]
    public string? Application { get; set; }

    [JsonPropertyName("appId")]
    public string? AppId { get; set; }

    [JsonPropertyName("appPort")]
    public int? AppPort { get; set; }

    [JsonPropertyName("appProtocol")]
    public string? AppProtocol { get; set; }

    [JsonPropertyName("appChannelAddress")]
    public string? AppChannelAddress { get; set; }

    [JsonPropertyName("daprHttpPort")]
    public int? DaprHttpPort { get; set; }

    [JsonPropertyName("daprGrpcPort")]
    public int? DaprGrpcPort { get; set; }

    [JsonPropertyName("metricsPort")]
    public int? MetricsPort { get; set; }

    [JsonPropertyName("resourcesPath")]
    public List<string>? ResourcesPath { get; set; }

    [JsonPropertyName("schedulerHostAddress")]
    public string? SchedulerHostAddress { get; set; }

    [JsonPropertyName("placementHostAddress")]
    public string? PlacementHostAddress { get; set; }

    [JsonPropertyName("appHealthProbeTimeout")]
    public int? AppHealthProbeTimeout { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// Dapr component config from a <c>dapr.component.v0</c> resource in the Aspire manifest.
/// </summary>
public sealed class AspireDaprComponentConfig
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// Extension methods for <see cref="AspireManifest"/>.
/// </summary>
public static class AspireManifestExtensions
{
    /// <summary>
    /// Returns the manifest with an Aspire Dashboard container resource injected when
    /// <see cref="EnvironmentConfig.DeployDashboard"/> is true.
    /// If the dashboard is already present in the manifest it is not added again.
    /// </summary>
    public static AspireManifest WithDashboardIfEnabled(
        this AspireManifest manifest, EnvironmentConfig config)
    {
        if (!config.DeployDashboard)
        {
            return manifest;
        }

        if (manifest.Resources.ContainsKey(AspireDashboard.ResourceName))
        {
            return manifest;
        }

        var db = config.Dashboard;
        var env = new Dictionary<string, string>
        {
            // What the dashboard listens on. Older images read the DOTNET_ name, newer ones prefer the other.
            ["ASPNETCORE_URLS"] = $"http://+:{db.Port}",
            ["ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL"] = $"http://+:{db.OtlpPort}",
            ["DOTNET_DASHBOARD_OTLP_ENDPOINT_URL"] = $"http://+:{db.OtlpPort}"
        };
        var browserToken = Secrets.Resolve(db.BrowserToken);
        if (browserToken is not null)
        {
            env["DASHBOARD__FRONTEND__AUTHMODE"] = "BrowserToken";
            env["DASHBOARD__FRONTEND__BROWSERTOKEN"] = browserToken;
        }

        var injected = new Dictionary<string, AspireResource>(manifest.Resources)
        {
            [AspireDashboard.ResourceName] = new()
            {
                Type = AspireDashboard.ResourceType,
                Image = $"{AspireDashboard.Image}:{db.ImageTag}",
                Env = env,
                Bindings = new Dictionary<string, AspireBinding>
                {
                    ["http"] = new() { Scheme = "http", Protocol = "tcp", ContainerPort = db.Port, IsExternal = true },
                    // Not external: it takes telemetry from anyone who can reach it.
                    [AspireDashboard.OtlpBinding] = new() { Scheme = "grpc", Protocol = "tcp", ContainerPort = db.OtlpPort }
                }
            }
        };

        return new AspireManifest { Resources = injected, ExtensionData = manifest.ExtensionData };
    }

    /// <summary>
    /// Returns the manifest with Dapr sidecar annotations merged in from <c>dapr.v0</c>
    /// resources (the Aspire Dapr integration format) and optionally injected on all
    /// remaining project/container resources when <see cref="EnvironmentConfig.DeployDapr"/>
    /// is true.
    ///
    /// <c>dapr.v0</c> and <c>dapr.component.v0</c> resources are removed from the returned
    /// manifest — their configuration is folded into annotations on the linked project resource.
    /// </summary>
    public static AspireManifest WithDaprIfEnabled(
        this AspireManifest manifest, EnvironmentConfig config)
    {
        // ── Pass 1: fold dapr.v0 sidecar configs into their linked project resources ──
        var daprSidecars = manifest.Resources
            .Where(kv => kv.Value.Type == "dapr.v0" && kv.Value.Dapr?.Application is not null)
            .ToDictionary(kv => kv.Value.Dapr!.Application!, kv => kv.Value.Dapr!);

        var withoutDaprResources = manifest.Resources
            .Where(kv => kv.Value.Type is not ("dapr.v0" or "dapr.component.v0"))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        if (daprSidecars.Count > 0)
        {
            foreach (var (appName, daprCfg) in daprSidecars)
            {
                if (!withoutDaprResources.TryGetValue(appName, out var resource))
                {
                    continue;
                }

                var annotations = new Dictionary<string, string>(resource.Annotations ?? [])
                {
                    [DaprConstants.EnabledAnnotation] = "true",
                    [DaprConstants.AppIdAnnotation] = daprCfg.AppId ?? appName
                };
                if (daprCfg.AppPort.HasValue)
                {
                    annotations[DaprConstants.AppPortAnnotation] = daprCfg.AppPort.Value.ToString();
                }

                if (!string.IsNullOrWhiteSpace(daprCfg.AppProtocol))
                {
                    annotations[DaprConstants.AppProtocolAnnotation] = daprCfg.AppProtocol;
                }

                if (daprCfg.DaprHttpPort.HasValue)
                {
                    annotations[DaprConstants.HttpPortAnnotation] = daprCfg.DaprHttpPort.Value.ToString();
                }

                if (daprCfg.DaprGrpcPort.HasValue)
                {
                    annotations[DaprConstants.GrpcPortAnnotation] = daprCfg.DaprGrpcPort.Value.ToString();
                }

                if (daprCfg.ResourcesPath is { Count: > 0 })
                {
                    annotations["dapr/resources-path"] = string.Join(",", daprCfg.ResourcesPath);
                }

                var folded = resource.Copy();
                folded.Annotations = annotations;
                withoutDaprResources[appName] = folded;
            }
        }

        var working = new AspireManifest { Resources = withoutDaprResources, ExtensionData = manifest.ExtensionData };

        // ── Pass 2: optionally inject annotations on remaining unannotated resources ──
        if (!config.DeployDapr)
        {
            return working;
        }

        var dapr = config.Dapr;
        var index = 0;
        var injected = new Dictionary<string, AspireResource>();

        foreach (var (name, resource) in working.Resources)
        {
            if (!resource.IsDeployable)
            {
                injected[name] = resource;
                continue;
            }

            if (resource.HasDaprSidecar)
            {
                injected[name] = resource;
                index++;
                continue;
            }

            var annotations = new Dictionary<string, string>(resource.Annotations ?? [])
            {
                [DaprConstants.EnabledAnnotation] = "true",
                [DaprConstants.AppIdAnnotation] = name,
                [DaprConstants.HttpPortAnnotation] = (dapr.DaprHttpPort + index).ToString(),
                [DaprConstants.GrpcPortAnnotation] = (dapr.DaprGrpcPort + index).ToString()
            };

            var httpPort = resource.Bindings?.Values
                .FirstOrDefault(b => b.Scheme?.StartsWith("http",
                    StringComparison.OrdinalIgnoreCase) == true)?.ContainerPort;
            if (httpPort.HasValue)
            {
                annotations[DaprConstants.AppPortAnnotation] = httpPort.Value.ToString();
            }

            var annotated = resource.Copy();
            annotated.Annotations = annotations;
            injected[name] = annotated;

            index++;
        }

        return new AspireManifest { Resources = injected, ExtensionData = manifest.ExtensionData };
    }

    // ── Dependency inference ──────────────────────────────────────────────────

    internal static readonly Regex s_placeholderRef =
        new(@"\{(?<res>[A-Za-z0-9_-]+)\.", RegexOptions.Compiled);

    /// <summary>
    /// Makes every resource <c>path</c> (project files) absolute. Aspire writes them relative to
    /// the manifest file's folder, so a manifest read from anywhere other than one level below
    /// the AppHost (where the CLI keeps it) needs its paths anchored to that folder.
    /// </summary>
    public static AspireManifest WithProjectPathsRelativeTo(this AspireManifest manifest, string manifestDirectory)
    {
        foreach (var resource in manifest.Resources.Values)
        {
            if (string.IsNullOrEmpty(resource.Path) || System.IO.Path.IsPathRooted(resource.Path))
            {
                continue;
            }

            var normalized = resource.Path.Replace('\\', System.IO.Path.DirectorySeparatorChar)
                                          .Replace('/', System.IO.Path.DirectorySeparatorChar);
            resource.Path = System.IO.Path.GetFullPath(System.IO.Path.Combine(manifestDirectory, normalized));
        }

        return manifest;
    }

    /// <summary>
    /// Finds the Bicep module of every azure.bicep resource, whose <c>path</c> is relative to the manifest file, and
    /// hashes it. The path itself stays as it is, so the manifest is the same on every machine.
    /// </summary>
    public static AspireManifest WithAzureModules(this AspireManifest manifest, string manifestDirectory)
    {
        Jobs.ContainerAppJobs.Annotate(manifest, manifestDirectory);

        foreach (var resource in manifest.Resources.Values.Where(r => ResourceTypes.IsAzureModule(r.Type) && !string.IsNullOrEmpty(r.Path)))
        {
            var file = System.IO.Path.GetFullPath(System.IO.Path.Combine(manifestDirectory,
                resource.Path!.Replace('\\', System.IO.Path.DirectorySeparatorChar).Replace('/', System.IO.Path.DirectorySeparatorChar)));
            if (!System.IO.File.Exists(file))
            {
                continue;
            }

            var text = new System.Text.StringBuilder();
            Read(file, [], text);
            resource.ModuleFile = file;
            resource.ModuleHash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())));

            var source = text.ToString();
            if (source.Contains("'Microsoft.App/managedEnvironments@", StringComparison.Ordinal) && s_containerAppsSubnet.Match(source) is { Success: true } subnet)
            {
                resource.ContainerAppsSubnet = subnet.Groups["parameter"].Value;
                resource.ContainerAppsInternal = s_internalEnvironment.IsMatch(source);
            }
        }

        AspireContainerApp.Annotate(manifest, manifestDirectory);
        return manifest;

        static void Read(string file, HashSet<string> seen, System.Text.StringBuilder text)
        {
            if (!seen.Add(file) || !System.IO.File.Exists(file))
            {
                return;
            }

            var source = System.IO.File.ReadAllText(file).ReplaceLineEndings("\n");
            text.Append(source).Append('\0');
            foreach (Match used in s_localModule.Matches(source))
            {
                Read(System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file)!, used.Groups["path"].Value)), seen, text);
            }
        }
    }

    private static readonly Regex s_containerAppsSubnet = new(@"^\s*infrastructureSubnetId:\s*(?<parameter>\w+)\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex s_internalEnvironment = new(@"^\s*internal:\s*true\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>A Bicep file that another one uses, by its path: <c>module x './x.bicep' = {</c>.</summary>
    private static readonly Regex s_localModule = new(@"'(?<path>[^'\n:]+\.bicep)'", RegexOptions.Compiled);

    /// <summary>
    /// Makes the Dockerfile and build context of every Dockerfile build absolute. Aspire writes
    /// them relative to the manifest file, which Deployify keeps in the output folder, so they
    /// can't be read relative to the AppHost.
    /// </summary>
    /// <summary>
    /// Makes every bind mount's <c>source</c> (<c>WithBindMount</c>) an absolute path. Aspire writes it
    /// relative to the manifest's folder, and a target that mounts it (Compose) runs Docker from elsewhere.
    /// </summary>
    public static AspireManifest WithBindMountsRelativeTo(this AspireManifest manifest, string manifestDirectory)
    {
        foreach (var resource in manifest.Resources.Values)
        {
            if (resource.ExtensionData is not { } ext || !ext.TryGetValue("bindMounts", out var binds) ||
                binds.ValueKind != JsonValueKind.Array ||
                System.Text.Json.Nodes.JsonNode.Parse(binds.GetRawText()) is not System.Text.Json.Nodes.JsonArray list)
            {
                continue;
            }

            foreach (var mount in list.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                if (mount["source"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var source) &&
                    source.Length > 0 && !System.IO.Path.IsPathRooted(source))
                {
                    mount["source"] = System.IO.Path.GetFullPath(System.IO.Path.Combine(manifestDirectory,
                        source.Replace('\\', System.IO.Path.DirectorySeparatorChar).Replace('/', System.IO.Path.DirectorySeparatorChar)));
                }
            }

            ext["bindMounts"] = JsonSerializer.SerializeToElement(list);
        }

        return manifest;
    }

    public static AspireManifest WithBuildPathsRelativeTo(this AspireManifest manifest, string manifestDirectory)
    {
        string Absolute(string path)
            => System.IO.Path.GetFullPath(System.IO.Path.Combine(manifestDirectory,
                path.Replace('\\', System.IO.Path.DirectorySeparatorChar).Replace('/', System.IO.Path.DirectorySeparatorChar)));

        foreach (var resource in manifest.Resources.Values)
        {
            if (resource.Type == ResourceTypes.Dockerfile)
            {
                if (!string.IsNullOrEmpty(resource.Context))
                {
                    resource.Context = Absolute(resource.Context);
                }

                if (!string.IsNullOrEmpty(resource.Path))
                {
                    resource.Path = Absolute(resource.Path);
                }
            }
            else if (resource.Build is { } build && !string.IsNullOrEmpty(build.Context))
            {
                build.Context = Absolute(build.Context);
                if (!string.IsNullOrEmpty(build.Dockerfile))
                {
                    build.Dockerfile = Absolute(build.Dockerfile);
                }

                // A file secret's source is relative to the manifest too.
                foreach (var (name, element) in build.Secrets?.ToList() ?? [])
                {
                    if (BuildSecret.Read(name, element) is { Kind: BuildSecretKind.File, Source: { Length: > 0 } source } &&
                        !System.IO.Path.IsPathRooted(source) &&
                        System.Text.Json.Nodes.JsonNode.Parse(element.GetRawText()) is System.Text.Json.Nodes.JsonObject secret)
                    {
                        secret["source"] = Absolute(source);
                        build.Secrets![name] = JsonSerializer.SerializeToElement(secret);
                    }
                }
            }
        }

        return manifest;
    }

    /// <summary>
    /// Aspire's manifest has no <c>references</c> field: a dependency shows up as a
    /// <c>{other.bindings.http.url}</c> or <c>{db.connectionString}</c> placeholder.
    /// This fills <see cref="AspireResource.References"/> from those placeholders for every
    /// resource that doesn't already list references. Placeholders that point at
    /// non-workload resources (parameters, values, databases) are followed through to the
    /// workload they ultimately resolve to, so a service depending on
    /// <c>{appdb.connectionString}</c> ends up depending on the postgres container.
    /// </summary>
    public static AspireManifest WithInferredReferences(this AspireManifest manifest)
    {
        var resources = manifest.Resources;
        var result = new Dictionary<string, AspireResource>(resources.Count);

        foreach (var (name, resource) in resources)
        {
            if (resource.References is { Count: > 0 } || !resource.IsDeployable)
            {
                result[name] = resource;
                continue;
            }

            var deps = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var text in PlaceholderSources(resource))
            {
                CollectWorkloads(text, name, resources, deps, depth: 0);
            }

            if (deps.Count == 0)
            {
                result[name] = resource;
                continue;
            }

            var copy = resource.Copy();
            copy.References = [.. deps.Select(d => new AspireReference { Name = d })];
            result[name] = copy;
        }

        return new AspireManifest { Resources = result, ExtensionData = manifest.ExtensionData };
    }

    internal static IEnumerable<string> PlaceholderSources(AspireResource resource)
    {
        if (resource.Env is not null)
        {
            foreach (var v in resource.Env.Values)
            {
                yield return v;
            }
        }

        if (resource.ConnectionString is not null)
        {
            yield return resource.ConnectionString;
        }

        if (resource.ExtensionData is not null &&
            resource.ExtensionData.TryGetValue("args", out var args) &&
            args.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in args.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.String)
                {
                    yield return a.GetString()!;
                }
            }
        }

        foreach (var settings in TargetSettings.All(resource))
        {
            yield return settings;
        }
    }

    private static void CollectWorkloads(
        string text, string self, IReadOnlyDictionary<string, AspireResource> resources,
        ISet<string> deps, int depth)
    {
        if (depth > 8)
        {
            return; // guard against cycles between value resources
        }

        foreach (Match m in s_placeholderRef.Matches(text))
        {
            var target = m.Groups["res"].Value;
            if (target == self || !resources.TryGetValue(target, out var res))
            {
                continue;
            }

            if (res.IsDeployable)
            {
                deps.Add(target);
                continue;
            }

            // Follow non-workload resources (value.v0, *.database.v0, …) to what they point at.
            if (res.Parent is not null && resources.TryGetValue(res.Parent, out var parent) && parent.IsDeployable && res.Parent != self)
            {
                deps.Add(res.Parent);
            }

            if (res.ConnectionString is not null)
            {
                CollectWorkloads(res.ConnectionString, self, resources, deps, depth + 1);
            }

            if (res.ExtensionData is not null &&
                res.ExtensionData.TryGetValue("value", out var v) &&
                v.ValueKind == JsonValueKind.String)
            {
                CollectWorkloads(v.GetString()!, self, resources, deps, depth + 1);
            }
        }
    }
}
