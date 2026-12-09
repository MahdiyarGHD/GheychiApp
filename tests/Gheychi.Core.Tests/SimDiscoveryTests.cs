using Gheychi.Core.Services;
using Xunit;

namespace Gheychi.Core.Tests;

public class SimDiscoveryTests
{
    private const string Irancell = "Irancell";
    private const string Mci = "MCI";

    /// <param name="slotOf">Subscriptions in the phone and their 0-based slot; null when the phone cannot be asked.</param>
    /// <param name="carriers">Carrier of a subscription in the phone; any other id gets the default SIM's, as phones do.</param>
    private static SimFacts Facts(
        int phoneCount = 2,
        string[]? operators = null,
        int[]? history = null,
        int[]? defaults = null,
        Dictionary<int, int>? activeBySlot = null,
        Dictionary<int, int>? slotOf = null,
        Dictionary<int, string>? carriers = null,
        string? defaultCarrier = Irancell) =>
        new(
            phoneCount,
            operators ?? [],
            false,
            history ?? [],
            defaults ?? [],
            activeBySlot ?? [],
            id => slotOf is null ? null : slotOf.TryGetValue(id, out var s) ? s : -1,
            id => carriers != null && carriers.TryGetValue(id, out var c) ? c : defaultCarrier);

    private static (int Slot, int Sub, string Name)[] Sims(SimDiscoveryResult r) =>
        r.Sims.Select(s => (s.SlotIndex, s.SubId, s.DisplayName)).ToArray();

    [Fact]
    public void Android11_SamsungStoredId_IsNotASim()
    {
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, Mci],
            history: [1, 2, 3425235],
            activeBySlot: new() { [1] = 1, [2] = 2 },
            slotOf: new() { [1] = 0, [2] = 1 },
            carriers: new() { [1] = Irancell, [2] = Mci }));

        Assert.Equal([(1, 1, Irancell), (2, 2, Mci)], Sims(result));
        Assert.False(result.SlotBySub.ContainsKey(3425235));
    }

    [Fact]
    public void Android11_OneSimInDualPhone_ListsOne()
    {
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, ""],
            history: [1, 2],
            activeBySlot: new() { [1] = 1 },
            slotOf: new() { [1] = 0 }));

        Assert.Equal([(1, 1, Irancell)], Sims(result));
    }

    [Fact]
    public void Android11_SecondSlotSim_DoesNotBorrowSlotNumberAsId()
    {
        // Only slot 1 holds a SIM, and its id is 2: slot 2 must not appear as "sub 2" a second time.
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, ""],
            history: [1],
            activeBySlot: new() { [1] = 2 },
            slotOf: new() { [2] = 0 }));

        Assert.Equal([(1, 2, Irancell)], Sims(result));
    }

    [Theory]
    [InlineData(new int[0], new int[0])]
    [InlineData(new[] { 7 }, new[] { 7 })]
    public void BeforeAndroid11_SimThatSentNothing_IsFoundByAsking(int[] history, int[] defaults)
    {
        // Ids after SIM swaps, neither in recent messages nor the default for anything, and no operator names.
        var result = SimDiscovery.Discover(Facts(
            history: history,
            defaults: defaults,
            slotOf: new() { [7] = 0, [9] = 1 },
            carriers: new() { [7] = Irancell, [9] = Mci }));

        Assert.Equal([(1, 7, Irancell), (2, 9, Mci)], Sims(result));
        Assert.True(result.IsDualSim);
    }

    [Fact]
    public void BeforeAndroid11_RemovedSimsInHistory_AreDropped()
    {
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, Mci],
            history: [1, 2, 3],
            defaults: [3],
            slotOf: new() { [3] = 0, [4] = 1 },
            carriers: new() { [3] = Irancell, [4] = Mci }));

        Assert.Equal([(1, 3, Irancell), (2, 4, Mci)], Sims(result));
        Assert.Equal(new Dictionary<int, int> { [3] = 1, [4] = 2 }, result.SlotBySub);
    }

    [Fact]
    public void BeforeAndroid11_SingleSim_IsNotDual()
    {
        var result = SimDiscovery.Discover(Facts(
            phoneCount: 1,
            operators: [Irancell],
            history: [1],
            slotOf: new() { [1] = 0 }));

        Assert.Equal([(1, 1, Irancell)], Sims(result));
        Assert.False(result.IsDualSim);
    }

    [Fact]
    public void PhoneThatPlacesNothing_FallsBackToSlotNumbers()
    {
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, Mci],
            history: [1, 2],
            slotOf: new()));

        Assert.Equal([(1, 1, Irancell), (2, 2, Mci)], Sims(result));
    }

    [Fact]
    public void CannotAsk_KeepsHistoryIdsAsTheirOwnSlot()
    {
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, Mci],
            history: [1, 4],
            carriers: new() { [4] = Mci }));

        Assert.Equal([(1, 1, Irancell), (2, 2, Mci), (4, 4, Mci)], Sims(result));
    }

    [Fact]
    public void CannotAsk_EmptyOperatorSlot_IsNotNamedAfterDefaultSim()
    {
        var result = SimDiscovery.Discover(Facts(
            phoneCount: 1,
            operators: [Irancell, ""],
            history: [1]));

        Assert.Equal([(1, 1, Irancell)], Sims(result));
    }

    [Fact]
    public void CannotAsk_SamsungStoredIdAndUnusedPlaceholder_AreNotSims()
    {
        var result = SimDiscovery.Discover(Facts(
            phoneCount: 1,
            operators: [Irancell],
            history: [1, 3425235]));

        Assert.Equal([(1, 1, Irancell)], Sims(result));
        Assert.False(result.IsDualSim);
    }

    [Fact]
    public void DualModemPhoneWithOneSim_IsNotDual()
    {
        var result = SimDiscovery.Discover(Facts(
            operators: [Irancell, ""],
            history: [1],
            activeBySlot: new() { [1] = 1 },
            slotOf: new() { [1] = 0 }));

        Assert.False(result.IsDualSim);
    }

    [Fact]
    public void Probe_StopsOnceEverySlotIsFound()
    {
        var asked = new List<int>();
        var facts = Facts(slotOf: new() { [3] = 0, [5] = 1 }) with
        {
            SlotIndexOf = id =>
            {
                asked.Add(id);
                return id switch { 3 => 0, 5 => 1, _ => -1 };
            },
        };

        SimDiscovery.Discover(facts);

        Assert.Equal(5, asked.Max());
    }
}
