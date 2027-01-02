using System;

namespace Deployify.Core.Models;

/// <summary>
/// A target needs the environment's name for what it creates, and <see cref="EnvironmentConfig.Name"/>
/// isn't set: the target runs as a plugin of a Deployify from before plugin protocol 1.2, which
/// doesn't send it. Falling back to a fixed name would make every environment share it, so that
/// they deploy over each other and destroying one destroys the others.
/// </summary>
public sealed class MissingEnvironmentNameException(string setting) : InvalidOperationException(
    "This Deployify doesn't tell its plugins the environment's name, so the plugin can't tell this environment's " +
    $"resources from another's. Update Deployify, or set TargetConfig.{setting} to a name of its own in every environment.");
