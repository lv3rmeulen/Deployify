using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Deployify.Core.Models;

/// <summary>
/// Reads the body of a resource in a Bicep file as Aspire writes them: objects, lists and literal values. It doesn't
/// evaluate Bicep. An expression becomes <see cref="Expression"/>, except a parameter that <c>parameters</c> has a text for.
/// </summary>
internal sealed class BicepReader
{
    /// <summary>What stands for a value that only Azure can work out.</summary>
    public const string Expression = "\0expression";

    private readonly string _text;
    private readonly IReadOnlyDictionary<string, string> _parameters;
    private int _at;

    private BicepReader(string text, int at, IReadOnlyDictionary<string, string> parameters) => (_text, _at, _parameters) = (text, at, parameters);

    /// <summary>
    /// The body of the first resource of <paramref name="type"/> (such as <c>Microsoft.App/containerApps</c>). Null when
    /// there is none; throws a <see cref="FormatException"/> when its body can't be read.
    /// </summary>
    public static JsonObject? Resource(string bicep, string type, IReadOnlyDictionary<string, string> parameters)
    {
        var text = bicep.ReplaceLineEndings("\n");
        var start = Regex.Match(text, $@"^resource\s+\w+\s+'{Regex.Escape(type)}@[^'\n]+'\s*=\s*", RegexOptions.Multiline);
        return start.Success ? new BicepReader(text, start.Index + start.Length, parameters).Object() : null;
    }

    /// <summary>Whether <paramref name="node"/> is or holds an <see cref="Expression"/>.</summary>
    public static bool HasExpression(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(p => p.Key == Expression || HasExpression(p.Value)),
        JsonArray a => a.Any(HasExpression),
        JsonValue v => v.TryGetValue<string>(out var text) && text == Expression,
        _ => false
    };

    private char Current => _at < _text.Length ? _text[_at] : '\0';

    private JsonObject Object()
    {
        Expect('{');
        var result = new JsonObject();
        while (!Ends('}'))
        {
            var key = Current == '\'' ? String() : Word();
            Spaces();
            Expect(':');
            Spaces();
            result[key] = Value();
        }

        return result;
    }

    private JsonArray Array()
    {
        Expect('[');
        var result = new JsonArray();
        while (!Ends(']'))
        {
            result.Add(Value());
        }

        return result;
    }

    /// <summary>A value with nothing behind it, or else an expression, which ends with its line.</summary>
    private JsonNode? Value()
    {
        var start = _at;
        JsonNode? value = null;
        try
        {
            value = Literal();
            Spaces();
            if (Current is '\n' or ',' or '}' or ']' or '\0' || Comment())
            {
                return value;
            }
        }
        catch (FormatException)
        {
            // An expression that starts like a literal.
        }

        _at = start;
        SkipExpression();
        return Expression;
    }

    private JsonNode? Literal()
    {
        switch (Current)
        {
            case '{':
                return Object();
            case '[':
                return Array();
            case '\'':
                return String();
            case '-' or (>= '0' and <= '9'):
                var number = While(c => char.IsAsciiDigit(c) || c is '-' or '.');
                return long.TryParse(number, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole) ? whole : throw Unreadable();
        }

        var word = Word();
        if (word == "json" && Current == '(')
        {
            // Bicep has no fractions: json('0.5').
            _at++;
            var text = String();
            Expect(')');
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction) ? fraction : throw Unreadable();
        }

        return word switch
        {
            "true" => true,
            "false" => false,
            "null" => null,
            _ when _parameters.TryGetValue(word, out var value) => value,
            _ => throw Unreadable()
        };
    }

    private string String()
    {
        if (string.CompareOrdinal(_text, _at, "'''", 0, 3) == 0)
        {
            var end = _text.IndexOf("'''", _at + 3, StringComparison.Ordinal);
            if (end < 0)
            {
                throw Unreadable();
            }

            var whole = _text[(_at + 3)..end];
            _at = end + 3;
            return whole.StartsWith('\n') ? whole[1..] : whole;
        }

        Expect('\'');
        var result = new StringBuilder();
        var interpolated = false;
        while (Current != '\'')
        {
            if (Current is '\0' or '\n')
            {
                throw Unreadable();
            }

            if (Current == '$' && _at + 1 < _text.Length && _text[_at + 1] == '{')
            {
                interpolated = true;
                _at++;
                SkipBrackets();
                continue;
            }

            if (Current != '\\')
            {
                result.Append(_text[_at++]);
                continue;
            }

            _at++;
            var escaped = Current;
            _at++;
            if (escaped == 'u')
            {
                Expect('{');
                result.Append(char.ConvertFromUtf32(int.Parse(While(char.IsAsciiHexDigit), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
                Expect('}');
            }
            else
            {
                result.Append(escaped switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => escaped });
            }
        }

        _at++;
        return interpolated ? Expression : result.ToString();
    }

    private void SkipExpression()
    {
        while (Current is not ('\0' or '\n' or ',' or '}' or ']'))
        {
            switch (Current)
            {
                case '\'':
                    String();
                    break;
                case '(' or '[' or '{':
                    SkipBrackets();
                    break;
                default:
                    _at++;
                    break;
            }
        }
    }

    private void SkipBrackets()
    {
        var depth = 0;
        do
        {
            switch (Current)
            {
                case '\0':
                    throw Unreadable();
                case '\'':
                    String();
                    continue;
                case '(' or '[' or '{':
                    depth++;
                    break;
                case ')' or ']' or '}':
                    depth--;
                    break;
            }

            _at++;
        }
        while (depth > 0);
    }

    /// <summary>Skips to the next item, or past <paramref name="close"/> when there is none.</summary>
    private bool Ends(char close)
    {
        while (Current is ' ' or '\t' or '\n' or ',' || Comment())
        {
            if (Comment())
            {
                While(c => c != '\n');
            }
            else
            {
                _at++;
            }
        }

        if (Current != close)
        {
            return Current == '\0' ? throw Unreadable() : false;
        }

        _at++;
        return true;
    }

    private bool Comment() => string.CompareOrdinal(_text, _at, "//", 0, 2) == 0;

    private void Spaces() => While(c => c is ' ' or '\t');

    private string Word() => While(c => char.IsAsciiLetterOrDigit(c) || c == '_') is { Length: > 0 } word ? word : throw Unreadable();

    private string While(Func<char, bool> matches)
    {
        var start = _at;
        while (_at < _text.Length && matches(_text[_at]))
        {
            _at++;
        }

        return _text[start.._at];
    }

    private void Expect(char c)
    {
        if (Current != c)
        {
            throw Unreadable();
        }

        _at++;
    }

    private FormatException Unreadable() => new($"Can't read the Bicep file at position {_at}.");
}
