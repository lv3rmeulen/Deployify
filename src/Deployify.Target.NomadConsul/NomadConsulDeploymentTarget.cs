using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Deployify.Core.Expressions;
using Deployify.Core.Interfaces;
using Deployify.Core.Models;
using Deployify.Target.Nomad;
using Deployify.Target.Nomad.Api;
using Microsoft.Extensions.Logging;

namespace Deployify.Target.NomadConsul;

/// <summary>
/// Deployment target for Nomad jobs that use Consul Connect service mesh.
///
/// Each Aspire service is rendered as a Nomad job with:
///   - <c>network { mode = "bridge" }</c>
///   - A <c>service { connect { sidecar_service { upstreams { ... } } } }</c> block
///     that registers the service in the Consul catalog and wires upstream
///     dependencies through the Envoy sidecar proxy
///   - Upstream loopback ports injected as env vars so applications can
///     discover peers at <c>localhost:&lt;port&gt;</c>
///
/// Plan pings both Nomad and Consul to check connectivity.
/// Apply submits jobs to Nomad; Consul registration happens automatically
/// through Nomad's built-in Consul integration. What it shares with the Nomad target
/// (plan, apply, rollouts, run-once jobs, logs, prune) is in <see cref="NomadTargetBase{TJob, TConfig}"/>;
/// here are the job generator, the Consul health gate and what differs.
/// </summary>
public sealed class NomadConsulDeploymentTarget(
    IPublisher publisher,
    ILogger<NomadConsulDeploymentTarget> logger,
    ILoggerFactory loggerFactory) : NomadTargetBase<ConsulJob, NomadConsulTargetConfig>(logger, publisher)
{
    private readonly Lazy<ConsulJobGenerator> _generator = new(
        () => new ConsulJobGenerator(loggerFactory.CreateLogger<ConsulJobGenerator>()));

    private ConsulJobGenerator Generator => _generator.Value;

    public override DeploymentTargetType TargetType => DeploymentTargetType.NomadConsul;
    public override string DisplayName => "HashiCorp Nomad + Consul Connect";

    protected override Task<IReadOnlyList<ConsulJob>> GenerateJobsAsync(
        AspireManifest manifest, EnvironmentConfig config, NomadConsulTargetConfig cfg, CancellationToken ct)
        => Generator.GenerateAsync(manifest, config, cfg, ct);

    protected override Task<string> WriteJobAsync(
        ConsulJob job, EnvironmentConfig config, NomadConsulTargetConfig cfg, string outputDirectory, CancellationToken ct)
        => Generator.WriteJobAsync(job, config, cfg, outputDirectory, ct);

    protected override void OnSubmitted(ConsulJob job, string evalId)
        => logger.LogInformation("Submitted Consul Connect job '{Name}', evalId={EvalId}", job.Name, evalId);

    // ── Ping ─────────────────────────────────────────────────────────────────

    public override async Task<(bool Ok, string? Error)> PingAsync(
        EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);

        // Check Nomad
        using var nomadClient = BuildClient(cfg);
        if (!await nomadClient.PingAsync(ct))
        {
            return (false, $"Cannot reach Nomad at {cfg.EffectiveNomadAddress}.");
        }

        // Check Consul
        using var consulClient = BuildConsulClient(cfg);
        if (!await consulClient.PingAsync(ct))
        {
            return (false, $"Cannot reach Consul at {cfg.EffectiveConsulAddress}.");
        }

        return (true, null);
    }

    // ── Consul health gate ────────────────────────────────────────────────────

    /// <summary>
    /// Holds a version Nomad calls healthy until every one of its running allocations passes the
    /// service's Consul check, for both health-gated applies and canaries. Whether the service
    /// registers a check is read from the job itself, so the gate holds in any process, a later
    /// rollback included. When Consul turns the token down the version fails, with the reason;
    /// when Consul can't be reached the gate keeps waiting and says why.
    /// </summary>
    protected override async Task<HealthObservation> GateHealthAsync(
        NomadConsulTargetConfig cfg, NomadClient client, string job, string revision, HealthObservation nomad,
        CancellationToken ct)
    {
        if (nomad.State != HealthState.Healthy ||
            await client.GetJobJsonAsync(job, ct) is not { } jobJson ||
            !ConsulHealthGate.RegistersCheck(jobJson, job))
        {
            return nomad;
        }

        var allocations = ConsulHealthGate.RunningAllocations(
            await client.GetJobAllocationsJsonAsync(job, ct), NomadRollout.ParseVersion(revision));
        if (allocations.Count == 0)
        {
            return nomad;
        }

        IReadOnlyList<ConsulInstance> instances;
        try
        {
            using var consul = BuildConsulClient(cfg);
            instances = await consul.GetServiceInstancesAsync(job, cfg.ConsulNamespace, cfg.ConsulDatacenter, ct);
        }
        catch (System.Net.Http.HttpRequestException ex)
            when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Unauthorized)
        {
            return HealthObservation.Failed(
                $"Consul won't show the health of {job} ({ex.Message}); the Consul token needs service:read and node:read");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthObservation.Progressing($"{nomad.Detail}; can't read {job}'s health from Consul: {ex.Message}");
        }

        return ConsulHealthGate.Evaluate(nomad, allocations, instances, job);
    }

    // ── Lifecycle (destroy / prune) ───────────────────────────────────────────

    protected override IReadOnlyList<string> DescribeKept(NomadConsulTargetConfig cfg, DeleteOptions options)
        => [.. base.DescribeKept(cfg, options), "Consul itself (service registrations go away with the jobs; Deployify writes no intentions or config entries)"];

    // ── Explain ───────────────────────────────────────────────────────────────

    public override async Task<IReadOnlyList<ServiceExplanation>> ExplainAsync(
        AspireManifest manifest, EnvironmentConfig config, CancellationToken ct = default)
    {
        var cfg = GetConfig(config);
        return
        [
            .. (await Generator.GenerateAsync(manifest, config, cfg, ct)).Select(job => new ServiceExplanation
            {
                Name = job.Name,
                Image = job.Image,
                ImageTag = job.ImageTag,
                Count = job.Count,
                Env = ResolvedEnvironment.ForDisplay(job.Env, job.SecretEnv),
                Ports = [.. job.Ports.Select(p => $"{p.Label}:{p.ContainerPort}/{p.Protocol}")],
                Dependencies = job.Dependencies,
                AdditionalInfo = new Dictionary<string, string>
                {
                    ["job"] = job.JobId,
                    ["nomadNamespace"] = cfg.NomadNamespace,
                    ["datacenters"] = string.Join(", ", cfg.Datacenters),
                    ["consulAddress"] = cfg.EffectiveConsulAddress,
                    ["networkMode"] = "bridge (Consul Connect)",
                    ["upstreams"] = job.Upstreams.Count == 0
                        ? "none"
                        : string.Join(", ", job.Upstreams.Select(u =>
                            $"{u.DestinationName}→localhost:{u.LocalBindPort}")),
                    ["ingressGateway"] = job.ExposeViaIngressGateway
                        ? cfg.IngressGatewayName
                        : "disabled",
                    ["volumes"] = DescribeVolumes(job.Volumes)
                }
            })
        ];
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private bool _warnedLegacyKeys;

    protected override NomadConsulTargetConfig GetConfig(EnvironmentConfig config)
    {
        if (config.TargetConfig.TryGetValue("nomadconsul", out var raw) && raw is JsonElement el)
        {
            var cfg = el.Deserialize<NomadConsulTargetConfig>(TargetConfigJsonOptions.Default) ?? new NomadConsulTargetConfig();
            cfg.StateDirectory = config.StateDirectory;
            if (cfg.LegacyKeys.Count > 0 && !_warnedLegacyKeys)
            {
                _warnedLegacyKeys = true;
                logger.LogWarning(
                    "The nomadconsul settings {Keys} are deprecated: move them into the nomad and consul blocks ({Replacements}).",
                    string.Join(", ", cfg.LegacyKeys.Select(k => k.Key)),
                    string.Join(", ", cfg.LegacyKeys.Select(k => k.Replacement)));
            }

            return cfg;
        }

        return new NomadConsulTargetConfig { StateDirectory = config.StateDirectory };
    }

    protected override NomadClient BuildClient(NomadConsulTargetConfig cfg)
    {
        var region = ApiConnection.NomadRegion(cfg.NomadRegion);
        var tls = ApiConnection.NomadTls(cfg.NomadCaCert, cfg.NomadCaPath, cfg.NomadClientCert, cfg.NomadClientKey,
            cfg.NomadTlsServerName, cfg.NomadTlsSkipVerify, cfg.StateDirectory);
        return new(cfg.EffectiveNomadAddress, Secrets.Resolve(cfg.NomadToken, "NOMAD_TOKEN"),
            loggerFactory.CreateLogger<NomadClient>(), cfg.NomadNamespace,
            Secrets.Resolve(cfg.RegistryPassword, "DEPLOYIFY_REGISTRY_PASSWORD"), ApiConnection.Handler(tls, region), region,
            new NomadJobNames(cfg.JobPrefix));
    }

    private ConsulClient BuildConsulClient(NomadConsulTargetConfig cfg)
    {
        var tls = ApiConnection.ConsulTls(cfg.ConsulCaCert, cfg.ConsulCaPath, cfg.ConsulClientCert, cfg.ConsulClientKey,
            cfg.ConsulTlsServerName, cfg.ConsulTlsSkipVerify, cfg.StateDirectory);
        return new(cfg.EffectiveConsulAddress, Secrets.Resolve(cfg.ConsulToken, "CONSUL_HTTP_TOKEN"), logger, ApiConnection.Handler(tls));
    }
}
