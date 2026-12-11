using System;
using System.IO;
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
    private sealed record ResumeCheckData(string Match, string Encounter, string? OrdinarySave);
    private static ResumeCheckStep resumeCheckStep;
    private static string? resumeCheckMatch;
    private static string? resumeCheckEncounter;
    private static string? resumeCheckProfile;
    private static bool retryScreenshot;
    private static ulong retryScreenshotAt;
    private static ulong restoredScreenshotAt;
    private static NPauseMenuButton? saveAndQuitCheck;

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
            if (peer.Floor < 2 || self.Floor != 2) return true;
            resumeCheckMatch = folder;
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
            if (!CombatManager.Instance.IsInProgress || peer.Floor < 2 || loadingOverlay != null) return true;
            if (restoredScreenshotAt == 0) restoredScreenshotAt = Time.GetTicksMsec() + 850;
            if (Time.GetTicksMsec() < restoredScreenshotAt) return true;
            using var aiLogFile = new FileStream(Path.Combine(folder, "ai", "game.log"), FileMode.Open,
                System.IO.FileAccess.Read, FileShare.ReadWrite);
            using var aiLog = new StreamReader(aiLogFile);
            if (folder != resumeCheckMatch || self.Floor != 2 ||
                (trackedRun?.CurrentRoom as CombatRoom)?.Encounter.Id.ToString() != resumeCheckEncounter ||
                peer.Phase != Phase.Playing || resumeProgress == null ||
                !aiLog.ReadToEnd().Contains("ai resumed at floor 2", StringComparison.Ordinal))
                throw new InvalidOperationException("The players did not resume the saved duel checkpoints.");
            SaveCheckImage(resumeCheckMode == "restart" ? "11-duel-resumed-after-exit" : "10-duel-resumed");
            resumeCheckStep = ResumeCheckStep.Done;
            if (resumeCheckMode == "restart")
                GD.Print("[SpireDuel] Verified both duel checkpoints after restarting the game");
            else
            {
                WriteMatchJson(Path.Combine(NativeCheck!, "resume-check.json"),
                    new ResumeCheckData(resumeCheckMatch!, resumeCheckEncounter!, resumeCheckProfile));
                GD.Print("[SpireDuel] Verified automatic AI retry, native Save and Quit, and Continue for both floor-2 checkpoints");
                game.Quit();
            }
        }
        return true;
    }
}
