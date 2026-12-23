namespace ChatSample.BlazorClient.Chat;

/// <summary>The colour of each user. The signed-in user is always green.</summary>
public static class Palette
{
    /// <summary>The colour of the signed-in user.</summary>
    public const string Mine = "#2bffa3";

    private static readonly string[] s_colours =
        ["#ffb347", "#6fb7ff", "#ff86c3", "#5fe6ff", "#ffe066", "#ff9078", "#b9f56a", "#c9d4ff"];

    /// <summary>The colour of a user, as <c>#rrggbb</c>.</summary>
    public static string For(string user, string? me) => user == me ? Mine : s_colours[Place(user)];

    /// <summary>
    /// The colours of the members of a chat. Two of them have the same one only when there are more members than
    /// colours: a member whose own colour is taken gets the next one that is free.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ForAll(IReadOnlyList<string> members, string? me)
    {
        Dictionary<string, string> colours = [];
        HashSet<int> taken = [];
        foreach (string member in members)
        {
            if (member == me)
            {
                colours[member] = Mine;
                continue;
            }

            int place = Place(member);
            for (int i = 0; i < s_colours.Length && taken.Contains(place); i++)
            {
                place = (place + 1) % s_colours.Length;
            }

            taken.Add(place);
            colours[member] = s_colours[place];
        }

        return colours;
    }

    private static int Place(string user)
    {
        // Not string.GetHashCode, which gives another number after each start.
        uint sum = 2166136261;
        foreach (char letter in user)
        {
            sum = (sum ^ letter) * 16777619;
        }

        return (int)((sum ^ (sum >> 15)) % (uint)s_colours.Length);
    }
}
