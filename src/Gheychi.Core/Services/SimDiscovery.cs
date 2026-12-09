using Gheychi.Core.Models;

namespace Gheychi.Core.Services;

/// <summary>
/// What the phone tells an app without READ_PHONE_STATE about its SIMs. Each part may be missing on a given phone.
/// </summary>
/// <param name="PhoneCount">Modems (ActiveModemCount from Android 11, PhoneCount before).</param>
/// <param name="OperatorNames">The gsm.sim.operator.alpha property split on ',': one entry per slot, often empty.</param>
/// <param name="MultiSimConfig">persist.radio.multisim.config says dsds, dsda or tsts.</param>
/// <param name="HistorySubIds">sub_id values of recent messages: SIMs in the phone, removed SIMs, or a vendor's own numbers.</param>
/// <param name="DefaultSubIds">The default SMS, voice, data and general subscriptions (SubscriptionManager, no permission).</param>
/// <param name="ActiveSubBySlot">1-based slot to the subscription in it (getSubscriptionIds, Android 10+; empty before).</param>
/// <param name="SlotIndexOf">0-based slot of a subscription, negative when it is in no slot, null when the phone cannot say.</param>
/// <param name="CarrierOf">Carrier name of a subscription. Phones answer with the default SIM's carrier for an id in no slot.</param>
public sealed record SimFacts(
    int PhoneCount,
    IReadOnlyList<string> OperatorNames,
    bool MultiSimConfig,
    IReadOnlyCollection<int> HistorySubIds,
    IReadOnlyCollection<int> DefaultSubIds,
    IReadOnlyDictionary<int, int> ActiveSubBySlot,
    Func<int, int?> SlotIndexOf,
    Func<int, string?> CarrierOf);

/// <param name="Sims">The SIMs to offer, by slot.</param>
/// <param name="SlotBySub">1-based slot of each subscription in the phone (or taken to be, when the phone cannot say).</param>
/// <param name="CarrierBySub">Carrier name of those subscriptions, when known.</param>
public sealed record SimDiscoveryResult(
    IReadOnlyList<SimCardInfo> Sims,
    IReadOnlyDictionary<int, int> SlotBySub,
    IReadOnlyDictionary<int, string> CarrierBySub,
    bool IsDualSim);

public static class SimDiscovery
{
    // Subscription ids count up from 1, one per SIM the phone has ever seen.
    public const int ProbeLimit = 256;

    public static SimDiscoveryResult Discover(SimFacts facts)
    {
        var operatorNames = facts.OperatorNames;
        var isDualSim = facts.MultiSimConfig || operatorNames.Count >= 2 || facts.PhoneCount >= 2;

        var candidates = new SortedSet<int>(facts.HistorySubIds.Where(id => id > 0));
        candidates.UnionWith(facts.DefaultSubIds.Where(id => id > 0));
        candidates.UnionWith(facts.ActiveSubBySlot.Values.Where(id => id > 0));
        var seen = new HashSet<int>(candidates);
        candidates.Add(1);
        candidates.Add(2);

        var placedSlot = new Dictionary<int, int>();
        var asked = new HashSet<int>();
        var canAsk = false;
        foreach (var subId in candidates)
            Ask(subId);

        // Without getSubscriptionIds (before Android 10) a SIM that sent nothing lately and is no default is in no
        // list: ask about every id until each slot is accounted for.
        var slotCount = Math.Max(facts.PhoneCount, 1);
        if (canAsk && facts.ActiveSubBySlot.Count == 0)
        {
            for (var subId = 1; subId <= ProbeLimit && placedSlot.Values.Distinct().Count() < slotCount; subId++)
            {
                if (!asked.Contains(subId))
                    Ask(subId);
            }
        }

        // A phone that says "no slot" for everything cannot be trusted to know: better the old guesses than no SIM.
        var trustLookup = canAsk && (placedSlot.Count > 0 || facts.ActiveSubBySlot.Count > 0);

        var slotMap = new Dictionary<int, int>();
        var carrierMap = new Dictionary<int, string>();
        if (trustLookup)
        {
            // An id in no slot is a removed SIM or a vendor's own number (Samsung stores some that look like 3425235):
            // it was shown as "SIM 3425235" and labelled with the default SIM's carrier.
            foreach (var (subId, slot) in placedSlot)
            {
                slotMap[subId] = slot;
                var carrier = facts.CarrierOf(subId);
                if (string.IsNullOrWhiteSpace(carrier))
                    carrier = OperatorName(slot);
                if (!string.IsNullOrWhiteSpace(carrier))
                    carrierMap[subId] = carrier;
            }
        }
        else
        {
            // No way to ask: an id is taken to be its own slot number, as this always did. Within the slots the
            // per-slot operator name decides, as the carrier lookup names the default SIM for an id in no slot. Beyond
            // them only an id the phone used is kept, and not one too large to be a subscription (Samsung's 3425235).
            var guessedSlots = Math.Max(Math.Max(facts.PhoneCount, operatorNames.Count), 1);
            foreach (var subId in candidates)
            {
                if (subId > guessedSlots && (!seen.Contains(subId) || subId > ProbeLimit))
                    continue;
                slotMap[subId] = subId;
                var carrier = subId <= operatorNames.Count ? OperatorName(subId) : facts.CarrierOf(subId);
                if (!string.IsNullOrWhiteSpace(carrier))
                    carrierMap[subId] = carrier;
            }
        }

        foreach (var (slot, subId) in facts.ActiveSubBySlot)
        {
            if (subId > 0)
                slotMap[subId] = slot;
        }

        var slots = new SortedSet<int>(slotMap.Values);
        // Only a phone that cannot say which slots hold a SIM gets its slots from the operator names; it then sends
        // with the slot number as the id, as before.
        if (!trustLookup)
        {
            for (var i = 1; i <= operatorNames.Count; i++)
                slots.Add(i);
        }

        var sims = new List<SimCardInfo>();
        foreach (var slot in slots)
        {
            var subId = facts.ActiveSubBySlot.TryGetValue(slot, out var activeSub) && activeSub > 0
                ? activeSub
                : slotMap.Where(kvp => kvp.Value == slot).Select(kvp => kvp.Key).DefaultIfEmpty(slot).Min();

            var name = carrierMap.TryGetValue(subId, out var carrier) ? carrier : OperatorName(slot);
            if (!string.IsNullOrWhiteSpace(name))
                sims.Add(new SimCardInfo(slot, subId, name));
        }

        // The modem count and properties say what the phone could hold; the lookup says what it holds.
        if (trustLookup)
            isDualSim = slots.Count >= 2;
        else if (sims.Count >= 2)
            isDualSim = true;

        return new SimDiscoveryResult(sims, slotMap, carrierMap, isDualSim);

        void Ask(int subId)
        {
            asked.Add(subId);
            if (facts.SlotIndexOf(subId) is not { } index)
                return;
            canAsk = true;
            if (index >= 0)
                placedSlot[subId] = index + 1;
        }

        string? OperatorName(int slot) => slot >= 1 && slot <= operatorNames.Count ? operatorNames[slot - 1] : null;
    }
}
