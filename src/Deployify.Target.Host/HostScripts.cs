using System;
using System.IO;

namespace Deployify.Target.Host;

internal static class HostScripts
{
    public static string Load(string resourceName)
    {
        using var stream = typeof(HostScripts).Assembly.GetManifestResourceStream(resourceName)
                           ?? throw new InvalidOperationException($"{resourceName} is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
