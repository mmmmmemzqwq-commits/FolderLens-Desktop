namespace FolderLens;

internal sealed class ReleaseSemanticVersion(string value, string[] core, string[] prerelease): IComparable<ReleaseSemanticVersion>
{
    internal string Value { get; } = value;
    private string[] Core { get; } = core;
    private string[] Prerelease { get; } = prerelease;

    internal static ReleaseSemanticVersion? Parse(string? value)
    {
        if (value is not { Length: > 0 and <= 128 }) return null;
        var metadata = value.Split('+', 2);
        var precedence = metadata[0].Split('-', 2);
        var core = precedence[0].Split('.');
        var pre = precedence.Length == 2 ? precedence[1].Split('.') : [];
        if (core.Length != 3 || !core.All(CanonicalDigits) ||
            !pre.All(part => Identifier(part) && (!Digits(part) || CanonicalDigits(part))) ||
            (metadata.Length == 2 && !metadata[1].Split('.').All(Identifier))) return null;
        return new(value, core, pre);
    }

    private static bool Digits(string part) => part.Length != 0 && part.All(char.IsAsciiDigit);
    private static bool CanonicalDigits(string part) => Digits(part) && (part.Length == 1 || part[0] != '0');
    private static bool Identifier(string part) => part.Length != 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    public int CompareTo(ReleaseSemanticVersion? other)
    {
        if (other is null) return 1;
        for (int i = 0; i < 3; i++)
        {
            int difference = CompareDigits(Core[i], other.Core[i]);
            if (difference != 0) return difference;
        }
        if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
            return other.Prerelease.Length.CompareTo(Prerelease.Length);
        for (int i = 0; i < Math.Min(Prerelease.Length, other.Prerelease.Length); i++)
        {
            string a = Prerelease[i], b = other.Prerelease[i];
            bool aDigits = Digits(a), bDigits = Digits(b);
            int difference = aDigits && bDigits ? CompareDigits(a, b) :
                aDigits != bDigits ? (aDigits ? -1 : 1) : string.CompareOrdinal(a, b);
            if (difference != 0) return difference;
        }
        return Prerelease.Length.CompareTo(other.Prerelease.Length);
    }

    private static int CompareDigits(string a, string b) => a.Length == b.Length
        ? string.CompareOrdinal(a, b) : a.Length.CompareTo(b.Length);
}
