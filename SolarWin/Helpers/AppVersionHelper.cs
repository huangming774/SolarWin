using System.Reflection;
using Windows.ApplicationModel;

namespace SolarWin.Helpers;

/// <summary>Parsed semantic/dotted version for comparing app version against GitHub release tags.</summary>
public readonly record struct ParsedAppVersion(
    int Major,
    int Minor,
    int Patch,
    int Revision,
    string? Prerelease) : IComparable<ParsedAppVersion>
{
    public bool IsPrerelease => !string.IsNullOrWhiteSpace(Prerelease);

    public int CompareTo(ParsedAppVersion other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;
        cmp = Revision.CompareTo(other.Revision);
        if (cmp != 0) return cmp;

        // Stable release > prerelease with the same numeric version.
        if (!IsPrerelease && other.IsPrerelease) return 1;
        if (IsPrerelease && !other.IsPrerelease) return -1;
        if (!IsPrerelease && !other.IsPrerelease) return 0;

        return ComparePrerelease(Prerelease!, other.Prerelease!);
    }

    private static int ComparePrerelease(string left, string right)
    {
        var leftParts = left.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var rightParts = right.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var len = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < len; i++)
        {
            var lNum = int.TryParse(leftParts[i], out var lv);
            var rNum = int.TryParse(rightParts[i], out var rv);
            if (lNum && rNum)
            {
                var c = lv.CompareTo(rv);
                if (c != 0) return c;
            }
            else if (lNum != rNum)
            {
                // SemVer: numeric identifiers have lower precedence than non-numeric.
                return lNum ? -1 : 1;
            }
            else
            {
                var c = string.Compare(leftParts[i], rightParts[i], StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }
}

public static class AppVersionHelper
{
    /// <summary>Resolves the running SolarWin version (e.g. "2.0.10").</summary>
    public static string ResolveCurrentVersion()
    {
        try
        {
            var info = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plus = info.IndexOf('+');
                return plus > 0 ? info[..plus] : info;
            }
        }
        catch
        {
            // fall through
        }

        try
        {
            var v = Package.Current.Id.Version;
            return v.Revision == 0
                ? $"{v.Major}.{v.Minor}.{v.Build}"
                : $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        }
        catch
        {
            var av = Assembly.GetExecutingAssembly().GetName().Version;
            if (av is null)
            {
                return "2.0.10";
            }

            return av.Revision == 0
                ? $"{av.Major}.{av.Minor}.{av.Build}"
                : av.ToString();
        }
    }

    public static bool TryParse(string? raw, out ParsedAppVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
        {
            text = text[1..].Trim();
        }

        // Strip build metadata (+commit)
        var plusIndex = text.IndexOf('+');
        if (plusIndex >= 0)
        {
            text = text[..plusIndex];
        }

        string? prerelease = null;
        var dashIndex = text.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = text[(dashIndex + 1)..].Trim();
            text = text[..dashIndex];
        }

        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 4)
        {
            return false;
        }

        var nums = new int[4];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out var value) || value < 0)
            {
                return false;
            }

            nums[i] = value;
        }

        version = new ParsedAppVersion(nums[0], nums[1], nums[2], nums[3], string.IsNullOrWhiteSpace(prerelease) ? null : prerelease);
        return true;
    }

    /// <summary>Returns true if <paramref name="candidateRaw"/> is strictly newer than <paramref name="currentRaw"/>.</summary>
    public static bool IsNewerVersion(string? currentRaw, string? candidateRaw)
    {
        if (!TryParse(currentRaw, out var current) || !TryParse(candidateRaw, out var candidate))
        {
            return false;
        }

        return candidate.CompareTo(current) > 0;
    }

    public static string NormalizeTagDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V') ? "v" + trimmed[1..] : "v" + trimmed;
    }
}
