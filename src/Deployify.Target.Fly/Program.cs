using Deployify.Plugin.Sdk;
using Deployify.Target.Fly;

return await DeployifyPlugin.RunAsync(plugin => plugin
    .Named("fly")
    .AddTarget<FlyDeploymentTarget>(FlyDeploymentTarget.Id, "Fly.io", target =>
    {
        target.ConfigKey = FlyTargetConfig.Key;
        target.WithConfigSchema<FlyTargetConfig>();
    }));
