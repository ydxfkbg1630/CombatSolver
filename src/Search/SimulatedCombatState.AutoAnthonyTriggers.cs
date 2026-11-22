using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Powers;
using CombatSolver.Engine.Common;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    private AutoAnthonyDeathTriggerLedger<PredictedCard>? _autoAnthonyDeathTriggers;

    internal void RegisterAutoAnthonyDeathTrigger(
        PredictedCard card,
        int triggerIndex,
        int ownerTurnNumber)
    {
        (_autoAnthonyDeathTriggers ??= new()).Register(card, triggerIndex, ownerTurnNumber);
    }

    internal AutoAnthonyDeathTriggerEntry<PredictedCard>[] ConsumeAutoAnthonyDeathTriggers(Creature dead)
    {
        AutoAnthonyDeathTriggerLedger<PredictedCard>? triggers = _autoAnthonyDeathTriggers;
        if (triggers is null || triggers.Entries.Count == 0)
            return [];

        bool qualifies = EffectivePowers()
            .Where(power => ReferenceEquals(power.Owner, dead))
            .All(power => power.ShouldOwnerDeathTriggerFatal());
        if (!qualifies)
            return [];

        var matched = new List<AutoAnthonyDeathTriggerEntry<PredictedCard>>();
        IReadOnlyList<AutoAnthonyDeathTriggerEntry<PredictedCard>> entries = triggers.Entries;
        for (int index = entries.Count - 1; index >= 0; index--)
        {
            AutoAnthonyDeathTriggerEntry<PredictedCard> trigger = entries[index];
            Player owner = trigger.Card.Preview.Owner;
            int currentTurn = GetPlayerTurnNumber(owner);
            bool ownerTurnActive = CurrentSide == owner.Creature.Side;
            if (AutoAnthonyDeathTriggerPolicy.IsExpired(
                    trigger.OwnerTurnNumber,
                    currentTurn,
                    ownerTurnActive))
            {
                triggers.Remove(trigger);
                continue;
            }

            if (AutoAnthonyDeathTriggerPolicy.ShouldFire(
                    trigger.OwnerTurnNumber,
                    currentTurn,
                    ownerTurnActive,
                    dead.Side != owner.Creature.Side,
                    qualifies))
            {
                matched.Add(trigger);
                triggers.Remove(trigger);
            }
        }

        matched.Reverse();
        return matched.ToArray();
    }
}
