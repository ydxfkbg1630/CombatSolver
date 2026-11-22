using System.Collections;
using System.Reflection;

namespace CombatSolver;

internal sealed record AutoAnthonyValueSlot(
    string Id,
    int BaseValue,
    string Source,
    int Offset,
    bool Upgradable,
    bool Explicit);

internal sealed record AutoAnthonyOperation(
    int Index,
    string Template,
    string Scope,
    int TriggerIndex,
    string Opcode,
    string Variant,
    string Target,
    IReadOnlyList<string> Flags,
    IReadOnlyList<AutoAnthonyValueSlot> Values);

/// <summary>Reads the resolved, per-card AutoAnthony operation contract without executing live handlers.</summary>
internal static class AutoAnthonyOperationReader
{
    private const int SupportedSchemaVersion = 1;
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static IReadOnlyList<AutoAnthonyOperation> Read(object card)
    {
        ArgumentNullException.ThrowIfNull(card);
        object generated = RequiredProperty(card, "Generated");
        IEnumerable operations = RequiredProperty(generated, "Operations") as IEnumerable
            ?? throw new InvalidOperationException("AutoAnthony Generated.Operations is not enumerable.");

        var result = new List<AutoAnthonyOperation>();
        int index = 0;
        foreach (object? operation in operations)
        {
            if (operation is null)
                throw new InvalidOperationException($"AutoAnthony operation {index} is null.");

            string template = RequiredString(operation, "Template");
            string scope = RequiredString(operation, "Scope");
            int triggerIndex = -1;
            if (RequiredProperty(operation, "Parameters") is IReadOnlyDictionary<string, int> parameters)
                triggerIndex = parameters.GetValueOrDefault("triggerIndex", -1);
            object spec = RequiredProperty(operation, "RuntimeSpec");
            int schema = RequiredInt(spec, "SchemaVersion");
            if (schema != SupportedSchemaVersion)
                throw new InvalidOperationException(
                    $"AutoAnthony operation {index} uses RuntimeSpec schema {schema}; supported schema is {SupportedSchemaVersion}.");

            object flagsObject = RequiredProperty(spec, "Flags");
            if (flagsObject is not IEnumerable flagsEnumerable)
                throw new InvalidOperationException($"AutoAnthony operation {index} has invalid RuntimeSpec.Flags.");
            string[] flags = flagsEnumerable.Cast<object?>()
                .Select(value => value?.ToString() ?? throw new InvalidOperationException("RuntimeSpec flag is null."))
                .ToArray();

            object valuesObject = RequiredProperty(spec, "Values");
            if (valuesObject is not IEnumerable valuesEnumerable)
                throw new InvalidOperationException($"AutoAnthony operation {index} has invalid RuntimeSpec.Values.");
            AutoAnthonyValueSlot[] values = valuesEnumerable.Cast<object?>().Select((value, slotIndex) =>
            {
                if (value is null)
                    throw new InvalidOperationException($"AutoAnthony operation {index} value slot {slotIndex} is null.");
                return new AutoAnthonyValueSlot(
                    RequiredString(value, "Id"),
                    RequiredInt(value, "BaseValue"),
                    RequiredString(value, "Source"),
                    RequiredInt(value, "Offset"),
                    RequiredBool(value, "Upgradable"),
                    RequiredBool(value, "Explicit"));
            }).ToArray();

            result.Add(new AutoAnthonyOperation(
                index,
                template,
                scope,
                triggerIndex,
                RequiredString(spec, "Opcode"),
                RequiredString(spec, "Variant"),
                RequiredString(spec, "Target"),
                flags,
                values));
            index++;
        }

        return result.AsReadOnly();
    }

    private static object RequiredProperty(object target, string name)
    {
        PropertyInfo property = target.GetType().GetProperty(name, Members)
            ?? throw new InvalidOperationException($"AutoAnthony compatibility requires {target.GetType().FullName}.{name}.");
        return property.GetValue(target)
            ?? throw new InvalidOperationException($"AutoAnthony property {target.GetType().FullName}.{name} is null.");
    }

    private static string RequiredString(object target, string name)
        => RequiredProperty(target, name).ToString() is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"AutoAnthony property {target.GetType().FullName}.{name} is empty.");

    private static int RequiredInt(object target, string name)
        => RequiredProperty(target, name) is IConvertible value
            ? value.ToInt32(System.Globalization.CultureInfo.InvariantCulture)
            : throw new InvalidOperationException($"AutoAnthony property {target.GetType().FullName}.{name} is not an integer.");

    private static bool RequiredBool(object target, string name)
        => RequiredProperty(target, name) is bool value
            ? value
            : throw new InvalidOperationException($"AutoAnthony property {target.GetType().FullName}.{name} is not a boolean.");
}
