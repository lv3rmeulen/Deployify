using System.Linq;
using System.Text;

namespace Deployify.Target.Radius;

/// <summary>Bicep syntax helpers: string literals, object keys and symbol names.</summary>
internal static class Bicep
{
    /// <summary>The API version of every Applications.Core resource Deployify writes.</summary>
    public const string ApiVersion = "2023-10-01-preview";

    /// <summary>A single-quoted Bicep string literal, with <c>\</c>, <c>'</c>, control characters and <c>${</c> escaped.</summary>
    public static string Str(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('\'');
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\'':
                    sb.Append("\\'");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                case '$' when i + 1 < value.Length && value[i + 1] == '{':
                    sb.Append("\\$");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        sb.Append('\'');
        return sb.ToString();
    }

    /// <summary>An object key: bare when it is an identifier, quoted otherwise.</summary>
    public static string Key(string key) => IsIdentifier(key) ? key : Str(key);

    /// <summary>True when <paramref name="text"/> can be written without quotes as an object key.</summary>
    public static bool IsIdentifier(string text)
        => text.Length > 0
           && (char.IsAsciiLetter(text[0]) || text[0] == '_')
           && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>A symbolic name for a resource: <c>{prefix}_{name}</c> with everything else turned into '_'.</summary>
    public static string Symbol(string prefix, string name)
        => prefix + "_" + new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
}
