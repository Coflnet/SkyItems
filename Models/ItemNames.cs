using System;
using System.Linq;
using System.Linq.Expressions;
using System.Text.RegularExpressions;

namespace Coflnet.Sky.Items.Models;

/// <summary>
/// Single source of truth for which item names may be stored and served. Names end up in HTML on
/// the frontend, so anything that could break out of markup or a script string is rejected.
/// </summary>
public static class ItemNames
{
    /// <summary>
    /// Matches the varchar(150) Modifiers.Value column, which holds the full item names.
    /// </summary>
    public const int MaxLength = 150;

    /// <summary>
    /// Length of the varchar(80) Items.Name column.
    /// </summary>
    public const int NameColumnLength = 80;

    public const string UpcomingSale = "UPCOMING SALE";
    internal const string MinecraftColorCode = "§[0-9a-fklmnor]";
    private const string ColorCodes = "(?:" + MinecraftColorCode + ")*";
    private const string NamePadding = @"(?:\s|" + MinecraftColorCode + ")*";

    // Both database providers can match the same menu labels and decoder sentinels as the write path.
    // A label may end in "!" ("FIRE SALE!" is the heading of the fire sale menu).
    internal static readonly string PlaceholderNamePattern = "(?i)^" + NamePadding + "(?:!|(?:"
        + string.Join("|", new[] { UpcomingSale, "EXCLUSIVE ITEM", "Fire Sale" }.Select(label => string.Join(ColorCodes, label.AsEnumerable())))
        + ")(?:" + NamePadding + "!)?" + NamePadding + "$)";

    private static readonly Regex ColorCodeRegex = new(MinecraftColorCode, RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The name without Minecraft color codes and surrounding whitespace, null stays null.</summary>
    internal static string RemoveColorCodes(string name) =>
        name == null ? null : ColorCodeRegex.Replace(name, "").Trim();

    internal static string RemovePetLevel(string name) =>
        name == null ? null : Regex.Replace(name, @"\[Lvl \d{1,3}\] ", "").Trim();

    private static readonly char[] ForbiddenChars = ['<', '>', '`', '\\'];

    /// <summary>
    /// False for null/whitespace, menu placeholders, decoder sentinels, names over <see cref="MaxLength"/>, control characters
    /// (including newlines) and any of &lt; &gt; ` \. Apostrophes, ampersands and unicode
    /// symbols like ✪ are fine.
    /// </summary>
    public static bool IsSafeItemName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxLength)
            return false;
        return !Regex.IsMatch(name, PlaceholderNamePattern)
            && !name.Any(c => char.IsControl(c) || ForbiddenChars.Contains(c));
    }

    /// <summary>
    /// Safe and short enough to be stored in the Items.Name column. Use where Items.Name is written
    /// from untrusted input.
    /// </summary>
    public static bool IsSafeItemColumnName(string name) =>
        IsSafeItemName(name) && name.Length <= NameColumnLength;

    /// <summary>The name if safe, otherwise null.</summary>
    public static string SafeNameOrNull(string name) => IsSafeItemName(name) ? name : null;

    /// <summary>The name if safe, otherwise <paramref name="fallback"/> (usually the tag).</summary>
    public static string SafeNameOr(string name, string fallback) => IsSafeItemName(name) ? name : fallback;

    /// <summary>
    /// Database-translatable approximation of <see cref="IsSafeItemName"/> for modifier values
    /// (no control character check, callers still run <see cref="IsSafeItemName"/> on the result).
    /// </summary>
    public static readonly Expression<Func<Modifiers, bool>> ModifierValueLooksSafe = m =>
        m.Value != null && m.Value.Length <= MaxLength
        && !Regex.IsMatch(m.Value, PlaceholderNamePattern)
        && !m.Value.Contains("<") && !m.Value.Contains(">")
        && !m.Value.Contains("`") && !m.Value.Contains("\\");

    /// <summary>
    /// Matches a missing name or the literal uppercase tag. Case matters because names such as
    /// "Hyperion" would otherwise be replaced by names from reforged auctions.
    /// </summary>
    internal static bool LooksLikeTag(string name, string tag)
    {
        if (string.IsNullOrWhiteSpace(name))
            return true;
        if (string.IsNullOrEmpty(tag))
            return false;
        return string.Equals(name.Trim().Replace(' ', '_'), tag.Trim(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Decides whether a newly seen (already cleaned) name should be stored: only in place of a
    /// missing name, the fire-sale menu label, or a tag placeholder, and never a "name" that is itself just the raw
    /// tag ("FACTION_RABBIT_MOCKTAIL", "Faction_Rabbit_Mocktail"). A capitalised name without
    /// underscores is accepted even if it equals the tag once case is ignored ("Hyperion").
    /// </summary>
    internal static bool ShouldReplaceName(string currentName, string tag, string sanitizedNewName)
    {
        if (!IsSafeItemColumnName(sanitizedNewName) || IsRawTag(sanitizedNewName, tag))
            return false;
        return LooksLikeTag(currentName, tag) || Regex.IsMatch(currentName, PlaceholderNamePattern);
    }

    private static bool IsRawTag(string newName, string tag)
    {
        if (!string.Equals(newName, tag, StringComparison.OrdinalIgnoreCase))
            return false;
        return newName.Contains('_') || !newName.Any(char.IsLower) || !newName.Any(char.IsUpper);
    }
}
