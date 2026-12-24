using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public class QuickRepliesTests
{
    [Fact]
    public void List_ReadsBackTheSame()
    {
        string[] replies = ["Thanks!", "الان سرم شلوغه، بعداً جواب می‌دم.", "👍 OK", "Ali\n\n12 Main St", @"C:\new\\n", "ends with \\", "\\\nb"];

        Assert.Equal(replies, QuickReplies.Parse(QuickReplies.Serialize(replies)));
    }

    [Fact]
    public void EmptyList_StaysEmpty() => Assert.Empty(QuickReplies.Parse(QuickReplies.Serialize([])));

    [Fact]
    public void Parse_DropsBlanksAndRepeats() =>
        Assert.Equal(["a", "b"], QuickReplies.Parse(" a \r\n\n  \r\nb\na"));

    [Fact]
    public void ReplyWithLineBreaks_StaysOneReply() =>
        Assert.Equal(["one\n two"], QuickReplies.Parse(QuickReplies.Serialize([" one\r\n two "])));

    [Fact]
    public void Parse_StopsAtTheLimit() =>
        Assert.Equal(QuickReplies.MaxCount, QuickReplies.Parse(string.Join('\n', Enumerable.Range(0, 100))).Length);

    [Fact]
    public void LongReply_IsCutBeforeAnEmoji()
    {
        var kept = new string('a', QuickReplies.MaxLength - 1);

        Assert.Equal(kept, QuickReplies.Normalize(kept + "😀"));
    }

    [Theory]
    [InlineData(null, "OK")]
    [InlineData("  ", "OK")]
    [InlineData("Hi, ", "Hi, OK")]
    public void AddTo_KeepsWhatWasTyped(string? draft, string expected) => Assert.Equal(expected, QuickReplies.AddTo(draft, "OK"));
}
