using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Deployify.Core.Services;

/// <summary>
/// What a fingerprint holds of secret values: a slow, salted digest (PBKDF2-SHA256), never the
/// values or a fast hash of them. Fingerprints end up where more people can read them than the
/// secrets themselves (markers on a server, release names, plans), and a fast hash there would let
/// anyone test guesses for a weak secret offline. The digest is the same on every machine for the
/// same values and salt, so a CI runner and a laptop still agree on what is deployed.
/// </summary>
public static class SecretDigest
{
    /// <summary>PBKDF2 rounds: OWASP's recommendation for PBKDF2-HMAC-SHA256.</summary>
    public const int Iterations = 600_000;

    private static readonly ConcurrentDictionary<string, string> s_cache = new(StringComparer.Ordinal);

    /// <summary>
    /// The digest of <paramref name="secrets"/> (names and values, in name order), salted with
    /// <paramref name="salt"/>, which should name where they are used (environment and service)
    /// so a guess has to be tested against each service on its own. Empty when there are no secrets.
    /// </summary>
    public static string Of(IEnumerable<KeyValuePair<string, string>> secrets, string salt)
    {
        var text = string.Join('\n', secrets.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        if (text.Length == 0)
        {
            return "";
        }

        // Plan, diff and apply ask for the same digest several times in one run; only this
        // process's memory keeps the fast key.
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(salt + "\0" + text)));
        return s_cache.GetOrAdd(key, _ => Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes("deployify-fingerprint\0" + salt), Iterations, HashAlgorithmName.SHA256, 32)));
    }
}
