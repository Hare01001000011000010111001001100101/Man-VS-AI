using System;
using System.IO;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.PauseMenu;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Saves;

namespace SpireDuel;

public static partial class DuelMod
{
    private static readonly string? resumeCheckMode = System.Environment.GetEnvironmentVariable("STS2_DUEL_RESUME_CHECK");
    private static bool ResumeCheck => resumeCheckMode is "1" or "restart";
    private enum ResumeCheckStep { Start, Save, Pause, Menu, Continue, Verify, Done }
    private sealed record ResumeCheckData(string Match, string Encounter, string? OrdinarySave, int Floor = 2);
    private static ResumeCheckStep resumeCheckStep;
    private static string? resumeCheckMatch;
    private static string? resumeCheckEncounter;
    private static string? resumeCheckProfile;
    private static int resumeCheckFloor = 2;
    private static bool retryScreenshot;
    private static ulong retryScreenshotAt;
    private static ulong restoredScreenshotAt;
    private static NPauseMenuButton? saveAndQuitCheck;
    private static readonly bool CheckUndo = System.Environment.GetEnvironmentVariable("STS2_DUEL_UNDO_CHECK") == "1";
    private static MegaCrit.Sts2.Core.Runs.RunState? undoOriginalRun;
    private static int undoOriginalWorker;

    private static void CaptureRetryCheck()
    {
        if (!ResumeCheck || started || retryScreenshot || opponentRetries == 0) return;
        if (retryScreenshotAt == 0) retryScreenshotAt = Time.GetTicksMsec() + 250;
        if (Time.GetTicksMsec() < retryScreenshotAt) return;
        SaveCheckImage("07-ai-retry");
        retryScreenshot = true;
    }

    private static bool CheckResumeMenu()
    {
        if (!ResumeCheck) return false;
        if (resumeCheckMode == "restart" && resumeCheckStep == ResumeCheckStep.Start)
        {
            var saved = ReadMatchJson<ResumeCheckData>(Path.Combine(NativeCheck!, "resume-check.json"))
                ?? throw new InvalidOperationException("The first process did not save the verification data.");
            resumeCheckMatch = saved.Match;
            resumeCheckEncounter = saved.Encounter;
            resumeCheckProfile = saved.OrdinarySave;
            resumeCheckFloor = saved.Floor;
            originalSave = SaveManager.Instance;
            originalRunPath = ProjectSettings.GlobalizePath(originalSave.GetProfileScopedPath("saves/current_run.save"));
            resumeCheckStep = ResumeCheckStep.Menu;
        }
        if (resumeCheckStep is not (ResumeCheckStep.Menu or ResumeCheckStep.Continue)) return false;
        if (resumeCheckStep == ResumeCheckStep.Menu)
        {
            if (!ReferenceEquals(SaveManager.Instance, originalSave) ||
                Fingerprint(originalRunPath) != resumeCheckProfile || SavedDuel() != resumeCheckMatch || ordinaryRunSaves != null)
                throw new InvalidOperationException("Save and quit did not preserve the duel and the ordinary save.");
            menuButton!.ForceClick();
            resumeCheckStep = ResumeCheckStep.Continue;
            nextNativeStep = Time.GetTicksMsec() + 650;
        }
        else if (duelModes != null)
        {
            var resume = duelModes.GetNode<NSubmenuButton>("%DailyButton");
            if (!resume.Visible || !resume.IsEnabled)
                throw new InvalidOperationException("The Continue button is unavailable.");
            SaveCheckImage("09-duel-continue");
            resumeCheckStep = ResumeCheckStep.Verify;
            resume.ForceClick();
        }
        return true;
    }

    private static bool CheckResumeRun()
    {
        if (!ResumeCheck || resumeCheckStep is not (ResumeCheckStep.Save or ResumeCheckStep.Pause or ResumeCheckStep.Verify))
            return false;
        if (resumeCheckStep == ResumeCheckStep.Save)
        {
            if (opponentRetries != 1)
                throw new InvalidOperationException("The interrupted AI did not retry once.");
            if (!CombatManager.Instance.IsInProgress)
            {
                if (!demoMapChosen) demoMapChosen = EnterFirstTestCombat();
                return true;
            }
            if (CheckUndo ? self.Floor < 1 || peer.Floor < self.Floor : peer.Floor < 2 || self.Floor != 2) return true;
            if (CheckUndo && undoOriginalRun == null)
            {
                var restart = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(assembly => assembly.GetType("UndoAndRestartCode.FloorRestartService"))
                    .FirstOrDefault(type => type != null)?.GetMethod("HandleQuickRestartKey")
                    ?? throw new InvalidOperationException("The Undo And Restart test mod was not loaded.");
                if (restart.Invoke(null, null) is not true) return true;
                undoOriginalRun = trackedRun;
                undoOriginalWorker = worker!.Process.Id;
                return true;
            }
            if (CheckUndo)
            {
                if (ReferenceEquals(undoOriginalRun, trackedRun)) return true;
                if (worker?.Process.Id != undoOriginalWorker || self.Phase != Phase.Playing || result != Result.Pending)
                    throw new InvalidOperationException("Undo stopped the AI or ended the duel.");
                SaveCheckImage("07-undo-continued");
                GD.Print("[SpireDuel] Verified Undo And Restart kept the same AI worker and the duel active");
            }
            resumeCheckMatch = folder;
            resumeCheckFloor = self.Floor;
            resumeCheckEncounter = (trackedRun?.CurrentRoom as CombatRoom)?.Encounter.Id.ToString();
            resumeCheckProfile = originalRunHash;
            var stack = NRun.Instance.GlobalUi.SubmenuStack;
            var pause = stack.ShowScreen(CapstoneSubmenuType.PauseMenu);
            saveAndQuitCheck = pause.GetNode<Control>("%ButtonContainer").GetNode<NPauseMenuButton>("SaveAndQuit");
            resumeCheckStep = ResumeCheckStep.Pause;
            nextNativeStep = Time.GetTicksMsec() + 650;
        }
        else if (resumeCheckStep == ResumeCheckStep.Pause)
        {
            SaveCheckImage("08-save-and-quit");
            resumeCheckStep = ResumeCheckStep.Menu;
            saveAndQuitCheck!.ForceClick();
        }
        else
        {
            if (!CombatManager.Instance.IsInProgress || peer.Floor < resumeCheckFloor || loadingOverlay != null) return true;
            if (restoredScreenshotAt == 0) restoredScreenshotAt = Time.GetTicksMsec() + 850;
            if (Time.GetTicksMsec() < restoredScreenshotAt) return true;
            using var aiLogFile = new FileStream(Path.Combine(folder, "ai", "game.log"), FileMode.Open,
                System.IO.FileAccess.Read, FileShare.ReadWrite);
            using var aiLog = new StreamReader(aiLogFile);
            if (folder != resumeCheckMatch || self.Floor != resumeCheckFloor ||
                (trackedRun?.CurrentRoom as CombatRoom)?.Encounter.Id.ToString() != resumeCheckEncounter ||
                peer.Phase != Phase.Playing || resumeProgress == null ||
                !aiLog.ReadToEnd().Contains($"ai resumed at floor {resumeCheckFloor}", StringComparison.Ordinal))
                throw new InvalidOperationException("The players did not resume the saved duel checkpoints.");
            SaveCheckImage(resumeCheckMode == "restart" ? "11-duel-resumed-after-exit" : "10-duel-resumed");
            resumeCheckStep = ResumeCheckStep.Done;
            if (resumeCheckMode == "restart")
                GD.Print("[SpireDuel] Verified both duel checkpoints after restarting the game");
            else
            {
                WriteMatchJson(Path.Combine(NativeCheck!, "resume-check.json"),
                    new ResumeCheckData(resumeCheckMatch!, resumeCheckEncounter!, resumeCheckProfile, resumeCheckFloor));
                GD.Print($"[SpireDuel] Verified automatic AI retry, native Save and Quit, and Continue for both floor-{resumeCheckFloor} checkpoints");
                game.Quit();
            }
        }
        return true;
    }
}
