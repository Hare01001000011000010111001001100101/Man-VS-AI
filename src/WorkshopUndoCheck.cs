using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireDuel;

public static partial class DuelMod
{
    private static readonly string? WorkshopUndo = System.Environment.GetEnvironmentVariable("STS2_DUEL_WORKSHOP_UNDO");
    private static int workshopStep;
    private static int workshopBlock;
    private static int workshopWorker;
    private static ulong workshopDeadline;
    private static ulong workshopActionAt;
    private static RunState? workshopOriginalRun;
    private static (object Decision, int Row, string Action, int Delay, ulong Started)? pendingTimingProbe;

    private static bool CheckWorkshopUndo()
    {
        if (WorkshopUndo is not ("UndoAndRestart" or "UndoAndRedo" or "Superfast" or "Installed" or "Timing" or "RestartTravel")) return false;
        if (workshopStep == 5) return true;
        if (workshopDeadline == 0)
            workshopDeadline = Time.GetTicksMsec() + (WorkshopUndo switch
            {
                "Timing" => 120_000u,
                "Installed" => 75_000u,
                _ => 35_000u,
            });
        if (Time.GetTicksMsec() > workshopDeadline)
        {
            int failedStep = workshopStep;
            workshopStep = 5;
            throw new InvalidOperationException($"{WorkshopUndo} timed out at test step {failedStep}.");
        }
        var manager = RunManager.Instance;
        if (WorkshopUndo == "RestartTravel") return CheckRestartTravel();
        if (workshopStep == 0 && !CombatManager.Instance.IsInProgress)
        {
            if (!demoMapChosen) demoMapChosen = EnterFirstTestCombat();
            return true;
        }
        if (WorkshopUndo == "Timing") return CheckAiTimingProbe();
        if (workshopStep > 0 && (self.Phase != Phase.Playing || result != Result.Pending || worker?.Process.Id != workshopWorker))
            throw new InvalidOperationException("Rewinding ended the duel or replaced the AI worker.");
        if (manager.DebugOnlyGetState() is not { } run || !CombatManager.Instance.IsInProgress ||
            manager.ActionExecutor.IsRunning || !manager.ActionQueueSet.IsEmpty || game.Transition.InTransition)
            return true;
        var player = run.Players[0];
        var hand = player.PlayerCombatState.Hand.Cards;
        int block = player.Creature.Block;
        if (WorkshopUndo == "Installed")
        {
            if (workshopActionAt > 0)
            {
                if (Time.GetTicksMsec() < workshopActionAt) return true;
                if (workshopStep == 0)
                {
                    SaveCheckImage("06-ai-action-delays");
                    hud!.AdvicePanel!.VerifyAdviceTab();
                    workshopWorker = worker!.Process.Id;
                    workshopStep = 1;
                    workshopActionAt = Time.GetTicksMsec() + 650;
                    return true;
                }
                SaveCheckImage("07-advice-tab");
                workshopStep = 5;
                GD.Print("[SpireDuel] Workshop test passed: Installed");
                return true;
            }
            if (peer.Floor != self.Floor || peer.Floor < 1) return true;
            var expected = (System.Environment.GetEnvironmentVariable("STS2_DUEL_EXPECT_MODS") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries);
            var loaded = ModManager.GetLoadedMods().Select(mod => mod.manifest?.id).ToHashSet();
            using var stream = new FileStream(Path.Combine(folder, "ai", "game.log"), FileMode.Open,
                System.IO.FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            string workerLog = reader.ReadToEnd();
            foreach (string id in expected)
            {
                bool aiLoaded = workerLog.Split('\n').Any(line => line.Contains("Finished mod initialization") && line.Contains($"({id})")) ||
                    workerLog.Split('\n').Any(line => line.Contains("Loaded PCK") && line.Contains(id));
                GD.Print($"[SpireDuel] Workshop {id}: host={loaded.Contains(id)}, AI={aiLoaded}");
            }
            GD.Print($"[SpireDuel] Workshop host speed: {ReadInstalledSpeed():F1}");
            SaveCheckImage("05-installed-mods-combat");
            hud!.Settings!.EmitSignal(Button.SignalName.Pressed);
            hud.AdvicePanel!.VerifyAiTiming();
            workshopActionAt = Time.GetTicksMsec() + 650;
            return true;
        }
        if (WorkshopUndo == "Superfast")
        {
            if (peer.Floor != self.Floor || peer.Floor < 1) return true;
            string mods = Path.Combine(ReadRuntimeRoot(), "game", "mods", "SpireDuel-companions");
            var copiedConfig = Directory.GetFiles(mods, "Sts2Speed.config.json", SearchOption.AllDirectories).Single();
            using var config = System.Text.Json.JsonDocument.Parse(File.ReadAllText(copiedConfig));
            if (config.RootElement.GetProperty("baseSpeed").GetDouble() != 2.5)
                throw new InvalidOperationException("The AI speed mod did not receive the player's custom multiplier.");
            workshopStep = 5;
            SaveCheckImage("05-external-speed");
            GD.Print("[SpireDuel] Workshop test passed: Superfast");
            return true;
        }
        string type = WorkshopUndo == "UndoAndRestart" ? "UndoAndRestartCode.UndoRedoManager" : "UndoAndRedo.RewindEngine";
        switch (workshopStep)
        {
            case 0:
                if (peer.Floor != self.Floor) return true;
                if (workshopActionAt == 0) workshopActionAt = Time.GetTicksMsec() + 1100;
                if (Time.GetTicksMsec() < workshopActionAt) return true;
                var card = hand.FirstOrDefault(card => card.TargetType == TargetType.Self &&
                    card.Id.Entry.StartsWith("DEFEND", StringComparison.Ordinal) && card.CanPlayTargeting(null));
                if (card == null) return true;
                workshopBlock = block;
                workshopWorker = worker!.Process.Id;
                workshopOriginalRun = run;
                if (card.TryManualPlay(null)) workshopStep++;
                break;
            case 1:
                if (block <= workshopBlock) return true;
                if (InvokeWorkshopAction(type, WorkshopUndo == "UndoAndRedo" ? "RequestUndo" : "HandleUndoKey"))
                {
                    workshopStep++;
                    workshopActionAt = Time.GetTicksMsec() + 1200;
                }
                break;
            case 2:
                if (Time.GetTicksMsec() < workshopActionAt) return true;
                if (block != workshopBlock)
                {
                    InvokeWorkshopAction(type, WorkshopUndo == "UndoAndRedo" ? "RequestUndo" : "HandleUndoKey");
                    workshopActionAt = Time.GetTicksMsec() + 1200;
                    return true;
                }
                if (InvokeWorkshopAction(type, WorkshopUndo == "UndoAndRedo" ? "RequestRedo" : "HandleRedoKey"))
                {
                    workshopStep++;
                    workshopActionAt = Time.GetTicksMsec() + 1200;
                }
                break;
            case 3:
                if (Time.GetTicksMsec() < workshopActionAt) return true;
                if (block <= workshopBlock)
                {
                    InvokeWorkshopAction(type, WorkshopUndo == "UndoAndRedo" ? "RequestRedo" : "HandleRedoKey");
                    workshopActionAt = Time.GetTicksMsec() + 1200;
                    return true;
                }
                GD.Print($"[SpireDuel] Workshop {WorkshopUndo}: play, undo and redo restored block and kept the same AI worker");
                if (WorkshopUndo == "UndoAndRedo")
                {
                    workshopStep = 5;
                    break;
                }
                if (InvokeWorkshopAction("UndoAndRestartCode.FloorRestartService", "HandleQuickRestartKey")) workshopStep++;
                break;
            case 4:
                if (ReferenceEquals(run, workshopOriginalRun)) return true;
                GD.Print($"[SpireDuel] Workshop {WorkshopUndo}: floor restart kept the same AI worker");
                workshopStep = 5;
                break;
        }
        if (workshopStep == 5)
        {
            SaveCheckImage("05-workshop-undo");
            GD.Print($"[SpireDuel] Workshop test passed: {WorkshopUndo}");
        }
        return true;
    }

    private static bool CheckRestartTravel()
    {
        if (workshopStep == 0)
        {
            if (NRun.Instance?.EventRoom?.Layout.OptionButtons.All(button => !button.IsEnabled) != false ||
                game.Transition.InTransition || worker == null) return true;
            workshopOriginalRun = trackedRun;
            workshopWorker = worker.Process.Id;
            workshopBlock = self.Floor;
            if (InvokeWorkshopAction("UndoAndRestartCode.FloorRestartService", "HandleQuickRestartKey")) workshopStep = 1;
            return true;
        }
        if (worker?.Process.Id != workshopWorker || self.Phase != Phase.Playing || result != Result.Pending)
            throw new InvalidOperationException("Restarting the event stopped the duel or replaced the AI.");
        if (workshopStep == 2)
        {
            if (self.Floor <= workshopBlock || game.Transition.InTransition) return true;
            workshopStep = 5;
            SaveCheckImage("06-map-travel-after-floor-restart");
            GD.Print($"[SpireDuel] Workshop restart travel passed: {workshopBlock} -> {self.Floor}, same AI worker");
            return true;
        }
        if (ReferenceEquals(workshopOriginalRun, trackedRun) || game.Transition.InTransition) return true;
        var map = NMapScreen.Instance;
        if (map is { IsOpen: true, IsTravelEnabled: true, IsTraveling: false })
        {
            var point = DescendantMapPoints(map).FirstOrDefault(point => point.IsEnabled);
            if (point == null) return true;
            map.OnMapPointSelectedLocally(point);
            workshopStep = 2;
        }
        else
        {
            var option = NRun.Instance?.EventRoom?.Layout.OptionButtons.FirstOrDefault(button => button.IsVisibleInTree() &&
                button.IsEnabled && !button.IsQueuedForDeletion() && button.Option != null);
            option?.ForceClick();
        }
        return true;
    }

    private static bool CheckAiTimingProbe()
    {
        bool Measured(string action, int delay) => File.Exists(Path.Combine(folder, $"timing-{action}-{delay}.txt"));
        if (workshopStep == 0 && Measured("map", 1000) && Measured("card", 500) && Measured("turn", 500))
        {
            workshopWorker = worker!.Process.Id;
            hud!.Settings!.EmitSignal(Button.SignalName.Pressed);
            hud.AdvicePanel!.SetTimingProbeValues();
            workshopStep = 1;
        }
        if (workshopStep == 1 && Measured("card", 1100) && Measured("turn", 1250))
        {
            if (worker?.Process.Id != workshopWorker) throw new InvalidOperationException("Changing delays restarted the worker.");
            SaveCheckImage("06-live-ai-delays");
            workshopStep = 5;
            GD.Print("[SpireDuel] Timing probe passed: default and live AI delays");
        }
        return true;
    }

    private static void InstallAiTimingProbe(Type autoplay)
    {
        var record = Patch(nameof(RecordPlannedAiDelay));
        record.priority = Priority.Last;
        harmony.Patch(AccessTools.Method(autoplay, "ComputeDelayMs"), postfix: record);
        var assist = autoplay.Assembly.GetType("SpireAdvisor.Game.Assist", throwOnError: true)!;
        harmony.Patch(AccessTools.Method(assist, "Apply"), prefix: Patch(nameof(RecordElapsedAiDelay)));
    }

    private static void RecordPlannedAiDelay(object __0, int __1, int __result)
    {
        var decision = Traverse.Create(__0);
        string? kind = decision.Field("Kind").GetValue()?.ToString();
        if (kind is not ("Combat" or "Map")) return;
        var actions = (System.Collections.IEnumerable)decision.Field("Actions").GetValue();
        var action = Traverse.Create(actions.Cast<object>().ElementAt(__1));
        string? verb = action.Field("Verb").GetValue()?.ToString();
        string label = kind == "Map" ? "map" : verb == "EndTurn" ? "turn" : "card";
        pendingTimingProbe = (__0, __1, label, __result, Time.GetTicksMsec());
    }

    private static void RecordElapsedAiDelay(object __0, int __1)
    {
        if (pendingTimingProbe is not { } plan || !ReferenceEquals(plan.Decision, __0) || plan.Row != __1) return;
        pendingTimingProbe = null;
        ulong elapsed = Time.GetTicksMsec() - plan.Started;
        if (elapsed + 25 < (ulong)plan.Delay) return;
        string marker = Path.Combine(folder, $"timing-{plan.Action}-{plan.Delay}.txt");
        if (File.Exists(marker)) return;
        string measurement = $"[SpireDuel] {plan.Action}: planned {plan.Delay} ms, executed after {elapsed} ms";
        GD.Print(measurement);
        File.WriteAllText(marker, measurement);
    }

    private static bool InvokeWorkshopAction(string typeName, string method)
    {
        var callback = AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(typeName))
            .FirstOrDefault(type => type != null)?.GetMethod(method, BindingFlags.Static | BindingFlags.Public)
            ?? throw new InvalidOperationException($"Workshop action unavailable: {typeName}.{method}");
        return callback.Invoke(null, null) is not false;
    }

    private static void ConfigureInstalledSpeed()
    {
        var settingsType = WorkshopType("STS2QuickAnimationMode.Utils.SpeedSettings");
        var storeType = WorkshopType("STS2QuickAnimationMode.Data.ModDataStore");
        var settings = storeType?.GetMethod("Get")?.MakeGenericMethod(settingsType!).Invoke(null, ["settings"]);
        if (settings == null) return;
        settingsType!.GetProperty("SpeedMultiplier")!.SetValue(settings, 1.7f);
        storeType!.GetMethod("Save")!.Invoke(null, ["settings"]);
    }

    private static float ReadInstalledSpeed() =>
        WorkshopType("STS2QuickAnimationMode.Utils.SpeedManager")?.GetProperty("CurrentMultiplier")?.GetValue(null) is float speed
            ? speed : -1;

    private static Type? WorkshopType(string name) => AppDomain.CurrentDomain.GetAssemblies()
        .Select(assembly => assembly.GetType(name)).FirstOrDefault(type => type != null);
}
