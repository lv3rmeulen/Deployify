using Deployify.Plugin.Sdk;
using Deployify.Target.Radius;

return await DeployifyPlugin.RunAsync(plugin => plugin
    .Named("radius")
    .AddTarget<RadiusDeploymentTarget>(RadiusDeploymentTarget.Id, "Radius", target =>
    {
        target.ConfigKey = RadiusTargetConfig.Key;
        target.WithConfigSchema<RadiusTargetConfig>();
    }));
