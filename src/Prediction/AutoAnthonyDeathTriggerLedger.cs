namespace CombatSolver;

internal readonly record struct AutoAnthonyDeathTriggerEntry<TCard>(
    TCard Card,
    int TriggerIndex,
    int OwnerTurnNumber)
    where TCard : class;

internal sealed class AutoAnthonyDeathTriggerLedger<TCard>
    where TCard : class
{
    private ForkableList<AutoAnthonyDeathTriggerEntry<TCard>> _entries = new();

    internal IReadOnlyList<AutoAnthonyDeathTriggerEntry<TCard>> Entries => _entries;

    internal AutoAnthonyDeathTriggerLedger<TCard> Fork(Func<TCard, TCard> forkCard)
    {
        ArgumentNullException.ThrowIfNull(forkCard);
        var fork = new AutoAnthonyDeathTriggerLedger<TCard>
        {
            _entries = new ForkableList<AutoAnthonyDeathTriggerEntry<TCard>>(
                _entries.Select(entry => entry with { Card = forkCard(entry.Card) })),
        };
        return fork;
    }

    internal void Register(TCard card, int triggerIndex, int ownerTurnNumber)
    {
        for (int index = 0; index < _entries.Count; index++)
        {
            AutoAnthonyDeathTriggerEntry<TCard> entry = _entries[index];
            if (ReferenceEquals(entry.Card, card)
                && entry.TriggerIndex == triggerIndex
                && entry.OwnerTurnNumber == ownerTurnNumber)
            {
                return;
            }
        }
        _entries.Add(new(card, triggerIndex, ownerTurnNumber));
    }

    internal void Remove(AutoAnthonyDeathTriggerEntry<TCard> entry)
        => _entries.Remove(entry);
}

internal static class AutoAnthonyDeathTriggerPolicy
{
    internal static bool IsExpired(int ownerTurnNumber, int currentTurnNumber, bool ownerTurnActive)
        => ownerTurnNumber != currentTurnNumber || !ownerTurnActive;

    internal static bool ShouldFire(
        int ownerTurnNumber,
        int currentTurnNumber,
        bool ownerTurnActive,
        bool opposingEnemyDied,
        bool deathTriggersAllowed)
        => ownerTurnNumber == currentTurnNumber
            && ownerTurnActive
            && opposingEnemyDied
            && deathTriggersAllowed;
}
