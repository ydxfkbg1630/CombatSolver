using CombatSolver;

var checks = 0;
void Check(bool value, string message)
{
    checks++;
    if (!value) throw new InvalidOperationException(message);
}
void Reject(Action action, string message)
{
    try { action(); }
    catch (InvalidOperationException) { checks++; return; }
    throw new InvalidOperationException(message);
}

var card = new FakeCard
{
    Generated = new FakeGeneratedCard
    {
        Operations =
        [
            new FakeGeneratorOperation
            {
                Template = "N:Damage",
                Scope = "SingleEnemyOnly",
                Parameters = new Dictionary<string, int> { ["triggerIndex"] = 4 },
                RuntimeSpec = new FakeRuntimeSpec
                {
                    SchemaVersion = 1, Opcode = "deal_damage", Variant = "selected",
                    Target = "selected_enemy",
                    Values = [new FakeValueSlot("damage", 8, "fixed", 2, true, true)]
                }
            },
            new FakeGeneratorOperation
            {
                Template = "N:Block",
                Scope = "NonTargeted",
                RuntimeSpec = new FakeRuntimeSpec
                {
                    SchemaVersion = 1, Opcode = "gain_block", Variant = "immediate",
                    Target = "self",
                    Values = [new FakeValueSlot("block", 5, "fixed", 0, true, true)]
                }
            }
        ]
    }
};

var operations = AutoAnthonyOperationReader.Read(card);
Check(operations.Count == 2, "Reads each generated operation in order.");
Check(operations[0] is { Index: 0, Template: "N:Damage", Scope: "SingleEnemyOnly", TriggerIndex: 4, Opcode: "deal_damage", Variant: "selected", Target: "selected_enemy" },
    "Preserves target damage and trigger ownership.");
Check(operations[0].Values.Single() == new AutoAnthonyValueSlot("damage", 8, "fixed", 2, true, true),
    "Preserves value-slot source and offset.");
Check(operations[1] is { Index: 1, Template: "N:Block", Scope: "NonTargeted", Opcode: "gain_block" },
    "Preserves ordered second operation.");
Reject(() => AutoAnthonyOperationReader.Read(new FakeCard { Generated = new FakeGeneratedCard { Operations = [new FakeGeneratorOperation { Template = "old", Scope = "NonTargeted" }] } }),
    "Legacy operation without a structured RuntimeSpec needs an explicit failure.");
Reject(() => AutoAnthonyOperationReader.Read(new FakeCard { Generated = new FakeGeneratedCard { Operations = [new FakeGeneratorOperation { Template = "bad", Scope = "NonTargeted", RuntimeSpec = new FakeRuntimeSpec { SchemaVersion = 2, Opcode = "deal_damage", Variant = "selected", Target = "selected_enemy" } }] } }),
    "Unknown RuntimeSpec schema needs an explicit failure.");
Console.WriteLine($"PASS {checks} AutoAnthony runtime-spec reader checks");

sealed class FakeCard { public FakeGeneratedCard? Generated { get; init; } }
sealed class FakeGeneratedCard { public IReadOnlyList<FakeGeneratorOperation> Operations { get; init; } = []; }
sealed class FakeGeneratorOperation { public string Template { get; init; } = ""; public string Scope { get; init; } = ""; public IReadOnlyDictionary<string, int> Parameters { get; init; } = new Dictionary<string, int>(); public FakeRuntimeSpec? RuntimeSpec { get; init; } }
sealed class FakeRuntimeSpec
{
    public int SchemaVersion { get; init; }
    public string Opcode { get; init; } = "";
    public string Variant { get; init; } = "";
    public string Target { get; init; } = "";
    public IReadOnlyList<string> Flags { get; init; } = [];
    public IReadOnlyList<FakeValueSlot> Values { get; init; } = [];
}
sealed record FakeValueSlot(string Id, int BaseValue, string Source, int Offset, bool Upgradable, bool Explicit);
