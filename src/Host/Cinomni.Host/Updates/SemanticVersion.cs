using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cinomni.Host.Updates;

/// <summary>
/// A version as Semantic Versioning 2.0 writes and orders it: <c>0.1.0-alpha.10</c> comes after
/// <c>0.1.0-alpha.9</c>, and <c>0.1.0</c> after <c>0.1.0-rc.1</c>. Build metadata (<c>+a1b2c3d</c>) is read
/// and dropped, because it says nothing about order.
/// </summary>
internal sealed partial class SemanticVersion : IComparable<SemanticVersion>
{
    /// <summary>Longer than any version this product writes, a stamped commit included.</summary>
    private const int MaxLength = 128;

    private readonly int[] _core;
    private readonly string[] _prerelease;

    private SemanticVersion(int[] core, string[] prerelease)
    {
        _core = core;
        _prerelease = prerelease;
    }

    public bool IsPrerelease => _prerelease.Length > 0;

    /// <summary>The first word of the prerelease part, <c>alpha</c> in <c>0.1.0-alpha.5</c>; null for a release.</summary>
    public string? PrereleaseLabel => _prerelease.Length > 0 ? _prerelease[0] : null;

    public static bool TryParse(string? text, [NotNullWhen(true)] out SemanticVersion? version)
    {
        version = null;
        if (text is null || text.Length > MaxLength || Format().Match(text) is not { Success: true } match)
        {
            return false;
        }

        var core = new int[3];
        for (var i = 0; i < core.Length; i++)
        {
            if (!int.TryParse(match.Groups[i + 1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out core[i]))
            {
                return false;
            }
        }

        var prerelease = match.Groups[4];
        version = new SemanticVersion(core, prerelease.Success ? prerelease.Value.Split('.') : []);
        return true;
    }

    /// <summary>Precedence, section 11 of the specification.</summary>
    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        for (var i = 0; i < _core.Length; i++)
        {
            if (_core[i] != other._core[i])
            {
                return _core[i].CompareTo(other._core[i]);
            }
        }

        // A release comes after every prerelease of the same version.
        if (IsPrerelease != other.IsPrerelease)
        {
            return IsPrerelease ? -1 : 1;
        }

        for (var i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            if (CompareIdentifiers(_prerelease[i], other._prerelease[i]) is var order and not 0)
            {
                return order;
            }
        }

        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    public override string ToString()
    {
        var core = string.Join('.', _core.Select(part => part.ToString(CultureInfo.InvariantCulture)));
        return IsPrerelease ? $"{core}-{string.Join('.', _prerelease)}" : core;
    }

    /// <summary>
    /// Numbers by value and before words; words by their characters. Neither has leading zeros, so the
    /// longer number is the larger one and no length can overflow.
    /// </summary>
    private static int CompareIdentifiers(string left, string right)
    {
        var leftIsNumber = left.All(char.IsAsciiDigit);
        if (leftIsNumber != right.All(char.IsAsciiDigit))
        {
            return leftIsNumber ? -1 : 1;
        }

        return leftIsNumber && left.Length != right.Length
            ? left.Length.CompareTo(right.Length)
            : string.CompareOrdinal(left, right);
    }

    // The expression the specification suggests, with ASCII digits only and an end that takes no line break.
    [GeneratedRegex(
        @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9][0-9]*|[0-9]*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+[0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Format();
}
