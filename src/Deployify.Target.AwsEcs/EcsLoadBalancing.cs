using System;
using System.Collections.Generic;
using System.Linq;

namespace Deployify.Target.AwsEcs;

/// <summary>A service's place in an existing load balancer: the target group ECS registers its tasks in, on this container port.</summary>
public sealed record EcsLoadBalancer(string TargetGroupArn, string ContainerName, int ContainerPort)
{
    /// <summary>The <c>--load-balancers</c> shorthand.</summary>
    public string Shorthand => $"targetGroupArn={TargetGroupArn},containerName={ContainerName},containerPort={ContainerPort}";
}

/// <summary>Which services go behind which of the user's target groups (<c>ecs.targetGroups</c>, <c>ecs.targetGroupArn</c>).</summary>
public static class EcsLoadBalancing
{
    /// <summary>
    /// The target group of each service that has one. Throws when <c>targetGroups</c> names a service without an HTTP
    /// endpoint; reports through <paramref name="warn"/> what can't work without stopping the deploy.
    /// </summary>
    public static IReadOnlyDictionary<string, EcsLoadBalancer> Resolve(
        IReadOnlyList<EcsService> services, EcsTargetConfig cfg, Action<string> warn)
    {
        var result = new Dictionary<string, EcsLoadBalancer>(StringComparer.Ordinal);
        foreach (var (name, arn) in cfg.TargetGroups ?? [])
        {
            if (services.FirstOrDefault(s => s.Name == name) is not { } svc)
            {
                warn($"ecs.targetGroups names {name}, which isn't a service of this app.");
                continue;
            }

            var port = Port(svc) ?? throw new InvalidOperationException(
                $"ecs.targetGroups gives {name} a target group, but it has no HTTP endpoint for the load balancer to send traffic to.");
            result[name] = new EcsLoadBalancer(arn, name, port);
        }

        if (!string.IsNullOrWhiteSpace(cfg.TargetGroupArn))
        {
            var external = services.Where(s => IsExternal(s) && !result.ContainsKey(s.Name)).ToList();
            if (external.Count == 1)
            {
                result[external[0].Name] = new EcsLoadBalancer(cfg.TargetGroupArn, external[0].Name, Port(external[0])!.Value);
            }
            else if (external.Count > 1)
            {
                warn($"ecs.targetGroupArn is one target group, but {string.Join(", ", external.Select(s => s.Name))} have external " +
                     "HTTP endpoints, and a target group serves one service. Give each its own in ecs.targetGroups; none is attached now.");
            }
            else if (result.Count == 0)
            {
                warn("ecs.targetGroupArn is set, but no service has an external HTTP endpoint (WithExternalHttpEndpoints). " +
                     "Name the service in ecs.targetGroups instead; the target group isn't used now.");
            }
        }

        foreach (var svc in services.Where(s => IsExternal(s) && !result.ContainsKey(s.Name)))
        {
            warn($"{svc.Name} has an external HTTP endpoint, but no target group: it can only be reached inside the VPC, " +
                 "or at its tasks' public IPs. Create a load balancer and target group, and name it in ecs.targetGroups.");
        }

        if (cfg.CreateLoadBalancer)
        {
            warn("ecs.createLoadBalancer isn't supported: Deployify doesn't create load balancers. Create one with a target group " +
                 "(target type ip) per service, and name them in ecs.targetGroups.");
        }

        return result;
    }

    private static bool IsExternal(EcsService svc) => svc.PortMappings.Any(p => p.IsHttp && p.IsExternal);

    /// <summary>The port of the service's external HTTP endpoint, or else its first HTTP endpoint.</summary>
    private static int? Port(EcsService svc)
        => (svc.PortMappings.FirstOrDefault(p => p.IsHttp && p.IsExternal) ?? svc.PortMappings.FirstOrDefault(p => p.IsHttp))?.ContainerPort;
}
