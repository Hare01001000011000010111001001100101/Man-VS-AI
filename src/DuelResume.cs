using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using FileAccess = System.IO.FileAccess;

namespace SpireDuel;

public static partial class DuelMod
{
    private const string ResumeAiFile = "resume-ai.json";
    private static bool resumeMatch;
    private static Progress? resumeProgress;
    private static bool changingOpponent;
    private static bool suspendingMatch;
    private static bool exitingOpponent;
    private static bool terminalOpponent;
    private static ulong opponentStartDeadline;
    private static int opponentRetries;

    private static void InstallResumeHooks()
    {
        harmony.Patch(AccessTools.Method(typeof(NGame), nameof(NGame.ReturnToMainMenu)),
            prefix: Patch(nameof(BeforeSavingDuel)));
        harmony.Patch(AccessTools.Method(typeof(NGame), nameof(NGame.Quit)),
            prefix: Patch(nameof(BeforeSavingDuel)));
        harmony.Patch(AccessTools.Method(typeof(NSingleplayerSubmenu), "OpenDailyScreen", new[] { typeof(NButton) }),
            prefix: Patch(nameof(BeforeResumeButton)));
    }

    private static string DuelSlotPath(SaveManager save) =>
        ProjectSettings.GlobalizePath(save.GetProfileScopedPath("saves/man-vs-ai-slot.json"));

    private static string DuelSaveLocation(string match) =>
        $"user://spireduel/matches/{Path.GetFileName(Path.GetDirectoryName(match))}-{Path.GetFileName(match)}";

    private static void BeforeSavingDuel()
    {
        if (nativeSave == null || IsManualReplay || manualStage != ManualReplayStage.None ||
            !started || suspendingMatch || self.Phase != Phase.Playing ||
            !ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), trackedRun) ||
            !RunManager.Instance.ShouldSave || !nativeSave.HasRunSave) return;

        try
        {
            ObserveRun();
            Publish();
            string path = DuelSlotPath(originalSave!);
            WriteMatchJson(path, folder);
            suspendingMatch = true;
            StopNativeWorker();
            GD.Print($"[SpireDuel] Suspended duel at floor {self.Floor}: {folder}");
        }
        catch (Exception error)
        {
            GD.PushError("[SpireDuel] Could not save the duel: " + error);
        }
    }

    private static string? SavedDuel()
    {
        var match = ReadMatchJson<string>(DuelSlotPath(SaveManager.Instance));
        if (string.IsNullOrWhiteSpace(match) || !Path.IsPathFullyQualified(match)) return null;
        var matches = Path.Combine(ReadRuntimeRoot(), "matches");
#if SPIREDUEL_TESTS
        matches = NativeCheck ?? matches;
#endif
        var root = Path.GetFullPath(matches);
        if (!string.Equals(Path.GetDirectoryName(match), root, StringComparison.OrdinalIgnoreCase) ||
            ReadMatchJson<MatchSettings>(Path.Combine(match, "match.json")) == null) return null;
        var save = ProjectSettings.GlobalizePath(DuelSaveLocation(match) + "/modded/profile1/saves/current_run.save");
        return File.Exists(save) || File.Exists(save + ".backup") ? match : null;
    }

    private static bool BeforeResumeButton(NSingleplayerSubmenu __instance)
    {
        if (__instance != duelModes) return true;
        if (SavedDuel() is { } match) _ = ResumeNativeDuel(match);
        return false;
    }

    private static void ShowResumeButton(NSingleplayerSubmenu modes)
    {
        var resume = modes.GetNode<NSubmenuButton>("%DailyButton");
        const string key = "SPIRE_DUEL_CONTINUE";
        var table = LocManager.Instance.GetTable("main_menu_ui");
        if (!table.HasEntry(key + ".title"))
        {
            table.MergeWith(new System.Collections.Generic.Dictionary<string, string>
            {
                [key + ".title"] = DuelText.Get("이어하기", "Continue", "继续"),
                [key + ".description"] = DuelText.Get("저장된 대결 이어하기", "Resume the saved duel", "继续已保存的对决"),
            });
        }
        resume.SetEnabled(true);
        resume.SetLocalization(key);
        resume.SetIcon("standard");
        resume.Show();
        resume.GrabFocus();
    }

    private static async Task ResumeNativeDuel(string match)
    {
        if (folder.Length != 0 || changingOpponent || RunManager.Instance.IsInProgress) return;
        changingOpponent = true;
        try
        {
            var settings = ReadMatchJson<MatchSettings>(Path.Combine(match, "match.json"))
                ?? throw new InvalidOperationException(DuelText.Get("저장된 대결 설정을 찾을 수 없습니다.", "Could not find the saved duel settings.", "找不到已保存的对决设置。"));
            originalSave = SaveManager.Instance;
            UseDuelSave(match);
            if (!nativeSave!.HasRunSave) throw new InvalidOperationException(DuelText.Get("저장된 플레이어 런이 없습니다.", "There is no saved player run.", "找不到玩家的冒险存档。"));
            resumeMatch = true;
            resumeProgress = ReadMatchJson<Progress>(Path.Combine(match, "human.json"));
            var savedPeer = ReadMatchJson<Progress>(Path.Combine(match, "ai.json"));
            terminalOpponent = savedPeer?.Phase is Phase.Cleared or Phase.Defeated;
            BeginNativeMatch(match, settings);
            if (terminalOpponent)
                peer = savedPeer! with { SpectatorOpen = null };
            else
                await RestartOpponent(savedPeer, Time.GetTicksMsec());
        }
        catch (Exception error)
        {
            changingOpponent = false;
            if (folder.Length != 0) Fail(error);
            else
            {
                RestoreOrdinarySave();
                resumeMatch = false;
                GD.PushError("[SpireDuel] " + error);
            }
        }
        finally { changingOpponent = false; }
    }

    private static async Task RestartOpponent(Progress? previous, ulong began)
    {
        string match = folder;
        StopNativeWorker();
        while (stoppingWorkers.Exists(stopping => stopping.Match == match && !stopping.Process.HasExited))
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (folder != match) return;
            if (Time.GetTicksMsec() - began > 12000)
                throw new TimeoutException(DuelText.Get("기존 AI가 종료되지 않았습니다. 다시 시도해 주세요.", "The previous AI process is still closing. Please retry.", "之前的 AI 进程尚未退出。请重试。"));
        }
        ClearOpponentMarkers(match);
        peer = DuelRules.Loading;
        string snapshot = Path.Combine(match, ResumeAiFile);
        if (previous?.Phase == Phase.Playing || File.Exists(Path.Combine(match,
                "ai", "roaming", "SlayTheSpire2", "default", "190902", "modded", "profile1", "saves", "current_run.save")))
            WriteMatchJson(snapshot, previous ?? new Progress(Phase.Playing));
        PrepareOpponent(match);
        opponentStartDeadline = Time.GetTicksMsec() + 125000;
    }

    private static void ClearOpponentMarkers(string match)
    {
        foreach (string name in new[] { "cancel", "start", "warm-ready", "ai.stopped", "ai.json" })
            File.Delete(Path.Combine(match, name));
    }

    private static T? ReadMatchJson<T>(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return System.Text.Json.JsonSerializer.Deserialize<T>(file);
        }
        catch (IOException) { return default; }
        catch (System.Text.Json.JsonException) { return default; }
        catch (UnauthorizedAccessException) { return default; }
    }

    private static void WriteMatchJson<T>(string path, T value)
    {
        File.WriteAllText(path + ".tmp", System.Text.Json.JsonSerializer.Serialize(value));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static async Task<RunState> LoadSavedDuel()
    {
        var read = SaveManager.Instance.LoadRunSave();
        if (!read.Success || read.SaveData == null)
            throw new InvalidOperationException(DuelText.Get("저장된 대결 런을 불러올 수 없습니다.", "Could not load the saved duel run.", "无法加载对决存档。"));
        var save = read.SaveData;
        var run = RunState.FromSerializable(save);
        await RunManager.Instance.SetUpSavedSingleplayer(run, save);
        await game.LoadRun(run, save.PreFinishedRoom);
        if (nativeHost) await game.Transition.FadeIn();
        return run;
    }

    private static async Task ExitSavedOpponent()
    {
        exitingOpponent = true;
        try
        {
            if (SaveManager.Instance.CurrentRunSaveTask is { } save) await save;
        }
        catch (Exception error) { GD.PushWarning("[SpireDuel] " + error); }
        tree.Quit();
    }
}
