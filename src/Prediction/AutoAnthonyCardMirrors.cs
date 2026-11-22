using System.Collections.Concurrent;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Commands.Builders;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.Common.Mirrors;
using CombatSolver.Engine.InCombat.Mirrors;
using CombatSolver.Engine.InCombat.Mirrors.Hooks;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.Card;
using CombatSolver.Engine.InCombat.Mirrors.Hooks.TurnStart;
using CombatSolver.Engine.InCombat.Mirrors.Cards.OnPlay;
using CombatSolver.Engine.InCombat.Simulation;
using STS2RitsuLib.Cards.DynamicVars;

namespace CombatSolver;

internal static class AutoAnthonyCardMirrors
{
    private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly ConcurrentDictionary<Type, ChaosCardBinding> Bindings = new();

    private sealed record ChaosCardBinding(
        Type ChaosBase,
        PropertyInfo Generated,
        PropertyInfo? IsTriggered,
        PropertyInfo Type,
        Type GeneratorOperation,
        MethodInfo OperationName,
        MethodInfo RuntimeSpecValue,
        MethodInfo OperationDamageBonus,
        PropertyInfo ExtraDamage,
        PropertyInfo ExtraBlock,
        MethodInfo DamageProps,
        MethodInfo BlockProps);

    internal static IReadOnlyList<Type> DiscoverTypes(Assembly assembly)
    {
        var chaosBase = assembly.GetType("AutoAnthony.ChaosCardModel", throwOnError: true)!;
        return assembly.GetTypes()
            .Where(type => !type.IsAbstract && chaosBase.IsAssignableFrom(type))
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToArray();
    }

    internal static void RegisterAll(MethodMirrorRegistry<CardModel, CardOnPlayMirrorContext> registry, Assembly assembly)
    {
        IReadOnlyList<Type> cards = DiscoverTypes(assembly);
        foreach (Type cardType in cards)
        {
            if (Bindings.ContainsKey(cardType)) continue;
            ValidateCardType(cardType);
            ChaosCardBinding binding = CreateBinding(cardType);
            CardChoiceMirrors.Register(cardType, GetCardChoiceSpec, ApplyCardChoice);
            ArrowMirrors.RegisterAutoAnthony(cardType, AfterArrowShot, AfterArrowDislodged);
            BeforeHandDrawMirrors.Register(cardType, BeforeHandDraw);
            ModifyEnergyCostInCombatMirrors.Register(cardType, ModifyEnergyCostInCombat);
            registry.Register(cardType, Handle);
            Bindings.TryAdd(cardType, binding);
        }
    }

    private static void ValidateCardType(Type type)
    {
        if (type.IsAbstract || type.ContainsGenericParameters || !typeof(CardModel).IsAssignableFrom(type))
            throw new InvalidOperationException($"AutoAnthony generated card type is invalid: {type.FullName}");
        MethodInfo onPlay = AccessTools.Method(type, "OnPlay", [typeof(PlayerChoiceContext), typeof(CardPlay)])
            ?? throw new MissingMethodException(type.FullName, "OnPlay(PlayerChoiceContext, CardPlay)");
        if (onPlay.ReturnType != typeof(Task))
            throw new InvalidOperationException($"AutoAnthony card OnPlay signature changed: {onPlay}.");
    }

    private static ChaosCardBinding CreateBinding(Type type)
    {
        Type chaos = type.Assembly.GetType("AutoAnthony.ChaosCardModel", throwOnError: true)!;
        PropertyInfo Property(Type owner, string name) => owner.GetProperty(name, Members)
            ?? throw new MissingMemberException(owner.FullName, name);
        MethodInfo Method(Type owner, string name, params Type[] args) => owner.GetMethod(name, Members, null, args, null)
            ?? throw new MissingMethodException(owner.FullName, name);
        Type executor = type.Assembly.GetType("AutoAnthony.ChaosOperationExecutor", throwOnError: true)!;
        Type variables = type.Assembly.GetType("AutoAnthony.ChaosOperationVariables", throwOnError: true)!;
        Type operation = type.Assembly.GetType("ChaosCardGenerator.GeneratorOperation", throwOnError: true)!;
        return new ChaosCardBinding(
            chaos,
            Property(chaos, "Generated"),
            chaos.GetProperty("IsTriggered", Members),
            Property(typeof(CardModel), "Type"),
            operation,
            Method(variables, "Name", operation, typeof(int)),
            Method(executor, "RuntimeSpecValue", chaos, typeof(int), typeof(string), typeof(int)),
            Method(chaos, "OperationDamageBonus", typeof(int)),
            Property(chaos, "ExtraDamage"),
            Property(chaos, "ExtraBlock"),
            Method(executor, "DamagePropsForCardEffect", typeof(CardType), typeof(bool), typeof(bool)),
            Method(executor, "BlockPropsForCardEffect", typeof(CardType), typeof(bool)));
    }

    private static void Handle(CardModel card, CardOnPlayMirrorContext context)
    {
        var binding = Bindings.GetOrAdd(card.GetType(), CreateBinding);
        object generated = binding.Generated.GetValue(card)
            ?? throw new PredictionUnsupportedException($"AutoAnthony did not resolve {card.GetType().FullName}.Generated.");
        if (binding.IsTriggered?.GetValue(card) is true)
            throw ForUnsupported(card, "nested triggered card execution requires a trigger-state mirror");

        IReadOnlyList<AutoAnthonyOperation> operations = AutoAnthonyOperationReader.Read(card);
        SimulatedCombatState combat = (SimulatedCombatState)context.State.CombatState;
        int stretchAtPlayStart = combat.GetAmount<StretchPower>(card.Owner.Creature);
        HashSet<int> terminalDeathNoOps = TerminalSingleEnemyDeathNoOps(operations, context);
        HashSet<int> delayedDeathTriggerChildren = DelayedDeathTriggerChildren(operations);
        int operationCount = 0;
        for (int index = 0; index < operations.Count; index++)
        {
            AutoAnthonyOperation operation = operations[index];
            if (terminalDeathNoOps.Contains(operation.Index))
                continue;
            if (delayedDeathTriggerChildren.Contains(operation.Index))
                continue;
            if (operation.Scope == "ConditionalTrigger"
                && operation.Template == "F:UntilNonMinionDies")
            {
                ValidateDeathTrigger(card, operations, operation);
                combat.RegisterAutoAnthonyDeathTrigger(
                    context.Card,
                    operation.Index,
                    combat.GetPlayerTurnNumber(card.Owner));
                Entry.Logger.Info(
                    $"[CombatSolver/AutoAnthony] DEATH_TRIGGER_REGISTERED card={card.Id.Entry} "
                    + $"trigger={operation.Index} children={string.Join(',', operations
                        .Where(candidate => candidate.TriggerIndex == operation.Index)
                        .Select(candidate => candidate.Index))}");
                operationCount++;
                continue;
            }
            ValidateScope(card, operation);
            if (operation.Scope == "Modifier")
            {
                ValidateModifier(card, operation);
                if (operation.Template == "F:RefundStretch" && stretchAtPlayStart > 0)
                    combat.ApplyPowerFromSource(typeof(StretchPower), card.Owner.Creature,
                        stretchAtPlayStart, card.Owner.Creature, card);
                continue;
            }
            if (operation.Scope == "Independent")
            {
                if (operation.Template == "F:CostIfWahKi" && operation.Variant == "costifwahki")
                    continue;
                throw ForUnsupported(card, $"independent operation {operation.Template}/{operation.Opcode}/{operation.Variant}");
            }

            switch (operation.Opcode)
            {
                case "deal_damage":
                    ApplyDamage(card, context, binding, operation);
                    operationCount++;
                    break;
                case "gain_block":
                    ApplyBlock(card, context, binding, operation);
                    operationCount++;
                    break;
                case "gain_energy":
                    context.Simulator.GainEnergy(card.Owner, Value(card, operation, index, "amount", 0, context, binding, null));
                    operationCount++;
                    break;
                case "gain_stars":
                    if (!context.Simulator.GainStars(card.Owner, Value(card, operation, index, "amount", 0, context, binding, null)))
                        throw ForUnsupported(card, "star gain opens a choice that the operation mirror did not capture");
                    operationCount++;
                    break;
                case "draw_cards":
                    context.Simulator.Draw(card.Owner, Value(card, operation, index, "draw", 0, context, binding, null));
                    operationCount++;
                    if (context.Simulator.HasPendingChoice)
                        throw ForUnsupported(card, "draw operation opened an unsupported nested choice");
                    break;
                case "heal":
                    context.Simulator.Heal(card.Owner.Creature, Value(card, operation, index, "amount", 0, context, binding, null));
                    operationCount++;
                    break;
                case "lose_hp":
                    context.Simulator.Damage(
                        card.Owner.Creature,
                        Value(card, operation, index, "amount", 0, context, binding, null),
                        ValueProp.Unblockable | ValueProp.Unpowered | ValueProp.Move,
                        card.Owner.Creature);
                    operationCount++;
                    if (context.Simulator.HasPendingChoice)
                        throw ForUnsupported(card, "self damage opened an unsupported nested choice");
                    break;
                case "apply_power":
                    ApplyPower(card, context, operation, index);
                    operationCount++;
                    break;
                case "create_card":
                case "create_copy":
                case "choose_generated_card":
                case "fool_action" when operation.Variant == "discardshoottohand":
                    operationCount++;
                    break;
                case "template_self_action" when operation.Variant == "r_returnthistohand":
                    if (context.CardPlay.IsLastInSeries)
                        context.Simulator.AddToPile(context.Card, PileType.Hand);
                    operationCount++;
                    break;
                case "discard_card":
                case "exhaust_card":
                case "move_card":
                case "draw_and_discard":
                case "upgrade_card":
                case "condition":
                case "trigger":
                case "template_trigger":
                case "template_condition":
                case "template_action":
                case "template_target_action":
                case "template_self_action":
                case "template_independent_action":
                case "template_combat_rule":
                case "template_modifier":
                case "modify_power":
                case "modify_block":
                case "modify_damage":
                case "modify_hits":
                case "modify_x":
                case "modify_cost":
                case "modify_orb_slots":
                case "gain_max_hp":
                case "restrict_block_from_cards":
                case "end_turn":
                case "doom_threshold":
                    throw ForUnsupported(card, $"{operation.Opcode}/{operation.Variant} requires an explicit state/choice mirror");
                default:
                    throw ForUnsupported(card, $"{operation.Opcode}/{operation.Variant}");
            }
        }

        if (operationCount == 0 && operations.Count != 0)
            throw ForUnsupported(card, "generated definition has no executable combat operation");
    }

    internal static bool TriggerAfterEnemyDeath(
        CombatPredictionSimulator simulator,
        SimulatedCombatState combat,
        Creature dead)
    {
        foreach (AutoAnthonyDeathTriggerEntry<PredictedCard> registration in
                 combat.ConsumeAutoAnthonyDeathTriggers(dead))
        {
            CardModel card = registration.Card.Preview;
            ChaosCardBinding binding = Bindings.GetOrAdd(card.GetType(), CreateBinding);
            IReadOnlyList<AutoAnthonyOperation> operations = AutoAnthonyOperationReader.Read(card);
            Entry.Logger.Info(
                $"[CombatSolver/AutoAnthony] DEATH_TRIGGER_FIRED card={card.Id.Entry} "
                + $"trigger={registration.TriggerIndex} target={dead.Monster?.Id.Entry ?? dead.GetType().Name}");
            var play = new CardPlay
            {
                Card = card,
                Player = card.Owner,
                Target = dead,
                ResultPile = PileType.Exhaust,
                Resources = default,
                IsAutoPlay = true,
                PlayIndex = 0,
                PlayCount = 1,
            };
            var context = new CardOnPlayMirrorContext
            {
                Simulator = simulator,
                Card = registration.Card,
                CardPlay = play,
            };

            foreach (AutoAnthonyOperation operation in operations.Where(candidate =>
                         candidate.TriggerIndex == registration.TriggerIndex))
            {
                ValidateScope(card, operation);
                if (operation.Scope == "Modifier")
                {
                    ValidateModifier(card, operation);
                    continue;
                }

                switch (operation.Opcode)
                {
                    case "deal_damage":
                        ApplyDamage(card, context, binding, operation);
                        break;
                    case "gain_block":
                        ApplyBlock(card, context, binding, operation);
                        break;
                    case "gain_energy":
                        simulator.GainEnergy(card.Owner,
                            Value(card, operation, operation.Index, "amount", 0, context, binding, null));
                        break;
                    case "gain_stars":
                        if (!simulator.GainStars(card.Owner,
                                Value(card, operation, operation.Index, "amount", 0, context, binding, null)))
                            throw ForUnsupported(card, "death trigger star gain opened an unsupported choice");
                        break;
                    case "draw_cards":
                        simulator.Draw(card.Owner,
                            Value(card, operation, operation.Index, "draw", 0, context, binding, null));
                        if (simulator.HasPendingChoice)
                            throw ForUnsupported(card, "death trigger draw opened an unsupported choice");
                        break;
                    case "heal":
                        simulator.Heal(card.Owner.Creature,
                            Value(card, operation, operation.Index, "amount", 0, context, binding, null));
                        break;
                    case "lose_hp":
                        simulator.Damage(card.Owner.Creature,
                            Value(card, operation, operation.Index, "amount", 0, context, binding, null),
                            ValueProp.Unblockable | ValueProp.Unpowered | ValueProp.Move,
                            card.Owner.Creature);
                        if (simulator.HasPendingChoice)
                            throw ForUnsupported(card, "death trigger self-damage opened an unsupported choice");
                        break;
                    case "apply_power":
                        ApplyPower(card, context, operation, operation.Index);
                        break;
                    default:
                        throw ForUnsupported(card,
                            $"death trigger child {operation.Opcode}/{operation.Variant} requires a dedicated mirror");
                }

                if (simulator.HasPendingChoice)
                    return false;
            }
        }

        return !simulator.HasPendingChoice;
    }

    private static HashSet<int> DelayedDeathTriggerChildren(
        IReadOnlyList<AutoAnthonyOperation> operations)
    {
        HashSet<int> children = [];
        foreach (AutoAnthonyOperation trigger in operations.Where(operation =>
                     operation.Scope == "ConditionalTrigger"
                     && operation.Template == "F:UntilNonMinionDies"))
        {
            foreach (AutoAnthonyOperation child in operations.Where(operation =>
                         operation.TriggerIndex == trigger.Index))
                children.Add(child.Index);
        }
        return children;
    }

    private static void ValidateDeathTrigger(
        CardModel card,
        IReadOnlyList<AutoAnthonyOperation> operations,
        AutoAnthonyOperation trigger)
    {
        AutoAnthonyOperation[] children = operations
            .Where(operation => operation.TriggerIndex == trigger.Index)
            .ToArray();
        if (children.Length == 0)
            throw ForUnsupported(card, "UntilNonMinionDies has no linked effects");
        foreach (AutoAnthonyOperation child in children)
        {
            ValidateScope(card, child);
            if (child.Scope == "Modifier")
            {
                ValidateModifier(card, child);
                continue;
            }
            if (child.Opcode is not ("deal_damage" or "gain_block" or "gain_energy" or "gain_stars"
                or "draw_cards" or "heal" or "lose_hp" or "apply_power"))
            {
                throw ForUnsupported(card,
                    $"UntilNonMinionDies child {child.Opcode}/{child.Variant} requires a dedicated mirror");
            }
        }
    }

    private static HashSet<int> TerminalSingleEnemyDeathNoOps(
        IReadOnlyList<AutoAnthonyOperation> operations,
        CardOnPlayMirrorContext context)
    {
        HashSet<int> skipped = [];
        if (context.State.HittableEnemies.Count != 1)
            return skipped;

        foreach (AutoAnthonyOperation trigger in operations.Where(operation =>
                     operation.Scope == "ConditionalTrigger"
                     && operation.Template == "F:UntilNonMinionDies"))
        {
            AutoAnthonyOperation[] children = operations
                .Where(operation => operation.TriggerIndex == trigger.Index)
                .ToArray();
            if (children.Length == 0 || children.Any(operation =>
                    operation.Opcode != "deal_damage" || operation.Target != "selected_enemy"))
                continue;

            // The only opponent is the non-minion death event target. Its death ends this combat,
            // so linked selected-enemy damage has no living recipient in this encounter.
            skipped.Add(trigger.Index);
            foreach (AutoAnthonyOperation child in children)
                skipped.Add(child.Index);
        }
        return skipped;
    }

    private static void ValidateScope(CardModel card, AutoAnthonyOperation operation)
    {
        if (operation.Scope is "SingleEnemyOnly" or "NonTargeted" or "Targeted" or "Modifier" or "Independent")
            return;
        IReadOnlyList<AutoAnthonyOperation> operations = AutoAnthonyOperationReader.Read(card);
        string linked = string.Join("; ", operations
            .Where(candidate => candidate.Index == operation.Index
                || candidate.TriggerIndex == operation.Index)
            .Select(candidate => $"#{candidate.Index} {candidate.Template} [{candidate.Scope}] "
                + $"{candidate.Opcode}/{candidate.Variant}/{candidate.Target} "
                + string.Join(',', candidate.Values.Select(value =>
                    $"{value.Id}={value.BaseValue}{value.Offset:+#;-#;0}({value.Source})"))));
        throw ForUnsupported(card, $"operation scope {operation.Scope}; operation group: {linked}");
    }

    private static void ValidateModifier(CardModel card, AutoAnthonyOperation operation)
    {
        bool supported = operation.Opcode switch
        {
            "modify_damage" => operation.Variant is "vulnerable_scaled" or "exhaust_pile_scaled" or "shoot_arrow",
            "modify_hits" => operation.Variant == "flat_extra",
            "modify_block" => operation.Variant == "strength_scaled",
            "modify_cost" => operation.Variant is "while_in_combat" or "while_in_combat_skill_cost_reduction",
            "modify_x" => operation.Variant == "double_at_threshold",
            "fool_action" => operation.Template == "F:RefundStretch" && operation.Variant == "refundstretch",
            _ => false
        };
        if (!supported)
            throw ForUnsupported(card, $"modifier {operation.Template}/{operation.Opcode}/{operation.Variant}");
    }

    private static void ApplyDamage(
        CardModel card,
        CardOnPlayMirrorContext context,
        ChaosCardBinding binding,
        AutoAnthonyOperation operation)
    {
        string targetMode = operation.Target;
        Creature? target = targetMode switch
        {
            "selected_enemy" => context.CardPlay.Target,
            "all_enemies" or "random_enemy" => null,
            _ => throw ForUnsupported(card, $"damage target {targetMode}")
        };
        if (targetMode == "selected_enemy" && target is null)
            throw ForUnsupported(card, "selected enemy damage has no card target");
        int damage = Value(card, operation, operation.Index, "damage", 0, context, binding, target);
        damage += ApplyDamageModifiers(card, operation, context, binding, target, damage);
        int hits = Value(card, operation, operation.Index, "hits", 1, context, binding, target);
        hits += ApplyHitModifiers(card, operation, context, binding);
        AttackCommand attack = DamageCmd.Attack(damage)
            .FromCard(context.PreviewCard, context.CardPlay)
            .WithHitCount(Math.Max(1, hits));
        attack.DamageProps = (ValueProp)binding.DamageProps.Invoke(null, [card.Type, false, true])!;
        bool shootsArrow = AutoAnthonyOperationReader.Read(card).Any(candidate =>
            candidate.Scope == "Modifier"
            && candidate.Template == "F:ShootArrow"
            && AppliesTo(candidate, operation));
        switch (targetMode)
        {
            case "selected_enemy":
                attack.Targeting(target!);
                if (shootsArrow)
                {
                    attack.FromArrow();
                    context.Simulator.ShootArrowAt(target!, card.Owner, context.Card, attack);
                    if (context.Simulator.HasPendingChoice)
                        throw ForUnsupported(card, "arrow trigger opened an unsupported nested choice");
                    return;
                }
                break;
            case "all_enemies":
                attack.TargetingAllOpponents(context.CombatState);
                break;
            case "random_enemy":
                if (operation.Variant != "random")
                    throw ForUnsupported(card, $"random damage variant {operation.Variant}");
                attack.TargetingRandomOpponents(context.CombatState);
                break;
        }
        attack.Simulate(context.Simulator);
    }

    private static void ApplyBlock(CardModel card, CardOnPlayMirrorContext context, ChaosCardBinding binding, AutoAnthonyOperation operation)
    {
        int amount = Value(card, operation, operation.Index, "block", 0, context, binding, null)
            + Convert.ToInt32(binding.ExtraBlock.GetValue(card));
        ValueProp props = (ValueProp)binding.BlockProps.Invoke(null, [card.Type, false])!;
        foreach (AutoAnthonyOperation modifier in AutoAnthonyOperationReader.Read(card)
                     .Where(candidate => candidate.Scope == "Modifier"
                         && candidate.Opcode == "modify_block"
                         && AppliesTo(candidate, operation)))
        {
            int interval = Value(card, modifier, modifier.Index, "strength_interval", 1, context, binding, null);
            int perInterval = Value(card, modifier, modifier.Index, "block_per_interval", 0, context, binding, null);
            if (interval <= 0)
                throw ForUnsupported(card, "strength-scaled block has a non-positive interval");
            int strength = ((SimulatedCombatState)context.State.CombatState).GetAmount<StrengthPower>(card.Owner.Creature);
            amount = checked(amount + strength / interval * perInterval);
        }
        _ = context.Simulator.GainBlock(
            card.Owner.Creature,
            amount,
            props,
            context.Card,
            context.CardPlay);
    }

    private static int ApplyDamageModifiers(
        CardModel card,
        AutoAnthonyOperation damage,
        CardOnPlayMirrorContext context,
        ChaosCardBinding binding,
        Creature? target,
        int value)
    {
        SimulatedCombatState combat = (SimulatedCombatState)context.State.CombatState;
        foreach (AutoAnthonyOperation modifier in AutoAnthonyOperationReader.Read(card)
                     .Where(candidate => candidate.Scope == "Modifier"
                         && candidate.Opcode == "modify_damage"
                         && AppliesTo(candidate, damage)))
        {
            switch (modifier.Variant)
            {
                case "shoot_arrow":
                    break;
                case "vulnerable_scaled" when target != null:
                    value = checked(value + Value(card, modifier, modifier.Index, "damage_per_vulnerable", 0,
                        context, binding, target) * combat.GetAmount<VulnerablePower>(target));
                    break;
                case "exhaust_pile_scaled":
                    value = checked(value + Value(card, modifier, modifier.Index, "damage_per_card", 0,
                        context, binding, target) * context.State.GetPlayerCombatState(card.Owner).ExhaustPile.Cards.Count);
                    break;
                default:
                    throw ForUnsupported(card, $"damage modifier {modifier.Template}/{modifier.Variant}");
            }
        }
        return value;
    }

    private static int ApplyHitModifiers(
        CardModel card,
        AutoAnthonyOperation damage,
        CardOnPlayMirrorContext context,
        ChaosCardBinding binding)
    {
        int hits = 0;
        foreach (AutoAnthonyOperation modifier in AutoAnthonyOperationReader.Read(card)
                     .Where(candidate => candidate.Scope == "Modifier"
                         && candidate.Opcode == "modify_hits"
                         && AppliesTo(candidate, damage)))
        {
            if (modifier.Variant != "flat_extra")
                throw ForUnsupported(card, $"hit-count modifier {modifier.Template}/{modifier.Variant}");
            hits = checked(hits + Value(card, modifier, modifier.Index, "extra_hits", 0, context, binding, null));
        }
        return hits;
    }

    private static bool AppliesTo(AutoAnthonyOperation modifier, AutoAnthonyOperation effect)
        => modifier.TriggerIndex < 0 || modifier.TriggerIndex == effect.TriggerIndex;

    private static void ApplyPower(CardModel card, CardOnPlayMirrorContext context, AutoAnthonyOperation operation, int index)
    {
        if (operation.Target is not ("self" or "selected_enemy" or "all_enemies"))
            throw ForUnsupported(card, $"power target {operation.Target}");
        var (powerName, amountSlot, sign) = operation.Variant switch
        {
            "vulnerable" => ("VulnerablePower", "amount", 1),
            "weak" => ("WeakPower", "amount", 1),
            "poison" => ("PoisonPower", "amount", 1),
            "doom" => ("DoomPower", "amount", 1),
            "strength_gain" or "strength" => ("StrengthPower", "amount", 1),
            "strength_loss" => ("StrengthPower", "amount", -1),
            "strength_loss_this_turn" => ("ManglePower", "amount", 1),
            "dexterity_gain" => ("DexterityPower", "amount", 1),
            "dexterity_loss" => ("DexterityPower", "amount", -1),
            "focus_loss" => ("FocusPower", "amount", -1),
            "intangible" => ("IntangiblePower", "amount", 1),
            "thorns" => ("ThornsPower", "amount", 1),
            "plating" => ("PlatingPower", "amount", 1),
            "blur" => ("BlurPower", "amount", 1),
            "retain_hand_this_turn" => ("RetainHandPower", "amount", 1),
            "aim" => ("AimPower", "amount", 1),
            "dislike_you" => ("DislikeYouPower", "amount", 1),
            _ => throw ForUnsupported(card, $"power {operation.Variant}")
        };
        Type powers = typeof(PowerModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.Powers." + powerName, true)!;
        Creature[] targets = operation.Target switch
        {
            "self" => [card.Owner.Creature],
            "selected_enemy" when context.CardPlay.Target is { } selected => [selected],
            "selected_enemy" => throw ForUnsupported(card, "power target is missing"),
            "all_enemies" => context.State.HittableEnemies.ToArray(),
            _ => throw ForUnsupported(card, $"power target {operation.Target}")
        };
        SimulatedCombatState combat = (SimulatedCombatState)context.State.CombatState;
        foreach (Creature target in targets)
        {
            int amount = operation.Variant == "retain_hand_this_turn"
                ? 1
                : Value(card, operation, index, amountSlot, 0, context, Bindings.GetOrAdd(card.GetType(), CreateBinding), target);
            if (operation.Variant == "vulnerable_double")
                amount = combat.GetAmount<VulnerablePower>(target);
            combat.ApplyPowerFromSource(powers, target, checked(amount * sign), card.Owner.Creature, card);
        }
    }

    private static int Value(
        CardModel card,
        AutoAnthonyOperation operation,
        int index,
        string slotId,
        int defaultValue,
        CardOnPlayMirrorContext context,
        ChaosCardBinding binding,
        Creature? target)
    {
        AutoAnthonyValueSlot? slot = operation.Values.FirstOrDefault(value => value.Id == slotId);
        int fallback = defaultValue;
        if (slot != null)
        {
            DynamicVar? variable = FindOperationVariable(card, binding, index);
            fallback = variable is CalculatedVar or IComputedDynamicVar
                ? decimal.ToInt32(decimal.Floor(variable.InvokeCalculate(context.Simulator, context.Card, target)))
                : variable?.IntValue ?? checked(slot.BaseValue + slot.Offset);
        }

        int value = Convert.ToInt32(binding.RuntimeSpecValue.Invoke(null, [card, index, slotId, fallback])
            ?? throw ForUnsupported(card, $"runtime value {slotId} returned null"));
        if (operation.Opcode == "deal_damage" && slotId == "damage")
        {
            value = checked(value + Convert.ToInt32(binding.ExtraDamage.GetValue(card))
                + Convert.ToInt32(binding.OperationDamageBonus.Invoke(card, [index])));
        }
        return value;
    }

    private static CardChoiceSpec? GetCardChoiceSpec(CombatPredictionSimulator simulator, PredictedCard playedCard)
    {
        AutoAnthonyOperation? operation = AutoAnthonyOperationReader.Read(playedCard.Preview)
            .FirstOrDefault(candidate => candidate.Opcode == "fool_action"
                && candidate.Variant == "discardshoottohand");
        if (operation == null)
            return null;

        SimPlayerCombatState owner = simulator.State.GetPlayerCombatState(playedCard.Preview.Owner);
        IReadOnlyList<PredictedCard> sourceCards = owner.DiscardPile.Cards;
        List<PredictedCard> options = sourceCards
            .Where(candidate => candidate.Preview.Tags.Contains(CardTag.Shoot))
            .ToList();
        if (options.Count == 0)
            return null;

        ChaosCardBinding binding = Bindings.GetOrAdd(playedCard.Preview.GetType(), CreateBinding);
        AutoAnthonyValueSlot? amountSlot = operation.Values.FirstOrDefault(value => value.Id is "amount" or "count");
        int fallback = amountSlot == null ? 1 : checked(amountSlot.BaseValue + amountSlot.Offset);
        int amount = Convert.ToInt32(binding.RuntimeSpecValue.Invoke(null,
            [playedCard.Preview, operation.Index, amountSlot?.Id ?? "amount", fallback]));
        int selectionCount = Math.Min(Math.Max(0, amount), options.Count);
        if (selectionCount == 0)
            return null;

        return new CardChoiceSpec(
            PlanChoiceEffect.ModDefined,
            PileType.Discard,
            selectionCount,
            selectionCount,
            options,
            sourceCards,
            ReplacementValue: 0d,
            ContextId: $"autoanthony:discard-shoot:{operation.Index}");
    }

    private static bool ApplyCardChoice(
        CombatPredictionSimulator simulator,
        SimulatedCombatState combat,
        PredictedCard playedCard,
        PlanCardChoice choice)
    {
        CardChoiceSpec spec = GetCardChoiceSpec(simulator, playedCard)
            ?? throw ForUnsupported(playedCard.Preview, "discardshoottohand choice has no live candidates");
        IReadOnlyList<PredictedCard> selected = CardChoiceSupport.ResolveStandaloneChoice(
            simulator, choice, spec.Options, choice.Cards.Count, PileType.Discard);
        simulator.History.CardsSelected(selected);
        simulator.AddToPile(selected, PileType.Hand);
        return !simulator.HasPendingChoice;
    }

    private static void AfterArrowShot(CardModel card, ArrowMirrorContext context)
    {
        if (card.Owner != context.Player || context.Arrow == null)
            return;
        PredictedCard? predicted = context.State.GetPlayerCombatState(card.Owner).FindCard(card);
        if (predicted?.GetPile(context.State)?.Type != PileType.Discard)
            return;

        IReadOnlyList<AutoAnthonyOperation> operations = AutoAnthonyOperationReader.Read(card);
        AutoAnthonyOperation[] triggers = operations
            .Where(operation => operation.Template == "F:WhileDiscardArrowShot")
            .ToArray();
        if (triggers.Length == 0)
            return;
        throw ForUnsupported(card, DescribeLifecycleChildren(operations, triggers));
    }

    private static void AfterArrowDislodged(CardModel card, ArrowMirrorContext context)
    {
        if (context.Impaled?.Applier != card.Owner.Creature || context.Source?.References(card) != true)
            return;
        IReadOnlyList<AutoAnthonyOperation> operations = AutoAnthonyOperationReader.Read(card);
        AutoAnthonyOperation[] triggers = operations
            .Where(operation => operation.Template == "F:WhenThisDislodgesArrow")
            .ToArray();
        if (triggers.Length == 0)
            return;
        throw ForUnsupported(card, DescribeLifecycleChildren(operations, triggers));
    }

    private static string DescribeLifecycleChildren(
        IReadOnlyList<AutoAnthonyOperation> operations,
        IReadOnlyList<AutoAnthonyOperation> triggers)
        => "active arrow lifecycle trigger: " + string.Join("; ", triggers.Select(trigger =>
            $"{trigger.Template}#{trigger.Index} => " + string.Join(",", operations
                .Where(operation => operation.TriggerIndex == trigger.Index)
                .Select(operation => $"{operation.Template}/{operation.Scope}/{operation.Opcode}/{operation.Variant}"))));

    private static void BeforeHandDraw(AbstractModel model, BeforeHandDrawMirrorContext context)
    {
        if (model is not CardModel card || card.Owner != context.Player)
            return;
        if (AutoAnthonyOperationReader.Read(card).Any(operation => operation.Template == "CL:ReturnThisToHand"))
            context.Branch.ApplyReturningCardBeforeHandDraw(context.Simulator, context.Player, context.Choices, card);
    }

    private static decimal ModifyEnergyCostInCombat(
        CardModel card,
        ModifyEnergyCostInCombatMirrorContext context)
    {
        if (!context.Card.References(card))
            return context.Cost;
        AutoAnthonyOperation? operation = AutoAnthonyOperationReader.Read(card)
            .FirstOrDefault(candidate => candidate.Template == "F:CostIfWahKi");
        if (operation == null)
            return context.Cost;

        SimulatedCombatState combat = (SimulatedCombatState)context.CombatState;
        if (!combat.PlayedMelody(card.Owner, CardTag.Wah)
            && !combat.PlayedMelody(card.Owner, CardTag.Ki))
            return context.Cost;

        ChaosCardBinding binding = Bindings.GetOrAdd(card.GetType(), CreateBinding);
        AutoAnthonyValueSlot? slot = operation.Values.FirstOrDefault(value => value.Id == "amount");
        if (slot == null)
            throw ForUnsupported(card, "CostIfWahKi has no structured amount slot");
        int amount = Convert.ToInt32(binding.RuntimeSpecValue.Invoke(null,
            [card, operation.Index, slot.Id, checked(slot.BaseValue + slot.Offset)]));
        return Math.Max(0m, context.Cost - amount);
    }

    private static DynamicVar? FindOperationVariable(CardModel card, ChaosCardBinding binding, int index)
    {
        object operation = OperationAt(card, index);
        string name = (string)binding.OperationName.Invoke(null, [operation, index])!;
        return card.DynamicVars.TryGetValue(name, out DynamicVar? value) ? value : null;
    }

    private static object OperationAt(CardModel card, int index)
    {
        object generated = RequiredProperty(card, "Generated");
        var operations = (IEnumerable)RequiredProperty(generated, "Operations");
        return operations.Cast<object>().ElementAt(index);
    }

    private static Type RequireType(CardModel card, string name)
        => AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(name, false))
            .FirstOrDefault(type => type != null)
            ?? throw new PredictionUnsupportedException($"AutoAnthony type {name} is unavailable for {card.GetType().FullName}.");

    private static object RequiredProperty(object target, string name)
        => target.GetType().GetProperty(name, Members)?.GetValue(target)
            ?? throw new PredictionUnsupportedException($"AutoAnthony runtime is missing {target.GetType().FullName}.{name}.");

    private static object InvokeStatic(Type type, string name, object?[] arguments)
    {
        MethodInfo method = type.GetMethods(Members).SingleOrDefault(candidate =>
            candidate.Name == name && candidate.GetParameters().Length == arguments.Length)
            ?? throw new MissingMethodException(type.FullName, name);
        return method.Invoke(null, arguments)
            ?? throw new InvalidOperationException($"AutoAnthony {name} returned null.");
    }

    private static NotSupportedException ForUnsupported(CardModel card, string reason)
        => PredictionUnsupportedException.ForContent(
            $"AutoAnthony generated card {card.Id.Entry}: {reason}.",
            card.GetType());
}
