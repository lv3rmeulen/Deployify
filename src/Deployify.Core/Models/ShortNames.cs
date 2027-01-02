using System;
using System.Security.Cryptography;
using System.Text;

namespace Deployify.Core.Models;

/// <summary>Makes a name fit a platform's length limit without two long names becoming the same one.</summary>
public static class ShortNames
{
    private const int HashLength = 6;

    /// <summary>
    /// <paramref name="name"/>, or when it is longer than <paramref name="maxLength"/> its start, a '-' and a short
    /// hash of the whole name.
    /// </summary>
    public static string Fit(string name, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, HashLength + 2);
        if (name.Length <= maxLength)
        {
            return name;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..HashLength];
        return $"{name[..(maxLength - HashLength - 1)].TrimEnd('-')}-{hash}";
    }
}
