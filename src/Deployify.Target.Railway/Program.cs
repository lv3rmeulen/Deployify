using Deployify.Plugin.Sdk;
using Deployify.Target.Railway;

return await DeployifyPlugin.RunAsync(plugin => plugin
    .Named("railway")
    .AddTarget<RailwayDeploymentTarget>(RailwayDeploymentTarget.Id, "Railway", target =>
    {
        target.ConfigKey = RailwayTargetConfig.Key;
        target.WithConfigSchema<RailwayTargetConfig>();
    }));
