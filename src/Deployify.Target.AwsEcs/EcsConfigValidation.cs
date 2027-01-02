using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Deployify.Target.AwsEcs;

/// <summary>Settings ECS would refuse on apply, found before anything reaches AWS (<c>deployify validate</c>).</summary>
public static class EcsConfigValidation
{
    /// <summary>The name <c>validate</c> reports these errors under.</summary>
    public const string ArtifactName = "targetConfig.ecs";

    /// <summary>Memory (MiB) Fargate accepts for each CPU value: from, to, step.</summary>
    private static readonly Dictionary<int, (int From, int To, int Step)> FargateMemory = new()
    {
        [256] = (512, 2048, 512), // 512, 1024 or 2048: 1536 isn't offered, see Offers
        [512] = (1024, 4096, 1024),
        [1024] = (2048, 8192, 1024),
        [2048] = (4096, 16384, 1024),
        [4096] = (8192, 30720, 1024),
        [8192] = (16384, 61440, 4096),
        [16384] = (32768, 122880, 8192)
    };

    /// <summary>What ECS would refuse in <paramref name="cfg"/>.</summary>
    public static IReadOnlyList<string> Errors(EcsTargetConfig cfg)
    {
        var errors = new List<string>();
        if (cfg.SubnetIds.Count == 0)
        {
            errors.Add("ecs.subnetIds is empty: tasks use awsvpc networking, which needs at least one subnet.");
        }

        if (cfg.LaunchType == EcsLaunchType.Ec2 && cfg.AssignPublicIp == true)
        {
            errors.Add("ecs.assignPublicIp can't be true with the Ec2 launch type: ECS only gives Fargate tasks a public IP.");
        }

        if (cfg.LaunchType == EcsLaunchType.Fargate)
        {
            if (!FargateMemory.TryGetValue(cfg.DefaultCpu, out var memory))
            {
                errors.Add($"ecs.defaultCpu is {cfg.DefaultCpu.ToString(CultureInfo.InvariantCulture)}, which Fargate doesn't offer. Use one of " +
                           string.Join(", ", FargateMemory.Keys.Select(k => k.ToString(CultureInfo.InvariantCulture))) + ".");
            }
            else if (!Offers(cfg.DefaultCpu, cfg.DefaultMemory, memory))
            {
                errors.Add($"ecs.defaultMemory is {cfg.DefaultMemory.ToString(CultureInfo.InvariantCulture)} MiB, which Fargate doesn't offer with " +
                           $"{cfg.DefaultCpu.ToString(CultureInfo.InvariantCulture)} CPU units: it takes " +
                           (cfg.DefaultCpu == 256
                               ? "512, 1024 or 2048 MiB."
                               : $"{memory.From.ToString(CultureInfo.InvariantCulture)} to {memory.To.ToString(CultureInfo.InvariantCulture)} MiB " +
                                 $"in steps of {memory.Step.ToString(CultureInfo.InvariantCulture)}."));
            }
        }

        return errors;
    }

    private static bool Offers(int cpu, int memory, (int From, int To, int Step) range)
        => memory >= range.From && memory <= range.To && (memory - range.From) % range.Step == 0 && !(cpu == 256 && memory == 1536);
}
