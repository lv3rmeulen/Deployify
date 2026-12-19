using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Core.ResourceSources;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.Nomad;

/// <summary>
/// IDeploymentTarget implementation for HashiCorp Nomad.
/// Config is read from environmentConfig.TargetConfig["nomad"]. What it shares with the
/// Nomad + Consul target is in <see cref="NomadTargetBase{TJob, TConfig}"/>.
/// </summary>
public sealed class NomadDeploymentTarget(
    JobGenerator jobGenerator,
    IPublisher publisher,
    ILogger<NomadDeploymentTarget> logger,
    ILoggerFactory loggerFactory)
    : NomadTargetBase<NomadJob, NomadTargetConfig>(logger, publisher), IResourceSourceProvider
{
    public override DeploymentTargetType TargetType => DeploymentTargetType.Nomad;
    public override string DisplayName => "HashiCorp Nomad";

    protected override Task<IReadOnlyList<NomadJob>> GenerateJobsAsync(
        AspireManifest manifest, EnvironmentConfig config, NomadTargetConfig cfg, CancellationToken ct)
        => jobGenerator.GenerateAsync(manifest, config, ct);

    protected override Task<string> WriteJobAsync(
        NomadJob job, EnvironmentConfig config, NomadTargetConfig cfg, string outputDirectory, CancellationToken ct)
        => jobGenerator.WriteJobAsync(job, config, outputDirectory, ct);

    /// <summary>
    /// No canary or blue-green for a service with a volume (the new version would share its data) or
    /// on fixed host ports (the new version couldn't run on the same node as the old one).
    /// </summary>
    protected override string? StrategyUnsupportedReason(NomadJob job)
        => base.StrategyUnsupportedReason(job)
           ?? (job.Ports.Count > 0 && !job.DynamicPorts
               ? $"it takes fixed host ports ({string.Join(", ", job.Ports.Select(p => p.Static))}), so its new version " +
                 "can't run on the same node as the old one (a service with a Dapr sidecar, fixedPorts, registerServices: false or raw_exec)"
               : null);

    public override async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        var jobs = await jobGenerator.GenerateAsync(manifest, config, ct);
        return
        [
            .. jobs.Select(j => new ServiceExplanation
            {
                Name = j.Name,
                Image = j.Image,
                ImageTag = j.ImageTag ?? config.ImageTag,
                Count = j.Count,
                Env = ResolvedEnvironment.ForDisplay(j.Env.Concat(j.DiscoveredEnv).ToDictionary(), j.SecretEnv)
                    .ToDictionary(kv => kv.Key, kv => ServiceDiscovery.ForDisplay(kv.Value)),
                Ports = [.. j.Ports.Select(p => p.To.HasValue ? $"{p.Label}:{p.To}" : p.Label)],
                Dependencies = j.Dependencies,
                AdditionalInfo = new Dictionary<string, string> { ["namespace"] = cfg.Namespace, ["datacenters"] = string.Join(", ", cfg.Datacenters), ["mode"] = cfg.DeploymentMode.ToString(), ["volumes"] = DescribeVolumes(j.Volumes) }
            })
        ];
    }

    /// <summary>The environment's jobs and allocations, for <c>deployify dashboard</c>.</summary>
    public IResourceSource CreateResourceSource(EnvironmentConfig config, ResourceSourceOptions options, ILoggerFactory loggers)
    {
        var cfg = GetConfig(config);
        return new NomadResourceSource(BuildClient(cfg), cfg, options, loggers.CreateLogger<NomadResourceSource>());
    }

    protected override NomadTargetConfig GetConfig(EnvironmentConfig config)
    {
        if (config.TargetConfig.TryGetValue("nomad", out var raw) && raw is JsonElement el)
        {
            var cfg = el.Deserialize<NomadTargetConfig>(TargetConfigJsonOptions.Default) ?? new NomadTargetConfig();
            cfg.StateDirectory = config.StateDirectory;
            return cfg;
        }

        return new NomadTargetConfig { StateDirectory = config.StateDirectory };
    }

    protected override NomadClient BuildClient(NomadTargetConfig cfg)
    {
        var region = ApiConnection.NomadRegion(cfg.Region);
        var tls = ApiConnection.NomadTls(
            cfg.CaCert, cfg.CaPath, cfg.ClientCert, cfg.ClientKey, cfg.TlsServerName, cfg.TlsSkipVerify, cfg.StateDirectory);
        return new(cfg.EffectiveAddress, Secrets.Resolve(cfg.Token, "NOMAD_TOKEN"),
            loggerFactory.CreateLogger<NomadClient>(), cfg.Namespace,
            Secrets.Resolve(cfg.RegistryPassword, "DEPLOYIFY_REGISTRY_PASSWORD"), ApiConnection.Handler(tls, region), region);
    }
}
