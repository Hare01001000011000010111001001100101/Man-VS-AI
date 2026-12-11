using System;
using System.IO;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Environment = System.Environment;

namespace SpireDuel;

public static partial class DuelMod
{
    private static readonly string? deathCheckMode = Environment.GetEnvironmentVariable("STS2_DUEL_DEATH_CHECK");
    private static bool DeathCheck => deathCheckMode == "1" || DeathDemo;
    private static bool DeathDemo => deathCheckMode is "demo" or "forfeit";
    private static bool ForfeitCheck => deathCheckMode == "forfeit";
    private static readonly bool ScoreCheck = Environment.GetEnvironmentVariable("STS2_DUEL_SCORE_CHECK") == "1";
    private enum DeathCheckStage { None, Result, Score, Watch, Play, Final, ForfeitTravel, ForfeitCombat, ForfeitResult, Done }
    private static DeathCheckStage deathCheckStage;
    private static bool testApplied;
    private static bool liveReplayVerified;
    private static bool manualTestApplied;
    private static bool forfeitTestClearedFight;
    private static ulong manualScreenshotAt;

    private static void StartDeathExperimentCheck()
    {
        deathCheckStage = DeathCheckStage.Result;
        File.WriteAllText(Path.Combine(folder, "test-ai-death"), "");
        if (DeathDemo)
        {
            if (trackedRun?.CurrentRoom is not CombatRoom || trackedRun.TotalFloor != 2)
                throw new InvalidOperationException("The demo must start in the player's second-floor fight.");
            return;
        }
        var complete = new Progress(Phase.Cleared, 51, 51, Score: 1305);
        var less = complete with { Score = 1299 };
        var fall = new Progress(Phase.Defeated, 12, 11);
        if (DuelRules.ResultLabel(DuelRules.Resolve(complete, less), complete, less) != DuelText.Get("승리?", "Victory?", "胜利？") ||
            DuelRules.ResultLabel(DuelRules.Resolve(less, complete), less, complete) != DuelText.Get("패배?", "Defeat?", "失败？") ||
            DuelRules.ResultLabel(DuelRules.Resolve(complete, complete), complete, complete) != DuelText.Get("무승부", "Draw", "平局") ||
            DuelRules.Resolve(fall, fall with { Floor = 11, Cleared = 10 }) != Result.Human ||
            DuelRules.Resolve(fall, fall with { Floor = 13, Cleared = 12 }) != Result.Ai ||
            DuelRules.Resolve(fall, fall) != Result.Draw ||
            DuelRules.Resolve(fall with { Phase = Phase.Playing }, fall) != Result.Pending ||
            DuelRules.Resolve(fall with { Phase = Phase.Playing, Cleared = 12 }, fall) != Result.Human ||
            DuelRules.Resolve(fall with { Phase = Phase.Cancelled, Cleared = 12 }, fall) != Result.Human ||
            DuelRules.Resolve(fall with { Phase = Phase.Cancelled }, fall) != Result.Cancelled ||
            DuelRules.Resolve(fall, fall with { Phase = Phase.Playing, Cleared = 12 }) != Result.Ai ||
            !DuelRules.MayAdvance(false, fall with { Phase = Phase.Playing, Cleared = 12 }, fall, Result.Human) ||
            !DuelRules.MayAdvance(true, fall with { Phase = Phase.Playing, Floor = 11 }, fall, Result.Pending) ||
            DuelRules.MayAdvance(true, fall with { Phase = Phase.Playing, Floor = 12 }, fall, Result.Pending))
            throw new InvalidOperationException("Finish labels or floor and score comparisons failed.");
        GD.Print("[SpireDuel] Verified floor-based results and the exact win?, loss?, and draw labels on full clears");
        _ = CreatureCmd.Kill(trackedRun!.Players[0].Creature, force: true);
    }

    private static void CheckDeathExperiment()
    {
        switch (deathCheckStage)
        {
            case DeathCheckStage.Result:
                if (DeathDemo)
                {
                    if (peer.Phase != Phase.Defeated) return;
                    if (self.Phase != Phase.Playing || self.Hp <= 0 || self.Floor != 2 ||
                        peer.Floor != 2 || resultPanel?.IsOpen == true ||
                        !File.Exists(DefeatFile(folder, "ai")) || File.Exists(DefeatFile(folder, "human")))
                        throw new InvalidOperationException("Only the AI may die on floor 2 in the interactive demo.");
                    if (ForfeitCheck)
                    {
                        deathCheckStage = DeathCheckStage.ForfeitTravel;
                        nextNativeStep = Time.GetTicksMsec() + 800;
                        return;
                    }
                    deathCheckStage = DeathCheckStage.Done;
                    GD.Print("[SpireDuel] Interactive death replay demo ready: AI defeated on floor 2, player alive");
                    return;
                }
                if (result == Result.Pending) return;
                if (result != Result.Draw || !File.Exists(DefeatFile(folder, "human")) || !File.Exists(DefeatFile(folder, "ai")))
                    throw new InvalidOperationException("Same-floor combat deaths must be a draw with both combat checkpoints.");
                if (!OpenNativeScoreCheck()) return;
                deathCheckStage = DeathCheckStage.Score;
                break;
            case DeathCheckStage.Score:
                if (resultPanel is not { IsOpen: true, WatchRetry.Disabled: false }) return;
                VerifyNativeScoreRows();
                VerifyReviewPanel();
                GD.Print("[SpireDuel] Native Continue opened the game score breakdown alongside the duel result");
                SaveCheckImage("10-duel-result-draw");
                if (ScoreCheck)
                {
                    deathCheckStage = DeathCheckStage.Play;
                    resultPanel.PlayRetry.EmitSignal(Button.SignalName.Pressed);
                    break;
                }
                deathCheckStage = DeathCheckStage.Watch;
                resultPanel.WatchRetry.EmitSignal(Button.SignalName.Pressed);
                break;
            case DeathCheckStage.Watch:
                if (!liveReplayVerified && dock is { FramesShown: >= 3 })
                {
                    liveReplayVerified = true;
                    SaveCheckImage("11-ai-plays-my-floor");
                }
                if (replayActive) return;
                if (replayCaption.EndsWith(DuelText.Get("성공", "cleared", "成功"), StringComparison.Ordinal) && worker?.Process.HasExited == false &&
                    !File.Exists(Path.Combine(replayFolder!, "test-replay-stopped"))) return;
                if (!liveReplayVerified || !File.Exists(Path.Combine(replayFolder!, "test-replay-stopped")) ||
                    !replayCaption.EndsWith(DuelText.Get("성공", "cleared", "成功"), StringComparison.Ordinal))
                    throw new InvalidOperationException("The AI did not visibly clear the human combat and stop on that floor.");
                deathCheckStage = DeathCheckStage.Play;
                resultPanel!.PlayRetry.EmitSignal(Button.SignalName.Pressed);
                break;
            case DeathCheckStage.Play:
                if (manualStage != ManualReplayStage.Results) return;
                if (manualOutcome != Phase.Cleared || !replayCaption.EndsWith(DuelText.Get("성공", "cleared", "成功"), StringComparison.Ordinal) ||
                    !ReferenceEquals(SaveManager.Instance, nativeSave) || result != Result.Draw ||
                    self.Phase != Phase.Defeated || peer.Phase != Phase.Defeated)
                    throw new InvalidOperationException("The manual replay did not finish independently of the original draw.");
                deathCheckStage = DeathCheckStage.Final;
                nextNativeStep = Time.GetTicksMsec() + 400;
                break;
            case DeathCheckStage.Final:
                SaveCheckImage("12-original-result-after-replays");
                VerifyNativeScoreRows();
                if (resultPanel?.IsOpen != true)
                    throw new InvalidOperationException("The original duel result was missing after the manual replay.");
                GD.Print(ScoreCheck ? "[SpireDuel] Verified manual combat replay and restoration of the native score"
                    : "[SpireDuel] Verified both combat death replays, live AI viewing, and original outcome preservation");
                deathCheckStage = DeathCheckStage.Done;
                nativeTestStep = NativeCheckStage.Returned;
                nativeGameOver!.GetNode<NButton>("%MainMenuButton").ForceClick();
                break;
            case DeathCheckStage.ForfeitTravel:
                if (!forfeitTestClearedFight && CombatManager.Instance.IsInProgress &&
                    trackedRun?.CurrentRoom is CombatRoom decidingFight)
                {
                    var enemies = decidingFight.CombatState.Enemies.Where(enemy => !enemy.IsDead).ToArray();
                    if (enemies.Length == 0) return;
                    forfeitTestClearedFight = true;
                    GD.Print("[SpireDuel] Simulating clearing the AI's defeat floor before forfeit");
                    foreach (var enemy in enemies) _ = CreatureCmd.Kill(enemy, force: true);
                    return;
                }
                if (result != Result.Human || CombatManager.Instance.IsInProgress) return;
                if (resultPanel?.IsOpen == true)
                    throw new InvalidOperationException("The player must be able to continue after winning the duel.");
                var next = trackedRun!.CurrentMapPoint.Children.FirstOrDefault(point => point.PointType == MapPointType.Monster)
                    ?? throw new InvalidOperationException("The forfeit fixture needs a third-floor combat.");
                deathCheckStage = DeathCheckStage.ForfeitCombat;
                _ = RunManager.Instance.EnterMapCoord(next.coord);
                break;
            case DeathCheckStage.ForfeitCombat:
                if (self.Floor != 3 || !CombatManager.Instance.IsInProgress) return;
                deathCheckStage = DeathCheckStage.ForfeitResult;
                RunManager.Instance.Abandon();
                break;
            case DeathCheckStage.ForfeitResult:
                if (self.Phase != Phase.Cancelled) return;
                if (resultPanel is not { IsOpen: true, PlayRetry.Disabled: false })
                {
                    OpenNativeScoreCheck();
                    return;
                }
                VerifyNativeScoreRows();
                if (result != Result.Human || self.Cleared != 2 || peer.Floor != 2 ||
                    !File.Exists(DefeatFile(folder, "ai")) || File.Exists(DefeatFile(folder, "human")))
                    throw new InvalidOperationException("Forfeiting after the deciding clear must preserve the win and the AI checkpoint.");
                SaveCheckImage("10-victory-after-forfeit");
                deathCheckStage = DeathCheckStage.Done;
                GD.Print("[SpireDuel] Native victory result verified after the player forfeited on floor 3");
                break;
        }
    }

    private static bool OpenNativeScoreCheck()
    {
        if (!GodotObject.IsInstanceValid(nativeGameOver)) return false;
        if (nativeSummaryOpened) return true;
        var next = nativeGameOver.GetNode<NGameOverContinueButton>("%ContinueButton");
        if (!next.IsEnabled || nativeGameOver.GetNode<NCommonBanner>("%Banner").Modulate.A < 0.95f) return false;
        SaveCheckImage("09-native-game-over");
        next.ForceClick();
        return true;
    }

    private static void VerifyNativeScoreRows()
    {
        if (!GodotObject.IsInstanceValid(nativeGameOver) ||
            !nativeGameOver!.GetNode<Control>("%RunSummaryContainer").IsVisibleInTree() ||
            nativeGameOver.GetNode<GridContainer>("%ScoreLineContainer").GetChildCount() == 0)
            throw new InvalidOperationException("The game's score breakdown was not visible.");
        if (resultPanel is not { IsOpen: true } panel) return;
        var score = nativeGameOver.GetNode<GridContainer>("%ScoreLineContainer").GetGlobalRect();
        var page = nativeGameOver.GetGlobalRect();
        if (panel.Bounds.Position.X < score.End.X + 16 || panel.Bounds.End.X > page.End.X)
            throw new InvalidOperationException($"The duel result {panel.Bounds} overlapped the score {score} or left the page {page}.");
    }

    private static void CheckDeathWorker()
    {
        if (!DeathCheck || !ai || !started || trackedRun == null) return;
        if (IsReplayWorker && self.Phase is Phase.Cleared or Phase.Defeated)
        {
            string marker = Path.Combine(folder, "test-replay-stopped");
            if (!File.Exists(marker))
            {
                if (BeforeMapChoice(null!, null!) || RunManager.Instance.ShouldSave || SaveManager.Instance.HasRunSave)
                    throw new InvalidOperationException("A replay cannot save or advance to another floor.");
                File.WriteAllText(marker, $"{self.Floor} {self.Phase}");
            }
            return;
        }
        if (testApplied || self.Phase != Phase.Playing || !CombatManager.Instance.IsInProgress ||
            trackedRun.CurrentRoom is not CombatRoom) return;
        if (!IsReplayWorker && File.Exists(Path.Combine(folder, "test-ai-death")))
        {
            testApplied = true;
            _ = CreatureCmd.Kill(trackedRun.Players[0].Creature, force: true);
        }
    }

    private static void CheckLocalManualReplay()
    {
        if (!DeathCheck || DeathDemo || deathCheckStage != DeathCheckStage.Play) return;
        if (manualStage == ManualReplayStage.Playing && !manualTestApplied && CombatManager.Instance.IsInProgress &&
            manualRun?.CurrentRoom is CombatRoom room)
        {
            if (manualScreenshotAt == 0) manualScreenshotAt = Time.GetTicksMsec() + 1000;
            if (Time.GetTicksMsec() < manualScreenshotAt) return;
            if (BeforeAutoPlay(null) || RunManager.Instance.ShouldSave || SaveManager.Instance.HasRunSave ||
                !ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), manualRun))
                throw new InvalidOperationException("The current game must run a manual, isolated combat.");
            manualTestApplied = true;
            SaveCheckImage("manual-replay-fight");
            foreach (var enemy in room.CombatState.Enemies.ToArray()) _ = CreatureCmd.Kill(enemy, force: true);
        }
        else if (manualStage == ManualReplayStage.Finished)
        {
            if (BeforeMapChoice(null!, null!) || manualFloor != 2)
                throw new InvalidOperationException("The manual replay must stop on its original floor.");
            ReturnFromManualReplay();
        }
    }
}
