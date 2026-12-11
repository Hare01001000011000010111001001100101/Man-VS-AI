using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireDuel;

public static partial class DuelMod
{
    private enum ManualReplayStage { None, Loading, Playing, Finished, Results }
    private static ManualReplayStage manualStage;
    private static RunState? manualRun;
    private static int manualFloor;
    private static Phase manualOutcome;
    private static DuelLoadingOverlay? manualLoading;
    private static NGameOverScreen? manualGameOver;
    private static (Control Node, Rect2 Bounds)[]? originalScoreLayout;
    private static bool IsManualReplay => manualStage is ManualReplayStage.Loading or ManualReplayStage.Playing or ManualReplayStage.Finished;

    private static async Task StartManualReplay(string path)
    {
        if (IsManualReplay || replayActive || nativeSave == null || !GodotObject.IsInstanceValid(nativeGameOver)) return;
        try
        {
            var (checkpoint, save) = ReadReplaySave(path);
            var run = RunState.FromSerializable(save);
            var practiceSave = CreateIsolatedSave($"user://spireduel/practice/{Guid.NewGuid():N}");
            manualStage = ManualReplayStage.Loading;
            manualFloor = checkpoint.Floor;
            manualRun = run;
            manualLoading = new DuelLoadingOverlay(tree, ReturnFromManualReplay);
            manualLoading.ShowCombatReplayLoad();
            StopNativeWorker();
            replayFolder = null;
            originalScoreLayout = new[]
            {
                CaptureLayout(nativeGameOver!.GetNode<Control>("%ScreenshakeContainer")),
                CaptureLayout(nativeGameOver.GetNode<Control>("%Ui")),
                CaptureLayout(nativeGameOver.GetNode<Control>("%RunSummaryContainer")),
                CaptureLayout(resultPanel!.Container),
            };
            if (reviewPanel != null)
                originalScoreLayout = [..originalScoreLayout, CaptureLayout(reviewPanel.Container)];
            if (nativeGameOver!.GetParent() == game.RootSceneContainer)
                game.RootSceneContainer.RemoveChild(nativeGameOver);
            hud?.Show(false);
            adviceGuide?.Show(false);

            var manager = RunManager.Instance;
            manager.CleanUp();
            SaveManager.MockInstanceForTesting(practiceSave);
            practiceSave.SetFtuesEnabled(false);
            await manager.SetUpSavedSingleplayer(run, save);
            DisableReplaySaving(manager);
            await game.LoadRun(run, save.PreFinishedRoom);
            VerifyReplayCombat(run, checkpoint);
            manualStage = ManualReplayStage.Playing;
            GD.Print($"[SpireDuel] Manual replay opened in the original game scene: floor {run.TotalFloor}, " +
                $"{checkpoint.Encounter}, entry HP {save.Players[0].CurrentHp}, deck {save.Players[0].Deck.Count}");
        }
        catch (Exception error)
        {
            GD.PushWarning($"[SpireDuel] Manual replay could not open: {error}");
            if (IsManualReplay)
            {
                manualOutcome = Phase.Error;
                ReturnFromManualReplay();
            }
            replayCaption = DuelText.Get("전투 재도전을 시작하지 못했습니다.", "Could not start the combat retry.", "无法开始重试战斗。");
            Render();
        }
        finally
        {
            manualLoading?.Close(fade: true);
            manualLoading = null;
        }
    }

    private static void FinishManualReplay(Phase outcome)
    {
        if (manualStage != ManualReplayStage.Playing) return;
        manualOutcome = outcome;
        manualStage = ManualReplayStage.Finished;
        GD.Print($"[SpireDuel] Manual replay finished at floor {manualFloor}: {outcome}");
        if (outcome == Phase.Cleared) _ = ShowClearedCombatThenReturn();
    }

    private static async Task ShowClearedCombatThenReturn()
    {
        var run = manualRun;
        await tree.ToSignal(tree.CreateTimer(0.9), SceneTreeTimer.SignalName.Timeout);
        if (manualStage == ManualReplayStage.Finished && ReferenceEquals(run, manualRun)) ReturnFromManualReplay();
    }

    private static void ReturnFromManualReplay()
    {
        if (!IsManualReplay) return;
        manualGameOver = null;
        RunManager.Instance.CleanUp();
        SaveManager.ClearInstanceForTesting();
        manualRun = null;
        manualStage = ManualReplayStage.Results;
        if (GodotObject.IsInstanceValid(nativeGameOver) && nativeGameOver!.GetParent() == null)
        {
            game.RootSceneContainer.SetCurrentScene(nativeGameOver);
            nativeGameOver.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            if (originalScoreLayout != null)
            {
                foreach (var (node, bounds) in originalScoreLayout)
                {
                    node.Size = bounds.Size;
                    node.GlobalPosition = bounds.Position;
                }
            }
            nativeGameOver.AfterOverlayShown();
        }
        originalScoreLayout = null;
        replayCaption = manualOutcome switch
        {
            Phase.Cleared => DuelText.Get("{0}층 재도전 성공", "Floor {0} retry cleared", "第 {0} 层重试成功", manualFloor),
            Phase.Defeated => DuelText.Get("{0}층 재도전 실패", "Floor {0} retry failed", "第 {0} 层重试失败", manualFloor),
            _ => DuelText.Get("재도전 종료", "Retry finished", "重试结束"),
        };
        RenderDuelResult();
    }

    private static void ClearManualReplay()
    {
        manualLoading?.Close(fade: false);
        manualLoading = null;
        manualGameOver = null;
        manualRun = null;
        originalScoreLayout = null;
        if (GodotObject.IsInstanceValid(nativeGameOver) && nativeGameOver!.GetParent() == null)
            nativeGameOver.QueueFree();
        manualStage = ManualReplayStage.None;
        adviceGuide?.Show(true);
    }

    private static (Control Node, Rect2 Bounds) CaptureLayout(Control node) => (node, node.GetGlobalRect());
}
