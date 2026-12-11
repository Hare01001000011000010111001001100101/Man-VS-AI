using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using Environment = System.Environment;

namespace SpireDuel;

public static partial class DuelMod
{
    private sealed record ReplayInput(int Hand, string? Card, int Enemy);
    private sealed record ReplayEvent(string Kind, string State);
    private sealed record ReplayTrace(int Floor, string Encounter, string Outcome, int Hp, int Turn,
        int FrameCount, bool CombatScene, double LoadSeconds, double PlaySeconds, double PeakMiB,
        List<ReplayInput> Inputs, List<ReplayEvent> Events);

    private sealed class ReplaySelector(List<ReplayEvent> events) : ICardSelector
    {
        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            var selected = options.Take(minSelect).ToArray();
            events.Add(new ReplayEvent("Card selection", string.Join(",", selected.Select(card => card.Id.Entry))));
            return Task.FromResult<IEnumerable<CardModel>>(selected);
        }

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options,
            IReadOnlyList<CardRewardAlternative> alternatives) =>
            throw new InvalidOperationException("A combat-only trace cannot select a reward.");
    }

    private sealed class ReplayAdvisor : IDisposable
    {
        private readonly object frames;
        private readonly object scanner;
        private readonly object client;
        private readonly Type clientType;
        private readonly Type requestType;
        private readonly Type decisionType;
        private readonly object decision;
        private readonly object context;
        private readonly List<ReplayEvent> events;
        private readonly MethodInfo enumerate;
        private readonly MethodInfo encode;
        private readonly MethodInfo hash;
        private readonly int flags;
        private int step;
        private int previous = -1;

        internal ReplayAdvisor(string adapter, string vocab, int port, List<ReplayEvent> events)
        {
            var contextLoader = AssemblyLoadContext.GetLoadContext(typeof(DuelMod).Assembly)!;
            var assembly = contextLoader.LoadFromAssemblyPath(adapter);
            Type Type(string name) => assembly.GetType(name, throwOnError: true)!;
            object New(Type type, params object[] args) => Activator.CreateInstance(type, args)!;
            var frameType = Type("SpireAdvisor.Advisor.FrameSource");
            frames = New(frameType, vocab, "v0.115.0");
            scanner = New(Type("SpireAdvisor.Decisions.Scanner"), frames);
            encode = frameType.GetMethod("Encode")!;
            hash = frameType.GetMethod("ContentHash")!;
            flags = (int)frameType.GetField("Calc6r4ResetFlags")!.GetRawConstantValue()!;
            frameType.GetMethod("SetResetFlags")!.Invoke(frames, [flags]);
            decisionType = Type("SpireHost.Driver.Decision");
            decision = New(decisionType);
            context = New(Type("SpireHost.Driver.CombatContext"));
            enumerate = Type("SpireAdvisor.Decisions.CombatDecision").GetMethod("Enumerate")!;
            clientType = Type("SpireAdvisor.Net.AdvisorClient");
            requestType = Type("SpireAdvisor.Net.Request");
            client = New(clientType, "127.0.0.1", port);
            this.events = events;
        }

        internal async Task<ReplayInput> Choose(SceneTree tree, CombatManager combat, RunManager manager,
            Player player, IReadOnlyList<CardModel> hand, Creature[] enemies)
        {
            decisionType.GetMethod("Reset")!.Invoke(decision,
                [Enum.Parse(decisionType.GetField("Kind")!.FieldType, "Combat"), null, 0, 0, context]);
            object? episode = scanner.GetType().GetMethod("EnsureRunContext")!.Invoke(scanner, [false]);
            decisionType.GetField("Episode")!.SetValue(decision, episode);
            var readiness = enumerate.Invoke(null, [combat, manager, player, context, decision])?.ToString();
            if (readiness != "Ready")
                throw new InvalidOperationException($"SpireNet observation requested in state {readiness}.");
            decisionType.GetMethod("SealForTest")!.Invoke(decision, [false]);
            var actions = (System.Collections.IList)decisionType.GetField("Actions")!.GetValue(decision)!;
            int number = ++step;
            var request = Activator.CreateInstance(requestType)!;
            var frame = (byte[])encode.Invoke(frames, [decision, 1, number, 0])!;
            var header = (JsonObject)requestType.GetField("Header")!.GetValue(request)!;
            header["op"] = "infer";
            header["id"] = number;
            header["game"] = "floor-check-" + Environment.ProcessId;
            header["reset_flags"] = flags;
            header["game_mode"] = "standard";
            header["peek"] = false;
            header["prev_action"] = previous;
            if (number > 1) header["prev_step_id"] = number - 1;
            requestType.GetField("Frame")!.SetValue(request, frame);
            requestType.GetField("Serial")!.SetValue(request, (long)number);
            clientType.GetMethod("Post")!.Invoke(client, [request]);
            var timeout = Stopwatch.StartNew();
            JsonObject? response;
            do
            {
                if (timeout.Elapsed.TotalSeconds > 20) throw new TimeoutException("SpireNet reply timed out.");
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                response = clientType.GetMethod("TakeReply")!.Invoke(client, [0L]) as JsonObject;
            } while (response == null);
            if (response["ok"]?.GetValue<bool>() != true || response["actions"]?[0]?["row"] is not JsonValue row)
                throw new InvalidDataException($"SpireNet inference failed: {response}");
            previous = row.GetValue<int>();
            var chosen = actions[previous]!;
            var actionType = chosen.GetType();
            string verb = actionType.GetField("Verb")!.GetValue(chosen)!.ToString()!;
            double pwin = response["pwin"]!.GetValue<double>();
            events.Add(new ReplayEvent("SpireNet", FormattableString.Invariant(
                $"{hash.Invoke(null, [frame]):X16} row:{previous} {verb} pwin:{pwin:F6}")));
            if (verb == "EndTurn") return new ReplayInput(-1, null, -1);
            if (verb != "PlayCard") throw new InvalidDataException($"Unexpected AI action for the test deck: {verb}.");
            var source = actionType.GetField("Source")!.GetValue(chosen)!;
            var target = actionType.GetField("Target")!.GetValue(chosen)!;
            var card = (CardModel)source.GetType().GetField("Object")!.GetValue(source)!;
            var enemy = target.GetType().GetField("Object")!.GetValue(target) as Creature;
            int handIndex = hand.ToList().IndexOf(card);
            int enemyIndex = enemy == null ? -1 : Array.IndexOf(enemies, enemy);
            if (handIndex < 0 || (enemy != null && enemyIndex < 0))
                throw new InvalidDataException("SpireNet action does not refer to the current hand or enemies.");
            return new ReplayInput(handIndex, card.Id.Entry, enemyIndex);
        }

        public void Dispose() => ((IDisposable)client).Dispose();
    }

    private static async Task<bool> RunFloorEngineReplayCheck()
    {
        string? output = Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_TRACE");
        if (string.IsNullOrEmpty(output)) return false;
        string mode = Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_MODE") ?? "";
        bool engineOnly = mode.StartsWith("engine", StringComparison.Ordinal);
        bool aiInputs = mode.EndsWith("-ai", StringComparison.Ordinal);
        var timer = Stopwatch.StartNew();
        var process = Process.GetCurrentProcess();
        try
        {
            var (checkpoint, save) = ReadReplaySave(Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_FIXTURE")!);
            var run = RunState.FromSerializable(save);
            var manager = RunManager.Instance;
            var combat = CombatManager.Instance;
            var player = run.Players.Single();
            var initial = Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_REFERENCE");
            var expected = engineOnly && !aiInputs
                ? JsonSerializer.Deserialize<ReplayTrace>(File.ReadAllText(initial!))
                    ?? throw new InvalidDataException("Missing reference trace.")
                : null;
            List<ReplayInput> inputs = [];
            List<ReplayEvent> events = [];
            using var advisor = aiInputs ? new ReplayAdvisor(
                Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_ADAPTER")!,
                Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_VOCAB")!,
                int.Parse(Environment.GetEnvironmentVariable("STS2_DUEL_ENGINE_PORT")!), events) : null;
            string? outcome = null;
            int endTurn = 0;
            bool combatScene = false;
            int lastEnteredTurn = 0;
            int lastInputTurn = 0;
            int frames = 0;

            string State()
            {
                var state = combat.DebugOnlyGetState();
                return $"{state?.CurrentSide}/{state?.RoundNumber} HP:{player.Creature.CurrentHp} " +
                    $"Enemies:{string.Join(",", state?.Enemies.Select(enemy => $"{enemy.Monster.Id}:{enemy.Monster.NextMove?.Id}:{enemy.CurrentHp}:{enemy.Block}") ?? [])}\n" +
                    NetFullCombatState.FromRun(run, null);
            }

            combat.TurnStarted += state =>
            {
                if (state.CurrentSide == CombatSide.Player)
                    lastEnteredTurn = player.PlayerCombatState.TurnNumber;
                events.Add(new ReplayEvent($"{state.CurrentSide} turn", State()));
            };
            combat.History.Changed += () =>
            {
                switch (combat.History.Entries.LastOrDefault())
                {
                    case CardDrawnEntry draw:
                        events.Add(new ReplayEvent("Draw", draw.Card.Id.Entry));
                        break;
                    case MonsterPerformedMoveEntry move:
                        events.Add(new ReplayEvent("Monster move", move.Description));
                        break;
                    case DamageReceivedEntry damage:
                        events.Add(new ReplayEvent("Damage", damage.Description));
                        break;
                }
            };
            combat.CombatWon += _ => outcome = "Cleared";
            combat.CombatEnded += _ =>
            {
                outcome ??= player.Creature.IsDead ? "Defeated" : "Unexpected";
                events.Add(new ReplayEvent(outcome, State()));
            };
            await manager.SetUpSavedSingleplayer(run, save);
            SaveManager.Instance.SetFtuesEnabled(false);
            DisableReplaySaving(manager);
            using var selection = manager.CardSelectorStack.UseLocalSelector(new ReplaySelector(events));
            manager.ActionExecutor.AfterActionExecuted += action =>
                events.Add(new ReplayEvent(action.GetType().Name, State()));

            if (engineOnly)
            {
                TestMode.IsOn = true;
                NonInteractiveMode.AutoSlayerCheck = () => true;
                harmony.Patch(AccessTools.Method(typeof(CombatRoom), "StartCombat"),
                    prefix: Patch(nameof(StartTestCombatWithoutScene)));
                manager.Launch();
                await manager.GenerateMap();
                await manager.LoadIntoLatestMapCoord(AbstractRoom.FromSerializable(save.PreFinishedRoom, run));
            }
            else
            {
                await game.LoadRun(run, save.PreFinishedRoom);
            }
            VerifyReplayCombat(run, checkpoint);
            double loadSeconds = timer.Elapsed.TotalSeconds;
            bool hold = mode == "reference-loss";
            while (outcome == null)
            {
                if (timer.Elapsed.TotalSeconds > 95)
                    throw new TimeoutException($"Replay stalled after {inputs.Count} inputs, turn {lastEnteredTurn}.");
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                frames++;
                combatScene |= NCombatRoom.Instance != null;
                var state = combat.DebugOnlyGetState();
                if (!combat.IsInProgress || state?.CurrentSide != CombatSide.Player ||
                    manager.ActionExecutor.IsRunning || manager.ActionExecutor.IsPaused ||
                    combat.IsPlayerReadyToEndTurn(player) || lastEnteredTurn <= endTurn)
                    continue;
                var hand = player.PlayerCombatState.Hand.Cards;
                var enemies = state.Enemies.Where(enemy => !enemy.IsDead).ToArray();
                if (lastEnteredTurn != lastInputTurn)
                {
                    events.Add(new ReplayEvent("Ready to play", State()));
                    lastInputTurn = lastEnteredTurn;
                }
                var input = advisor != null ? await advisor.Choose(tree, combat, manager, player, hand, enemies)
                    : expected == null ? PickReferenceInput(hand, enemies, hold)
                    : inputs.Count < expected.Inputs.Count ? expected.Inputs[inputs.Count]
                    : throw new InvalidDataException("The replay needs an input after the recorded sequence ended.");
                if (input.Card == null)
                {
                    endTurn = lastEnteredTurn;
                    if (engineOnly)
                        manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(player, lastEnteredTurn));
                    else
                        NCombatRoom.Instance!.Ui.EndTurnButton.CallReleaseLogic();
                }
                else
                {
                    if (input.Hand >= hand.Count || hand[input.Hand].Id.Entry != input.Card ||
                        input.Enemy >= enemies.Length)
                        throw new InvalidDataException($"Recorded card or target unavailable at input {inputs.Count + 1}.");
                    var card = hand[input.Hand];
                    var target = input.Enemy < 0 ? null : enemies[input.Enemy];
                    if (!card.CanPlayTargeting(target))
                        throw new InvalidDataException($"Recorded card cannot be played at input {inputs.Count + 1}.");
                    if (engineOnly) manager.ActionQueueSynchronizer.RequestEnqueue(new PlayCardAction(card, target));
                    else if (!card.TryManualPlay(target)) throw new InvalidDataException("Reference card play was rejected.");
                }
                inputs.Add(input);
            }
            if (combatScene == engineOnly)
                throw new InvalidOperationException("The reference and combat-only runs did not follow their intended scene paths.");
            process.Refresh();
            var trace = new ReplayTrace(checkpoint.Floor, checkpoint.Encounter, outcome,
                player.Creature.CurrentHp, lastEnteredTurn, frames, combatScene, loadSeconds,
                timer.Elapsed.TotalSeconds - loadSeconds, process.PeakWorkingSet64 / 1048576.0, inputs, events);
            File.WriteAllText(output, JsonSerializer.Serialize(trace, new JsonSerializerOptions { WriteIndented = true }));
            GD.Print($"[SpireDuel] Combat trace saved: {mode}, {outcome}, {lastEnteredTurn} turns, {inputs.Count} inputs.");
            tree.Quit();
        }
        catch (Exception error)
        {
            File.WriteAllText(output + ".error.txt", error.ToString());
            GD.PushError(error.ToString());
            tree.Quit(1);
        }
        finally
        {
            process.Dispose();
        }
        return true;
    }

    private static ReplayInput PickReferenceInput(IReadOnlyList<CardModel> hand, Creature[] enemies, bool hold)
    {
        if (!hold)
        {
            foreach (int index in Enumerable.Range(0, hand.Count).OrderBy(index => hand[index].Type))
            {
                var card = hand[index];
                for (int enemy = 0; enemy < enemies.Length; enemy++)
                    if (card.CanPlayTargeting(enemies[enemy]))
                        return new ReplayInput(index, card.Id.Entry, enemy);
                if (card.CanPlayTargeting(null)) return new ReplayInput(index, card.Id.Entry, -1);
            }
        }
        return new ReplayInput(-1, null, -1);
    }

    private static bool StartTestCombatWithoutScene(CombatRoom __instance, IRunState? runState, ref Task __result)
    {
        __result = StartTestCombatModels(__instance, runState);
        return false;
    }

    private static async Task StartTestCombatModels(CombatRoom room, IRunState? runState)
    {
        var encounter = room.Encounter;
        var state = room.CombatState;
        if (!encounter.HaveMonstersBeenGenerated) encounter.GenerateMonstersWithSlots(state.RunState);
        foreach (var (monster, slot) in encounter.MonstersWithSlots)
        {
            monster.AssertMutable();
            state.AddCreature(state.CreateCreature(monster, CombatSide.Enemy, slot));
            state.RunState.CurrentMapPointHistoryEntry?.Rooms.Last().MonsterIds.Add(monster.Id);
        }
        CombatManager.Instance.SetUpCombat(state);
        if (runState != null) await Hook.AfterRoomEntered(runState, room);
        CombatManager.Instance.AfterCombatRoomLoaded();
    }
}
