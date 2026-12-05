using Deployify.Plugin.Sdk;
using Deployify.Target.Render;

return await DeployifyPlugin.RunAsync(plugin => plugin
    .Named("render")
    .AddTarget<RenderDeploymentTarget>(RenderDeploymentTarget.Id, "Render", target =>
    {
        target.ConfigKey = RenderTargetConfig.Key;
        target.WithConfigSchema<RenderTargetConfig>();
    }));
