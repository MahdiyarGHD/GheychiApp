using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public class PlaceRequestTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(300_000, true)]
    [InlineData(300_001, false)]
    [InlineData(-1, false)]
    public void A_text_is_the_answer_for_five_minutes(long msLater, bool expected) =>
        Assert.Equal(expected, PlaceRequest.IsAnswered(1_000_000, 1_000_000 + msLater));

    [Theory]
    [InlineData("Azadi Tower\nhttps://maps.app.goo.gl/AbC123", true)]
    [InlineData("https://neshan.org/maps/@35.69,51.33,15z", true)]
    [InlineData("geo:35.6997,51.3380", true)]
    [InlineData("geo:0,0?q=Azadi", true)]
    [InlineData("I am at 35.689200, 51.389000", true)]
    [InlineData("35.6892\u00B0 N, 51.3890\u00B0 E", true)]
    [InlineData("\u06F3\u06F5\u066B\u06F6\u06F8\u06F9\u06F2\u060C \u06F5\u06F1\u066B\u06F3\u06F8\u06F9\u06F0", true)]
    [InlineData("-33.86882 151.20930", true)]
    [InlineData("Milk, eggs and bread", false)]
    [InlineData("12.500, 13.750", false)]
    [InlineData("Call 09120000001 at 18:30", false)]
    [InlineData("geography: chapter 3", false)]
    [InlineData("", false)]
    public void Only_a_link_or_coordinates_can_be_a_place(string text, bool expected) =>
        Assert.Equal(expected, PlaceRequest.IsPlace(text));
}
