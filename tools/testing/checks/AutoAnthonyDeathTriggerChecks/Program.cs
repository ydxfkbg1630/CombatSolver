using CombatSolver;

int checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition)
        throw new InvalidOperationException(message);
}

var sourceCard = new CardToken("source");
var forkedCard = new CardToken("fork");
var source = new AutoAnthonyDeathTriggerLedger<CardToken>();
source.Register(sourceCard, triggerIndex: 4, ownerTurnNumber: 2);
source.Register(sourceCard, triggerIndex: 4, ownerTurnNumber: 2);
Check(source.Entries.Count == 1, "Repeated play registration stays one-shot per card and turn.");

AutoAnthonyDeathTriggerLedger<CardToken> branch = source.Fork(card =>
    ReferenceEquals(card, sourceCard) ? forkedCard : throw new InvalidOperationException("Unexpected card remap."));
Check(branch.Entries.Count == 1 && ReferenceEquals(branch.Entries[0].Card, forkedCard),
    "Fork remaps the registered card into the prediction branch.");
branch.Remove(branch.Entries[0]);
Check(branch.Entries.Count == 0 && source.Entries.Count == 1,
    "Consuming a trigger in one prediction branch leaves its sibling intact.");

Check(AutoAnthonyDeathTriggerPolicy.IsExpired(2, 3, ownerTurnActive: true),
    "Owner turn advancement expires a pending trigger.");
Check(AutoAnthonyDeathTriggerPolicy.IsExpired(2, 2, ownerTurnActive: false),
    "Ending the owner side expires a pending trigger.");
Check(!AutoAnthonyDeathTriggerPolicy.IsExpired(2, 2, ownerTurnActive: true),
    "A pending trigger remains live during its owner turn.");
Check(!AutoAnthonyDeathTriggerPolicy.ShouldFire(2, 2, true, true, false),
    "A death excluded by AutoAnthony's fatal-death rule leaves the trigger armed.");
Check(!AutoAnthonyDeathTriggerPolicy.ShouldFire(2, 2, true, false, true),
    "An allied death leaves the trigger armed.");
Check(AutoAnthonyDeathTriggerPolicy.ShouldFire(2, 2, true, true, true),
    "A qualifying opposing non-minion death consumes the trigger.");

Console.WriteLine($"PASS {checks} AutoAnthony death-trigger state checks");

sealed record CardToken(string Name);
