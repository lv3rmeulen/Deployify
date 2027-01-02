using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Models;
using Deployify.Core.SecretBackends;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.AwsEcs;

/// <summary>
/// Generates AWS ECS task definition JSON files from Aspire resources.
///
/// Output per service:
///   {outputDir}/{serviceName}.taskdef.json
///
/// The JSON matches the RegisterTaskDefinition API shape so it can be
/// passed directly to `aws ecs register-task-definition --cli-input-json`.
/// </summary>
public sealed class EcsTaskDefinitionGenerator(ILogger? logger = null)
{
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<EcsService>> GenerateAsync(
        AspireManifest manifest,
        EnvironmentConfig config,
        EcsTargetConfig ecsConfig, CancellationToken ct = default)
    {
        var services = new List<EcsService>();
        var ports = ServicePorts.Assign(manifest, ecsConfig.BasePort);
        // With Service Connect each service is reachable at <name>:<port>.
        var resolver = new PlaceholderResolver(manifest, ports, new EndpointStrategy(), ParameterResolution.For(config));
        IReadOnlyList<(string Name, string Content)>? daprComponents = null;

        foreach (var (name, resource) in manifest.Resources)
        {
            if (!resource.IsDeployable)
            {
                continue;
            }

            config.ServiceOverrides.TryGetValue(name, out var overrides);

            var svc = new EcsService
            {
                Name = name,
                ImageTag = overrides?.ImageTag ?? config.ImageTag,
                DesiredCount = overrides?.Count ?? ResourceReplicas.Read(resource) ?? ecsConfig.DefaultDesiredCount,
                CountIsSet = overrides?.Count is not null || ResourceReplicas.Read(resource) is not null,
                Cpu = ecsConfig.DefaultCpu,
                Memory = ecsConfig.DefaultMemory,
                IsProjectService = resource.IsProject,
                Dependencies = resource.References?.Select(r => r.Name).ToList() ?? [],
                Rollout = RolloutStrategies.For(config, name)
            };

            svc.Image = ServiceImage.For(name, resource, config);

            // Values that contain a secret parameter are kept apart and stored the target's own way.
            var env = await resolver.ResolveEnvironmentAsync(resource.Env, overrides?.Env, ct);
            svc.Env = env.Plain;
            svc.SecretEnv = env.Secrets;

            if (resource.Bindings is not null)
            {
                foreach (var (label, binding) in resource.Bindings)
                {
                    svc.PortMappings.Add(new EcsPortMapping
                    {
                        Name = label,
                        ContainerPort = ports[(name, label)],
                        Protocol = binding.Protocol?.ToLowerInvariant() == "udp" ? "udp" : "tcp",
                        IsHttp = binding.IsHttp,
                        IsExternal = binding.IsExternal
                    });
                }
            }

            ApplyProbes(svc, resource, ecsConfig, label => ports[(name, label)]);

            // Dapr
            if (resource.HasDaprSidecar)
            {
                svc.DaprEnabled = true;
                svc.DaprAppId = resource.DaprAppId ?? name;
                (svc.DaprAppPort, svc.DaprAppProtocol) = DaprEndpoint.For(resource, label => ports[(name, label)]);
                if (resource.Annotations!.TryGetValue(DaprConstants.HttpPortAnnotation, out var hp)
                    && int.TryParse(hp, out var httpP))
                {
                    svc.DaprHttpPort = httpP;
                }

                if (resource.Annotations!.TryGetValue(DaprConstants.GrpcPortAnnotation, out var gp)
                    && int.TryParse(gp, out var grpcP))
                {
                    svc.DaprGrpcPort = grpcP;
                }

                svc.DaprVersion = config.Dapr.DaprVersion;
                svc.DaprComponents = daprComponents ??= EcsDaprComponents.Read(config.Dapr, config.StateDirectory);
                if (string.Equals(svc.DaprVersion, "latest", StringComparison.OrdinalIgnoreCase))
                {
                    Warn("The Dapr sidecar runs daprio/daprd:latest, so tasks started at different times can run different Dapr " +
                         "versions. Set dapr.daprVersion (deployify env set --dapr-version) to the version your app is built for.");
                }
            }

            services.Add(svc);
        }

        Unresolved = [.. resolver.Unresolved];
        return services;
    }

    private void ApplyProbes(EcsService svc, AspireResource resource, EcsTargetConfig ecsConfig, Func<string, int> port)
    {
        var probes = HttpProbe.Read(svc.Name, resource, port);
        if (ecsConfig.GenerateHealthChecks)
        {
            svc.HealthCheck = HttpProbes.One(svc.Name, probes, "ECS", restarts: true, _ => true, "", Warn);
            svc.StartSeconds = HttpProbes.StartSeconds(probes);
        }
        else if (probes.Count > 0)
        {
            Warn($"{svc.Name}: its health probes are left out: ECS runs a check inside the container, which needs a shell there. " +
                 "If its image has one, set ecs.generateHealthChecks to true.");
        }
    }

    private void Warn(string message)
    {
        if (_warned.Add(message))
        {
            logger?.LogWarning("{Message}", message);
        }
    }

    /// <summary>Placeholders from the last <see cref="Generate"/> call that could not be resolved.</summary>
    public IReadOnlyList<string> Unresolved { get; private set; } = [];

    /// <summary>The task definition file's contents for a service, as <see cref="WriteTaskDefinitionAsync"/> writes them.</summary>
    public static string SerializeTaskDefinition(EcsService service, EnvironmentConfig config, EcsTargetConfig ecsConfig)
        => JsonSerializer.Serialize(BuildTaskDefinition(service, config, ecsConfig), new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

    /// <summary>
    /// A short hash of a task definition file, which apply puts on the service as its <c>deployify-spec</c> tag and diff
    /// compares with the file it would deploy now. Secret values aren't in the file, so they aren't in the hash.
    /// </summary>
    public static string SpecHash(string taskDefinitionJson)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(taskDefinitionJson.ReplaceLineEndings("\n"))))[..16];

    public async Task<string> WriteTaskDefinitionAsync(
        EcsService service,
        EnvironmentConfig config,
        EcsTargetConfig ecsConfig,
        string outputDirectory,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(outputDirectory);

        var json = SerializeTaskDefinition(service, config, ecsConfig);

        var path = Path.Combine(outputDirectory, $"{service.Name}.taskdef.json");
        // No BOM: the AWS CLI rejects JSON input that starts with one.
        await File.WriteAllTextAsync(path, json, new UTF8Encoding(false), ct);
        if (config.Secrets.IsExternal && service.SecretEnv.Count > 0)
        {
            SecretLeakScanner.EnsureClean([path], SecretKeys.SecretValues(service.SecretEnv.Values));
        }

        service.TaskDefinitionPath = path;
        return path;
    }

    /// <summary>
    /// The task definition family of a service: <c>{prefix}-{service}</c>. Families belong to the whole account and
    /// region, so the prefix is <c>taskDefinitionFamilyPrefix</c>, or the cluster and the Deployify environment
    /// (<c>{cluster}-{environment}</c>), which keeps environments in one account apart. Only letters, digits, hyphens
    /// and underscores are kept, and the name is cut to ECS's 255 characters.
    /// </summary>
    public static string Family(EcsTargetConfig ecsConfig, string serviceName)
    {
        var prefix = !string.IsNullOrWhiteSpace(ecsConfig.TaskDefinitionFamilyPrefix)
            ? ecsConfig.TaskDefinitionFamilyPrefix
            : string.IsNullOrWhiteSpace(ecsConfig.DeployifyEnvironment)
                ? ecsConfig.ClusterName
                : $"{ecsConfig.ClusterName}-{ecsConfig.DeployifyEnvironment}";
        var family = new string([.. $"{prefix}-{serviceName}".Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')]);
        return family.Length > 255 ? family[..255] : family;
    }

    /// <summary>
    /// The SSM parameter that held secret env var <paramref name="key"/> of a service before secrets got revisions of
    /// their own (revision 0 of <see cref="EcsSecretRevisions"/>).
    /// </summary>
    public static string SecretParameterName(EcsTargetConfig ecsConfig, string serviceName, string key)
        => $"{SecretsPrefix(ecsConfig)}/{serviceName}/{key}";

    /// <summary>SSM path under which generated parameter values are kept (ssm backend).</summary>
    public static string GeneratedParametersPath(EcsTargetConfig ecsConfig) => $"{SecretsPrefix(ecsConfig)}/_parameters";

    /// <summary>The SSM path prefix: <c>secretsPrefix</c>, or <c>/deployify/{cluster}</c>.</summary>
    public static string SecretsPrefix(EcsTargetConfig ecsConfig)
    {
        var prefix = string.IsNullOrWhiteSpace(ecsConfig.SecretsPrefix)
            ? $"/deployify/{ecsConfig.ClusterName}"
            : ecsConfig.SecretsPrefix.TrimEnd('/');
        if (!prefix.StartsWith('/'))
        {
            prefix = "/" + prefix;
        }

        return prefix;
    }

    /// <summary>
    /// The Secrets Manager secret holding a service's secret env vars (SecretsManager backend):
    /// the SSM prefix without its leading slash, then the service, e.g. <c>deployify/prod/api</c>.
    /// </summary>
    public static string ServiceSecretName(EcsTargetConfig ecsConfig, string serviceName)
        => $"{SecretsPrefix(ecsConfig).TrimStart('/')}/{serviceName}";

    /// <summary>The Secrets Manager secret holding generated parameter values (SecretsManager backend).</summary>
    public static string GeneratedParametersSecretName(EcsTargetConfig ecsConfig)
        => $"{SecretsPrefix(ecsConfig).TrimStart('/')}/_parameters";

    /// <summary>
    /// The <c>valueFrom</c> written to the task definition file for a Secrets Manager secret key.
    /// The account ID and the ARN's random suffix aren't known until the secret exists, so apply
    /// replaces it with the full ARN, pinned to the version it just wrote (see <see cref="PinSecretsManagerReferences"/>).
    /// </summary>
    public static string SecretsManagerValueFrom(EcsTargetConfig ecsConfig, string serviceName, string key)
        => $"arn:{Partition(ecsConfig.Region)}:secretsmanager:{ecsConfig.Region}:{AccountPlaceholder}:secret:" +
           $"{ServiceSecretName(ecsConfig, serviceName)}:{key}::";

    /// <summary>Stands in for the account ID in a task definition file until apply fills in the real ARN.</summary>
    public const string AccountPlaceholder = "ACCOUNT_ID";

    private static string Partition(string region)
        => region.StartsWith("cn-", StringComparison.Ordinal) ? "aws-cn"
            : region.StartsWith("us-gov-", StringComparison.Ordinal) ? "aws-us-gov"
            : "aws";

    /// <summary>
    /// Rewrites every Secrets Manager <c>valueFrom</c> of a task definition to
    /// <c>{secretArn}:{env var}::{versionId}</c>, so the revision reads exactly the version
    /// written with it. Rolling back to an older revision then also brings back its secrets.
    /// </summary>
    public static string PinSecretsManagerReferences(string taskDefinitionJson, string secretArn, string versionId)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(taskDefinitionJson)!;
        foreach (var container in root["containerDefinitions"]?.AsArray() ?? [])
        {
            foreach (var secret in container?["secrets"]?.AsArray() ?? [])
            {
                if (secret?["valueFrom"]?.GetValue<string>() is { } from &&
                    from.Contains(":secretsmanager:", StringComparison.Ordinal) &&
                    secret["name"]?.GetValue<string>() is { } name)
                {
                    secret["valueFrom"] = $"{secretArn}:{name}::{versionId}";
                }
            }
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Whether a task definition names an execution role.</summary>
    public static bool HasExecutionRole(string taskDefinitionJson)
        => System.Text.Json.Nodes.JsonNode.Parse(taskDefinitionJson)?["executionRoleArn"]?.GetValue<string>() is { Length: > 0 };

    /// <summary>The task definition with <paramref name="roleArn"/> as its execution role.</summary>
    public static string WithExecutionRole(string taskDefinitionJson, string roleArn)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(taskDefinitionJson)!;
        root["executionRoleArn"] = roleArn;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // ── Task definition builder ───────────────────────────────────────────────

    private static object BuildTaskDefinition(
        EcsService service, EnvironmentConfig config, EcsTargetConfig ecsConfig)
    {
        var logGroup = ecsConfig.LogGroupName ?? $"/deployify/{ecsConfig.ClusterName}";
        var imageRef = ImageReference.Format(service.Image!, service.ImageTag);

        // CPU and memory are set on the task only. Giving the app container the full task
        // allowance left no room for the Dapr sidecar, and ECS rejects a task whose
        // containers reserve more than the task has.
        var containerDef = new Dictionary<string, object?>
        {
            ["name"] = service.Name,
            ["image"] = imageRef,
            ["essential"] = true
        };

        if (service.PortMappings.Count > 0)
        {
            containerDef["portMappings"] = service.PortMappings.Select(p => new Dictionary<string, object>
            {
                ["containerPort"] = p.ContainerPort,
                ["protocol"] = p.Protocol,
                ["name"] = p.Name
            }).ToList();
        }

        if (service.HealthCheck is { Settings: var probe })
        {
            // Within the limits of the ECS API, which turns down anything outside them.
            containerDef["healthCheck"] = new Dictionary<string, object>
            {
                ["command"] = new[] { "CMD-SHELL", HttpProbes.ShellCommand(service.HealthCheck) },
                ["interval"] = Math.Clamp(probe.PeriodSeconds ?? 30, 5, 300),
                ["timeout"] = Math.Clamp(probe.TimeoutSeconds ?? 5, 2, 60),
                ["retries"] = Math.Clamp(probe.FailureThreshold ?? 3, 1, 10),
                ["startPeriod"] = Math.Clamp(Math.Max(probe.InitialDelaySeconds ?? 0, service.StartSeconds), 0, 300)
            };
        }

        if (service.Env.Count > 0)
        {
            containerDef["environment"] = service.Env
                .Select(kvp => new Dictionary<string, string>
                {
                    ["name"] = kvp.Key,
                    ["value"] = kvp.Value
                }).ToList();
        }

        // Secret env vars are read from SSM Parameter Store (or one Secrets Manager secret per
        // service) at task start; apply writes them.
        if (service.SecretEnv.Count > 0)
        {
            var secretsManager = config.Secrets.Backend == SecretBackendType.SecretsManager;
            containerDef["secrets"] = service.SecretEnv.Keys
                .Select(key => new Dictionary<string, string>
                {
                    ["name"] = key,
                    ["valueFrom"] = secretsManager
                        ? SecretsManagerValueFrom(ecsConfig, service.Name, key)
                        : EcsSecretRevisions.TemplateName(ecsConfig, service.Name, key)
                }).ToList();
        }

        // CloudWatch logging
        containerDef["logConfiguration"] = new Dictionary<string, object>
        {
            ["logDriver"] = "awslogs",
            ["options"] = new Dictionary<string, string>
            {
                ["awslogs-group"] = logGroup,
                ["awslogs-region"] = ecsConfig.Region,
                ["awslogs-stream-prefix"] = service.Name,
                // Create the log group on first start; otherwise every task fails to
                // launch until someone creates it by hand.
                ["awslogs-create-group"] = "true"
            }
        };

        var containerDefs = new List<Dictionary<string, object?>> { containerDef };
        var volumes = new List<Dictionary<string, object>>();

        if (service.DaprEnabled)
        {
            var daprArgs = new List<string>
            {
                "./daprd",
                "--app-id", service.DaprAppId ?? service.Name,
                "--dapr-http-port", service.DaprHttpPort.ToString(),
                "--dapr-grpc-port", service.DaprGrpcPort.ToString(),
                "--log-level", config.Dapr.LogLevel
            };
            if (service.DaprAppPort.HasValue)
            {
                daprArgs.Add("--app-port");
                daprArgs.Add(service.DaprAppPort.Value.ToString());
            }

            if (service.DaprAppProtocol is { } protocol)
            {
                daprArgs.AddRange(["--app-protocol", protocol]);
            }

            var dependsOn = new List<Dictionary<string, object>>
            {
                new() { ["containerName"] = service.Name, ["condition"] = "START" }
            };
            var sidecar = new Dictionary<string, object?>
            {
                ["name"] = $"{service.Name}-dapr",
                ["image"] = $"{DaprConstants.SidecarImage}:{service.DaprVersion}",
                ["essential"] = false,
                ["command"] = daprArgs,
                ["portMappings"] = new[]
                {
                    new Dictionary<string, object> { ["containerPort"] = service.DaprHttpPort, ["protocol"] = "tcp" },
                    new Dictionary<string, object> { ["containerPort"] = service.DaprGrpcPort, ["protocol"] = "tcp" }
                },
                ["dependsOn"] = dependsOn,
                ["memoryReservation"] = 64
            };

            // The components folder is on the machine that runs Deployify: a container writes its files to a task
            // volume, and the sidecar starts once it has.
            if (service.DaprComponents.Count > 0)
            {
                var writer = $"{service.Name}-dapr-components";
                daprArgs.AddRange(["--resources-path", EcsDaprComponents.MountPath]);
                sidecar["mountPoints"] = new[]
                {
                    new Dictionary<string, object>
                    {
                        ["sourceVolume"] = EcsDaprComponents.Volume, ["containerPath"] = EcsDaprComponents.MountPath, ["readOnly"] = true
                    }
                };
                dependsOn.Add(new() { ["containerName"] = writer, ["condition"] = "SUCCESS" });
                containerDefs.Add(new Dictionary<string, object?>
                {
                    ["name"] = writer,
                    ["image"] = EcsDaprComponents.WriterImage,
                    ["essential"] = false,
                    ["entryPoint"] = new[] { "sh", "-c" },
                    ["command"] = new[] { EcsDaprComponents.Script(service.DaprComponents) },
                    ["mountPoints"] = new[]
                    {
                        new Dictionary<string, object> { ["sourceVolume"] = EcsDaprComponents.Volume, ["containerPath"] = EcsDaprComponents.MountPath }
                    },
                    ["memoryReservation"] = 16
                });
                volumes.Add(new Dictionary<string, object> { ["name"] = EcsDaprComponents.Volume });
            }

            containerDefs.Add(sidecar);
        }

        var taskDef = new Dictionary<string, object?>
        {
            ["family"] = Family(ecsConfig, service.Name),
            ["containerDefinitions"] = containerDefs,
            ["cpu"] = service.Cpu.ToString(),
            ["memory"] = service.Memory.ToString(),
            ["networkMode"] = "awsvpc",
            ["requiresCompatibilities"] = new[] { ecsConfig.LaunchType.ToString().ToUpperInvariant() }
        };

        if (volumes.Count > 0)
        {
            taskDef["volumes"] = volumes;
        }

        if (ecsConfig.ExecutionRoleArn is not null)
        {
            taskDef["executionRoleArn"] = ecsConfig.ExecutionRoleArn;
        }

        if (ecsConfig.TaskRoleArn is not null)
        {
            taskDef["taskRoleArn"] = ecsConfig.TaskRoleArn;
        }

        // The service's tags, so a revision can be traced to its environment.
        var tags = new List<Dictionary<string, string>>
        {
            new() { ["key"] = EcsOwnership.ManagedByTag, ["value"] = EcsOwnership.ManagedByValue }
        };
        if (!string.IsNullOrWhiteSpace(ecsConfig.DeployifyEnvironment))
        {
            tags.Add(new() { ["key"] = EcsOwnership.EnvironmentTag, ["value"] = ecsConfig.DeployifyEnvironment });
        }

        taskDef["tags"] = tags;
        return taskDef;
    }
}
