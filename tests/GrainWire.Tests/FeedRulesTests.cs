using FeedSample.Server.Feeds;

namespace GrainWire.Tests;

/// <summary>The feed sample's rules for names, mentions and text, which the room and the endpoint share.</summary>
public sealed class FeedRulesTests
{
    [Theory]
    [InlineData("bob", true)]
    [InlineData("guest-a1b2", true)]
    [InlineData("a.b_c-d", true)]
    [InlineData("abcdefghijklmnopqrstuvwx", true)]
    [InlineData("ab", false)]
    [InlineData("abcdefghijklmnopqrstuvwxy", false)]
    [InlineData("Bob", false)]
    [InlineData("bob.", false)]
    [InlineData("-bob", false)]
    [InlineData("bo b", false)]
    [InlineData("$server", false)]
    [InlineData(null, false)]
    public void A_name_is_3_to_24_lowercase_name_characters_that_start_and_end_with_a_letter_or_digit(string? name, bool valid) =>
        Assert.Equal(valid, FeedRules.IsValidName(name));

    [Theory]
    [InlineData("hi @bob", "bob")]
    [InlineData("@bob, @carol and @dave.", "bob,carol,dave")]
    [InlineData("thanks @Bob!", "bob")]
    [InlineData("(@bob)", "bob")]
    [InlineData("mail me@example.com", "")]
    [InlineData("@bob@carol", "bob")]
    [InlineData("@ab @abcdefghijklmnopqrstuvwxy", "")]
    [InlineData("@bob @bob @BOB", "bob")]
    [InlineData("@alice @bob", "bob")]
    [InlineData("@", "")]
    [InlineData("@@bob", "bob")]
    [InlineData("@bob-- @carol__ @dave..x", "bob,carol,dave..x")]
    [InlineData("@a1 @b2 @c3x @d4x @e5x @f6x @g7x @h8x", "c3x,d4x,e5x,f6x,g7x")]
    public void Mentions_are_the_valid_names_after_an_at_sign_once_each_without_the_author_and_at_most_five(string text, string expected) =>
        Assert.Equal(expected, string.Join(',', FeedRules.Mentions(text, "alice")));

    [Fact]
    public void Mentions_of_a_long_text_stop_at_five_names() =>
        Assert.Equal(FeedRules.MaxMentions, FeedRules.Mentions(string.Join(' ', Enumerable.Range(100, 200).Select(i => $"@n{i}")), "alice").Count);

    [Theory]
    [InlineData("  hello  ", "hello")]
    [InlineData("two\nlines\r\nand\ta tab", "two\nlines\r\nand\ta tab")]
    [InlineData("pair 😀", "pair 😀")]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    [InlineData("nul \0", null)]
    [InlineData("escape \u001b[31m", null)]
    [InlineData("next \u0085 line", null)]
    public void Text_is_trimmed_and_refused_when_empty_or_when_it_holds_a_control_character(string? text, string? expected) =>
        Assert.Equal(expected, FeedRules.CleanText(text));

    [Theory]
    [InlineData("lone {0}", 0xD83D, 0)]
    [InlineData("lone {0} low", 0xDE00, 0)]
    [InlineData("reversed {0}", 0xDE00, 0xD83D)]
    [InlineData("{0} first", 0xD83D, 0)]
    public void Text_with_half_of_a_surrogate_pair_is_refused(string text, int first, int second)
    {
        // A lone surrogate does not survive an attribute's metadata, so the test data gives the code units.
        string halves = second == 0 ? $"{(char)first}" : $"{(char)first}{(char)second}";
        Assert.Null(FeedRules.CleanText(text.Replace("{0}", halves, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("   ", "")]
    [InlineData(" Freeze ", "Freeze")]
    [InlineData("two\nlines", null)]
    [InlineData("tab\there", null)]
    public void A_topic_is_one_line_and_an_empty_one_clears_it(string? topic, string? expected) =>
        Assert.Equal(expected, FeedRules.CleanTopic(topic));

    [Fact]
    public void A_topic_is_at_most_120_characters_and_a_title_at_most_60()
    {
        Assert.NotNull(FeedRules.CleanTopic(new string('t', 120)));
        Assert.Null(FeedRules.CleanTopic(new string('t', 121)));
        Assert.NotNull(FeedRules.CleanTitle(new string('t', 60)));
        Assert.Null(FeedRules.CleanTitle(new string('t', 61)));
    }
}
