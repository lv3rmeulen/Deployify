using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Deployify.Core.Jobs;

/// <summary>
/// Checks a scheduled job's cron expression before anything is deployed: five fields (minute, hour, day of the
/// month, month, day of the week), each a <c>*</c>, a number or a range, with an optional step, or a list of those.
/// </summary>
public static class CronSchedule
{
    private static readonly (string Name, int Min, int Max)[] s_fields =
        [("minute", 0, 59), ("hour", 0, 23), ("day of the month", 1, 31), ("month", 1, 12), ("day of the week", 0, 6)];

    private static readonly string[] s_months = ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"];
    private static readonly string[] s_days = ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"];

    /// <summary>What is wrong with the expression, or null.</summary>
    public static string? Problem(string expression)
    {
        var fields = expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != s_fields.Length)
        {
            return $"it has {fields.Length} field(s), and a schedule has five: minute, hour, day of the month, month and day of the week";
        }

        for (var i = 0; i < fields.Length; i++)
        {
            var (name, min, max) = s_fields[i];
            var names = i switch { 3 => s_months, 4 => s_days, _ => [] };
            if (fields[i].Split(',').FirstOrDefault(part => !IsValid(part, min, max, names)) is { } wrong)
            {
                return $"'{wrong}' isn't a valid {name} ({min}-{max})";
            }
        }

        return null;
    }

    private static bool IsValid(string part, int min, int max, string[] names)
    {
        var step = part.Split('/');
        if (step.Length > 2 || (step.Length == 2 && !(Number(step[1], []) is >= 1)))
        {
            return false;
        }

        if (step[0] == "*")
        {
            return true;
        }

        var range = step[0].Split('-');
        if (range.Length > 2)
        {
            return false;
        }

        var ends = range.Select(r => Number(r, names) + (names.Length > 0 && !char.IsAsciiDigit(r.FirstOrDefault()) ? min : 0)).ToList();
        return ends.All(e => e >= min && e <= max) && (ends.Count == 1 || ends[0] <= ends[1]);
    }

    /// <summary>The number, or the position of a name such as <c>MON</c>.</summary>
    private static int? Number(string text, string[] names)
        => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number
            : Array.FindIndex(names, n => n.Equals(text, StringComparison.OrdinalIgnoreCase)) is >= 0 and var index ? index
            : null;
}
