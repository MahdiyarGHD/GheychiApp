using Gheychi.Core.Navigation;
using Xunit;

namespace Gheychi.Core.Tests;

public sealed class LatestNavigationRequestTests
{
    [Fact]
    public void NewRequestInvalidatesEarlierLookup()
    {
        var requests = new LatestNavigationRequest();
        var first = requests.Begin();
        Assert.True(requests.IsCurrent(first));

        var second = requests.Begin();
        Assert.False(requests.IsCurrent(first));
        Assert.True(requests.IsCurrent(second));
    }

    [Fact]
    public void EarlierCompletionCannotBecomeCurrentAgain()
    {
        var requests = new LatestNavigationRequest();
        var first = requests.Begin();
        var second = requests.Begin();
        var third = requests.Begin();

        Assert.False(requests.IsCurrent(second));
        Assert.False(requests.IsCurrent(first));
        Assert.True(requests.IsCurrent(third));
    }
}
