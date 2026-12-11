using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using Environment = System.Environment;

namespace SpireDuel;

public static partial class DuelMod
{
    private sealed record ReplayCheckpoint(int Floor, string Encounter, string Run);

    private static bool IsReplayWorker => Environment.GetEnvironmentVariable("STS2_DUEL_REPLAY_ROLE") == "watch";
    private static ReplayCheckpoint? entranceSave;
    private static CombatRoom? entranceRoom;
    private static DuelResultPanel? resultPanel;
    private static DuelReviewPanel? reviewPanel;
    private static NGameOverScreen? nativeGameOver;
    private static bool nativeSummaryOpened;
    private static string? replayFolder;
    private static string replayCaption = "";
    private static bool replayActive;

    private static void InstallReplayHooks()
    {
        if (nativeHost)
        {
            harmony.Patch(AccessTools.Method(typeof(NGameOverScreen), nameof(NGameOverScreen._Ready)),
                postfix: Patch(nameof(AfterNativeGameOverReady)));
            harmony.Patch(AccessTools.Method(typeof(NGameOverScreen), "OpenSummaryScreen"),
                prefix: Patch(nameof(BeforeNativeSummary)));
            harmony.Patch(AccessTools.Method(typeof(NGameOverScreen), "OnMainMenuButtonPressed"),
                prefix: Patch(nameof(BeforeRestoredScoreMenu)));
            harmony.Patch(AccessTools.Method(typeof(NGameOverScreen), nameof(NGameOverScreen.AfterOverlayClosed)),
                prefix: Patch(nameof(BeforeScoreOverlayClosed)));
        }
        if (IsReplayWorker)
        {
            CombatManager.Instance.CombatWon += OnReplayWon;
            harmony.Patch(AccessTools.Method(typeof(NGame), "LoadMainMenu"),
                prefix: Patch(nameof(BeforeReplayMainMenu)));
        }
        else
        {
            harmony.Patch(AccessTools.Method(typeof(RunManager), "EnterRoomInternal"),
                prefix: Patch(nameof(BeforeReplayableRoom)));
            CombatManager.Instance.CombatWon += RememberClearedCombat;
        }
    }

    private static CombatRoom? clearedCombat;

    private static void RememberClearedCombat(CombatRoom room)
    {
        if (IsManualReplay && ReferenceEquals(manualRun?.CurrentRoom, room))
        {
            FinishManualReplay(Phase.Cleared);
            return;
        }
        if (started && self.Phase == Phase.Playing && ReferenceEquals(trackedRun?.CurrentRoom, room))
            clearedCombat = room;
    }

    private static void AfterNativeGameOverReady(NGameOverScreen __instance)
    {
        if (!started || folder.Length == 0) return;
        if (IsManualReplay)
        {
            manualGameOver = __instance;
            return;
        }
        nativeGameOver = __instance;
        nativeSummaryOpened = false;
    }

    private static bool BeforeNativeSummary(NGameOverScreen __instance)
    {
        if (IsManualReplay && ReferenceEquals(manualGameOver, __instance))
        {
            ReturnFromManualReplay();
            return false;
        }
        if (ReferenceEquals(nativeGameOver, __instance))
        {
            nativeSummaryOpened = true;
            adviceGuide?.Show(false);
        }
        return true;
    }

    private static bool BeforeRestoredScoreMenu(NGameOverScreen __instance)
    {
        if (manualStage != ManualReplayStage.Results || !ReferenceEquals(__instance, nativeGameOver)) return true;
        _ = ReturnToMenuAsync();
        return false;
    }

    private static bool BeforeScoreOverlayClosed(NGameOverScreen __instance)
    {
        if (manualStage != ManualReplayStage.Loading || !ReferenceEquals(__instance, nativeGameOver)) return true;
        __instance.GetParent()?.RemoveChild(__instance);
        return false;
    }

    private static void BeforeReplayableRoom(RunManager __instance, AbstractRoom room)
    {
        if (!started || self.Phase != Phase.Playing || trackedRun == null ||
            !ReferenceEquals(__instance.DebugOnlyGetState(), trackedRun)) return;
        if (room is not CombatRoom combat || combat.IsPreFinished)
        {
            entranceSave = null;
            entranceRoom = null;
            return;
        }
        try
        {
            // Capture before room-entry hooks or combat RNG advance. Explicitly restore
            // this encounter so event fights don't have to re-run the originating event.
            var save = __instance.ToSave(null);
            save.PreFinishedRoom = new SerializableRoom
            {
                RoomType = combat.RoomType,
                EncounterId = combat.Encounter.Id,
                EncounterState = combat.Encounter.SaveCustomState(),
                GoldProportion = combat.GoldProportion,
            };
            entranceSave = new ReplayCheckpoint(trackedRun.TotalFloor, combat.Encounter.Id.ToString(),
                JsonSerializationUtility.ToJson(save));
            entranceRoom = combat;
        }
        catch (Exception error)
        {
            entranceSave = null;
            entranceRoom = null;
            GD.PushWarning($"[SpireDuel] Could not capture the combat entrance: {error.Message}");
        }
    }

    private static string DefeatFile(string match, string side) => Path.Combine(match, $"{side}-defeat.json");

    private static void SaveDefeatCheckpoint()
    {
        if (entranceSave is not { } checkpoint || !ReferenceEquals(entranceRoom, trackedRun?.CurrentRoom) ||
            checkpoint.Floor != self.Floor) return;
        try
        {
            var destination = DefeatFile(folder, own);
            File.WriteAllText(destination + ".tmp", JsonSerializer.Serialize(checkpoint));
            File.Move(destination + ".tmp", destination, overwrite: true);
            GD.Print($"[SpireDuel] {own} defeat checkpoint: floor {checkpoint.Floor}, {checkpoint.Encounter}");
        }
        catch (IOException error) { GD.PushWarning($"[SpireDuel] Could not save the defeated combat: {error.Message}"); }
        catch (UnauthorizedAccessException error) { GD.PushWarning($"[SpireDuel] Could not save the defeated combat: {error.Message}"); }
    }

    private static void RenderDuelResult()
    {
        if (!nativeHost || hud == null || IsManualReplay || !nativeSummaryOpened ||
            !GodotObject.IsInstanceValid(nativeGameOver)) return;
        if (self.Phase is not (Phase.Defeated or Phase.Cleared or Phase.Cancelled)) return;
        var summary = nativeGameOver!.GetNode<Control>("%RunSummaryContainer");
        if (!summary.Visible) return;
        if (review != null) reviewPanel ??= new DuelReviewPanel(nativeGameOver, review);
        if (result is not (Result.Human or Result.Ai or Result.Draw)) return;
        if (resultPanel == null)
        {
            hud.Show(false);
            if (dock is { IsOpen: true }) dock.Toggle();
            resultPanel = new DuelResultPanel(nativeGameOver, () => StartDeathReplay(watch: true),
                () => StartDeathReplay(watch: false));
        }
        int? myDeath = self.Phase == Phase.Defeated && File.Exists(DefeatFile(folder, "human")) ? self.Floor : null;
        int? aiDeath = peer.Phase == Phase.Defeated && File.Exists(DefeatFile(folder, "ai")) ? peer.Floor : null;
        bool summaryReady = nativeGameOver.GetNode<MegaCrit.Sts2.Core.Nodes.GodotExtensions.NButton>("%MainMenuButton").IsEnabled;
        resultPanel.Render(DuelRules.ResultLabel(result, self, peer), ResultLine(self), ResultLine(peer),
            replayCaption, myDeath, aiDeath, replayActive || !summaryReady);
    }

    private static string ResultLine(Progress progress)
    {
        string points = progress.Score is int score ? DuelText.Get("   ·   {0:N0}점", "   ·   {0:N0} pts", "   ·   {0:N0} 分", score) : "";
        return DuelText.Get("{0}층 클리어{1}", "Floors cleared: {0}{1}", "已通过 {0} 层{1}", Math.Max(0, progress.Cleared), points);
    }

    private static void StartDeathReplay(bool watch)
    {
        if (replayActive || IsManualReplay || !nativeHost || result is not (Result.Human or Result.Ai or Result.Draw)) return;
        string source = DefeatFile(folder, watch ? "human" : "ai");
        if (!File.Exists(source)) return;
        if (!watch)
        {
            _ = StartManualReplay(source);
            return;
        }
        Process? process = null;
        CaptureParkingWindow? parking = null;
        SpectatorDock? replayDock = null;
        try
        {
            string attempt = Path.Combine(folder, "replays", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(attempt);
            File.Copy(source, Path.Combine(attempt, "checkpoint.json"));
            SaveWorkerProfile(attempt);
            StopNativeWorker();
            parking = new CaptureParkingWindow();
            replayDock = new SpectatorDock(tree, attempt, DuelText.Get("이 층 AI 재도전", "AI Combat Retry", "AI 战斗重试"));
            process = CreateLauncher(ReadRuntimeRoot(), Path.Combine(attempt, "worker.log"),
                "-NativeMatch", attempt, "-ParentWindow", parking.Handle.ToInt64().ToString(),
                "-DeathReplay", "watch");
            StartLauncher(process);
            worker = new NativeWorker(attempt, process, parking);
            dock = replayDock;
            replayFolder = attempt;
            replayActive = true;
            replayCaption = DuelText.Get("AI 재도전 준비 중…", "Preparing AI retry…", "正在准备 AI 重试…");
            replayDock.Toggle();
            GD.Print($"[SpireDuel] Started AI death replay {attempt}");
        }
        catch (Exception error)
        {
            replayDock?.Dispose();
            parking?.Dispose();
            process?.Dispose();
            replayActive = false;
            replayCaption = DuelText.Get("재도전 창을 열지 못했습니다.", "Could not open the retry window.", "无法打开重试窗口。");
            GD.PushWarning($"[SpireDuel] {error}");
        }
        Render();
    }

    private static void UpdateDeathReplay()
    {
        if (replayFolder == null) return;
        try
        {
            var path = Path.Combine(replayFolder, "ai.json");
            if (replayActive && File.Exists(path) && JsonSerializer.Deserialize<Progress>(File.ReadAllText(path)) is { } state)
            {
                if (state.Phase == Phase.Playing)
                    replayCaption = DuelText.Get("{0}층 재도전 중", "Retrying floor {0}", "正在重试第 {0} 层", state.Floor);
                else if (state.Phase is Phase.Cleared or Phase.Defeated or Phase.Error or Phase.Cancelled)
                {
                    replayActive = false;
                    replayCaption = state.Phase switch
                    {
                        Phase.Cleared => DuelText.Get("{0}층 재도전 성공", "Floor {0} retry cleared", "第 {0} 层重试成功", state.Floor),
                        Phase.Defeated => DuelText.Get("{0}층 재도전 실패", "Floor {0} retry failed", "第 {0} 层重试失败", state.Floor),
                        _ => DuelText.Get("재도전 종료", "Retry finished", "重试结束"),
                    };
                    GD.Print($"[SpireDuel] Death replay ended without changing the duel result: {state.Phase}");
                }
            }
        }
        catch (IOException) { }
        catch (JsonException) { }
        if (worker?.Process.HasExited == true)
        {
            StopNativeWorker();
            if (replayActive)
            {
                replayCaption = DuelText.Get("재도전 창이 닫혔습니다.", "The retry window closed.", "重试窗口已关闭。");
                replayActive = false;
            }
        }
    }

    private static (ReplayCheckpoint Checkpoint, SerializableRun Save) ReadReplaySave(string path)
    {
        var checkpoint = JsonSerializer.Deserialize<ReplayCheckpoint>(File.ReadAllText(path));
        if (checkpoint == null) throw new InvalidDataException(DuelText.Get("재도전 기록을 읽을 수 없습니다.", "Could not read the combat retry checkpoint.", "无法读取战斗重试记录。"));
        var read = JsonSerializationUtility.FromJson<SerializableRun>(checkpoint.Run);
        if (!read.Success || read.SaveData is not { PreFinishedRoom.IsPreFinished: false } save)
            throw new InvalidDataException(DuelText.Get("전투 시작 기록을 복원할 수 없습니다.", "Could not restore the start of combat.", "无法恢复战斗初始状态。"));
        return (checkpoint, save);
    }

    private static void VerifyReplayCombat(RunState run, ReplayCheckpoint checkpoint)
    {
        if (run.TotalFloor != checkpoint.Floor || run.CurrentRoom is not CombatRoom combat ||
            combat.Encounter.Id.ToString() != checkpoint.Encounter)
            throw new InvalidDataException(DuelText.Get("재도전 전투가 원래 전투와 일치하지 않습니다.", "The retried encounter does not match the original.", "重试战斗与原战斗不一致。"));
    }

    private static void DisableReplaySaving(RunManager manager)
    {
        AccessTools.PropertySetter(typeof(RunManager), nameof(RunManager.ShouldSave)).Invoke(manager, new object[] { false });
        SaveManager.Instance.DeleteCurrentRun();
    }

    private static async Task LoadDeathReplay()
    {
        var (checkpoint, save) = ReadReplaySave(Path.Combine(folder, "checkpoint.json"));
        var run = RunState.FromSerializable(save);
        var manager = RunManager.Instance;
        SaveManager.Instance.SetFtuesEnabled(false);
        await manager.SetUpSavedSingleplayer(run, save);
        DisableReplaySaving(manager);
        trackedRun = run;
        await game.LoadRun(run, save.PreFinishedRoom);
        VerifyReplayCombat(run, checkpoint);
        started = true;
        self = new Progress(Phase.Playing);
        ObserveRun();
        Publish();
        GD.Print($"[SpireDuel] Replay loaded: floor {run.TotalFloor}, {checkpoint.Encounter}, " +
            $"entry HP {save.Players[0].CurrentHp}, deck {save.Players[0].Deck.Count}");
    }

    private static bool BeforeReplayMainMenu()
    {
        if (!started) return true;
        tree.Quit();
        return false;
    }

    private static void OnReplayWon(CombatRoom room)
    {
        if (started && self.Phase == Phase.Playing && ReferenceEquals(room, trackedRun?.CurrentRoom))
            FinishDeathReplay(Phase.Cleared);
    }

    private static void FinishDeathReplay(Phase phase)
    {
        if (self.Phase != Phase.Playing) return;
        ObserveRun();
        self = self with { Phase = phase };
        if (phase == Phase.Cleared) MarkCleared();
        Publish();
        GD.Print($"[SpireDuel] AI replay ended at floor {self.Floor}: {phase}");
    }

    private static void ResetDeathReplay()
    {
        review?.Save();
        review = null;
        if (GodotObject.IsInstanceValid(reviewPanel?.Container)) reviewPanel!.Container.QueueFree();
        reviewPanel = null;
        resultPanel?.Remove();
        resultPanel = null;
        nativeGameOver = null;
        nativeSummaryOpened = false;
        clearedCombat = null;
        replayFolder = null;
        replayActive = false;
        replayCaption = "";
        entranceRoom = null;
        entranceSave = null;
    }
}
