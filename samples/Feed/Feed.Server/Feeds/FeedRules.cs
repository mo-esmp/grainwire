using System.Diagnostics.CodeAnalysis;

namespace FeedSample.Server.Feeds;

/// <summary>The feed sample's checks of names and text, kept in one place so the room and the endpoint agree.</summary>
public static class FeedRules
{
    /// <summary>The most people one notice tells privately. The rest of its <c>@names</c> are not told.</summary>
    public const int MaxMentions = 5;

    private const int MinNameLength = 3;
    private const int MaxNameLength = 24;
    private const int MaxTextLength = 1000;
    private const int MaxTopicLength = 120;
    private const int MaxTitleLength = 60;
    private const int MaxIdempotencyKeyLength = 64;

    /// <summary>
    /// True when <paramref name="name"/> can be a reader's or an author's name: 3 to 24 characters of a-z, 0-9,
    /// underscore, dot or hyphen, starting and ending with a letter or a digit. Lowercase only, so that a mention
    /// names exactly one player id.
    /// </summary>
    public static bool IsValidName([NotNullWhen(true)] string? name)
    {
        if (name is null || name.Length is < MinNameLength or > MaxNameLength)
        {
            return false;
        }

        if (!IsLetterOrDigit(name[0]) || !IsLetterOrDigit(name[^1]))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!IsNameChar(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Trims a notice. Returns null when it is empty, longer than 1,000 characters (UTF-16 code units), or holds a
    /// control character other than a line break or a tab, or half of a surrogate pair.
    /// </summary>
    public static string? CleanText(string? text) => Clean(text, MaxTextLength, multiline: true);

    /// <summary>
    /// Trims a topic. Returns an empty string for none (null, empty or white space), and null when it is longer than
    /// 120 characters or is not one line of text.
    /// </summary>
    public static string? CleanTopic(string? topic) =>
        string.IsNullOrWhiteSpace(topic) ? "" : Clean(topic, MaxTopicLength, multiline: false);

    /// <summary>
    /// Trims a feed's title. Returns an empty string for none (null, empty or white space), and null when it is
    /// longer than 60 characters or is not one line of text.
    /// </summary>
    public static string? CleanTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "" : Clean(title, MaxTitleLength, multiline: false);

    /// <summary>True for an <c>Idempotency-Key</c> of 1 to 64 visible ASCII characters.</summary>
    public static bool IsValidIdempotencyKey(string? key)
    {
        if (key is null || key.Length is 0 or > MaxIdempotencyKeyLength)
        {
            return false;
        }

        foreach (char c in key)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The names a notice mentions, in the order they first appear: each <c>@name</c> that is not part of a longer
    /// word (so not an e-mail address), with a dot or hyphen at its end left out as punctuation, lowercased, and kept
    /// only when it is a valid name. <paramref name="author"/> is left out, and so is every name after the first
    /// <see cref="MaxMentions"/>.
    /// </summary>
    public static List<string> Mentions(string text, string author)
    {
        List<string> names = [];
        int i = 0;
        while (i < text.Length && names.Count < MaxMentions)
        {
            int at = text.IndexOf('@', i);
            if (at < 0)
            {
                break;
            }

            int start = at + 1;
            int end = start;
            while (end < text.Length && IsNameChar(char.ToLowerInvariant(text[end])))
            {
                end++;
            }

            i = Math.Max(end, start);

            // "me@example.com" is no mention: the @ follows a character of a name.
            if (at > 0 && IsNameChar(char.ToLowerInvariant(text[at - 1])))
            {
                continue;
            }

            // A name that a sentence ends with: "thanks @bob." mentions bob.
            int last = end;
            while (last > start && !IsLetterOrDigit(char.ToLowerInvariant(text[last - 1])))
            {
                last--;
            }

            string name = text[start..last].ToLowerInvariant();
            if (IsValidName(name) && name != author && !names.Contains(name))
            {
                names.Add(name);
            }
        }

        return names;
    }

    private static string? Clean(string? text, int max, bool multiline)
    {
        string? trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > max)
        {
            return null;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (char.IsHighSurrogate(c) && i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]))
            {
                i++;
                continue;
            }

            if (char.IsSurrogate(c))
            {
                return null;
            }

            if (char.IsControl(c) && !(multiline && c is '\n' or '\r' or '\t'))
            {
                return null;
            }
        }

        return trimmed;
    }

    private static bool IsLetterOrDigit(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');

    private static bool IsNameChar(char c) => IsLetterOrDigit(c) || c is '_' or '.' or '-';
}
