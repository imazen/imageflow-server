using Microsoft.Extensions.Primitives;

namespace Imazen.Routing.Promises.Pipelines;

/// <summary>
/// Targeted managed-side guard for RIAPI command strings before passing them to native
/// imageflow_riapi. Only restricts the small set of RIAPI parameters parsed as comma-separated
/// lists (e.g. crop, c, s.roundcorners, c.gravity, anchor) and preset/watermark lists, plus
/// basic URI validity. Does NOT impose a total URL length cap so legitimate long URLs with
/// referrers, UTM parameters, or tokens continue to work.
/// </summary>
internal static class RiapiInputValidator
{
    private const int MaxListKeyCommas = 16;
    private const int MaxListKeyValueLength = 512;
    private const int MaxNamedListCommas = 32;

    private static readonly HashSet<string> RiapiListKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "c",
        "crop",
        "s.roundcorners",
        "s.roundcorners.",
        "c.gravity",
        "anchor",
    };

    private static readonly HashSet<string> NamedListKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "preset",
        "watermark",
    };

    public static bool TryValidateCommandQuery(
        IDictionary<string, StringValues>? commandDict,
        string? commandString,
        out string? errorMessage)
    {
        if (commandDict != null)
        {
            foreach (var pair in commandDict)
            {
                var key = pair.Key;
                if (string.IsNullOrEmpty(key)) continue;

                if (RiapiListKeys.Contains(key))
                {
                    foreach (var value in pair.Value)
                    {
                        if (string.IsNullOrEmpty(value)) continue;
                        if (value.Length > MaxListKeyValueLength)
                        {
                            errorMessage = $"Image command parameter '{key}' exceeds maximum allowed length ({MaxListKeyValueLength}).";
                            return false;
                        }
                        if (CountCommas(value) > MaxListKeyCommas)
                        {
                            errorMessage = $"Image command parameter '{key}' contains too many comma-separated entries.";
                            return false;
                        }
                    }
                }
                else if (NamedListKeys.Contains(key))
                {
                    foreach (var value in pair.Value)
                    {
                        if (string.IsNullOrEmpty(value)) continue;
                        if (CountCommas(value) > MaxNamedListCommas)
                        {
                            errorMessage = $"Image command parameter '{key}' contains too many comma-separated entries.";
                            return false;
                        }
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(commandString))
        {
            var trimmed = commandString.TrimStart('?');
            if (!Uri.TryCreate("https://fakeurl/img.jpg?" + trimmed, UriKind.Absolute, out _))
            {
                errorMessage = "The image command string is not a valid URI query.";
                return false;
            }
        }

        errorMessage = null;
        return true;
    }

    private static int CountCommas(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == ',') count++;
        }
        return count;
    }
}
