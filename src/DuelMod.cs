using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Save;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;
using Environment = System.Environment;

namespace SpireDuel;

[ModInitializer(nameof(Initialize))]
public static partial class DuelMod
{
    internal const string DisplayName = "Man VS AI";

    private static string folder = "";
    private static string seed = "";
    private static string character = "";
    private static int ascension;
    private static string own = "";
    private static string other = "";
    private static bool ai;
    private static bool warmedAi;
    private static bool smoke;
    private static ulong pollAt;
    private static ulong startAt;
    private static bool launching;
    private static bool started;
    private static ulong runMissingSince;
    private static bool simulatedLoss;
    private static RunState? trackedRun;
    private static Progress self = DuelRules.Loading;
    private static Progress peer = DuelRules.Loading;
    private static Progress? published;
    private static Result result;
    private static DuelHud? hud;
    private static SpectatorDock? dock;
    private static AdviceGuide? adviceGuide;
    private static DuelLoadingOverlay? loadingOverlay;
    private static SpectatorFeed? captureFeed;
    private static SpectatorGraphics captureGraphics;
    private static ulong captureSettingsAt;
    private static string? lastWatchCommand;
    private static Task? nextAct;
    private static SceneTree tree = null!;
    private static NGame game = null!;
    private static Harmony harmony = null!;

    public static void Initialize()
    {
        folder = Environment.GetEnvironmentVariable("STS2_DUEL_DIR") ?? "";
        nativeHost = folder.Length == 0;
        ai = Environment.GetEnvironmentVariable("STS2_DUEL_SIDE") == "ai";
        warmedAi = ai && Environment.GetEnvironmentVariable("STS2_DUEL_WARM") == "1";
        smoke = Environment.GetEnvironmentVariable("STS2_DUEL_SMOKE") == "1";
        own = ai ? "ai" : "human";
        other = ai ? "human" : "ai";
        seed = Environment.GetEnvironmentVariable("STS2_DUEL_SEED") ?? "";
        character = Environment.GetEnvironmentVariable("STS2_DUEL_CHARACTER") ?? "IRONCLAD";
        ascension = int.Parse(Environment.GetEnvironmentVariable("STS2_DUEL_ASCENSION") ?? "0");
        harmony = new Harmony("local.spire.duel");
        DuelPreload.Install(harmony, () => (launching && !started) || manualStage == ManualReplayStage.Loading);
        Callable.From(() => { _ = InstallAsync(); }).CallDeferred();
    }

    private static async Task InstallAsync()
    {
        try
        {
            tree = (SceneTree)Engine.GetMainLoop();
            while (NGame.Instance == null) await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            game = NGame.Instance;
            await game.GameStartupComplete;
            if (ai && DisplayServer.GetName() != "headless") MuteWorkerFmod();
#if SPIREDUEL_TESTS
            if (ai && WorkshopUndo == "Installed")
                GD.Print($"[SpireDuel] Workshop AI speed: {ReadInstalledSpeed():F1}");
            if (await RunFloorEngineReplayCheck()) return;
#endif
            harmony.Patch(AccessTools.Method(typeof(NMapScreen), nameof(NMapScreen.OnMapPointSelectedLocally)),
                prefix: Patch(nameof(BeforeMapChoice)));
            harmony.Patch(AccessTools.Method(typeof(RunManager), nameof(RunManager.EnterNextAct)),
                prefix: Patch(nameof(BeforeNextAct)));
            harmony.Patch(AccessTools.Method(typeof(RunManager), nameof(RunManager.OnEnded)),
                postfix: Patch(nameof(AfterRunEnded)));
            if (nativeHost)
                harmony.Patch(AccessTools.Method(typeof(RunManager), nameof(RunManager.Launch)),
                    postfix: Patch(nameof(AfterReloadedRunLaunch)));
            InstallReplayHooks();
            var autoplay = AppDomain.CurrentDomain.GetAssemblies()
                .Select(assembly => assembly.GetType("SpireAdvisor.Game.AutoPlay"))
                .FirstOrDefault(type => type != null);
            if (autoplay != null)
            {
                harmony.Patch(AccessTools.Method(autoplay, "Tick"), prefix: Patch(nameof(BeforeAutoPlay)));
                if (ai) InstallAiEndTurnTiming(autoplay);
#if SPIREDUEL_TESTS
                if (ai && WorkshopUndo == "Timing") InstallAiTimingProbe(autoplay);
#endif
            }
            else if (ai || smoke)
                throw new InvalidOperationException(DuelText.Get("SpireAdvisor 모드를 불러오지 못했습니다.", "Could not load SpireAdvisor.", "无法加载 SpireAdvisor。"));
            tree.ProcessFrame += Tick;
            if (nativeHost)
            {
                harmony.Patch(AccessTools.Method(typeof(NGame), "LoadMainMenu"),
                    prefix: Patch(nameof(BeforeMainMenuLoads)));
                InstallDuelMenu();
                InstallResumeHooks();
                tree.Root.TreeExiting += EndNativeMatch;
                bool showGuide = DisplayServer.GetName() != "headless";
#if SPIREDUEL_TESTS
                showGuide |= AdviceCheck;
#endif
                if (OS.GetName() == "Windows" && showGuide)
                {
                    adviceGuide = new AdviceGuide(tree, ReadRuntimeRoot());
                    tree.Root.TreeExiting += adviceGuide.Dispose;
                }
                GD.Print("[SpireDuel] Native mode ready");
                return;
            }
            CreateScoreboard();
            if (ai && Environment.GetEnvironmentVariable("STS2_DUEL_CAPTURE") == "1") StartCapture();
            else if (ai) SpectatorFrame.Embed();
            self = new Progress(Phase.Ready, SpectatorOpen: ai ? SpectatorFrame.IsOpen : null);
            Publish();
            GD.Print($"[SpireDuel] {own} ready");
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private static HarmonyMethod Patch(string method) => new(typeof(DuelMod), method);

    private static void MuteWorkerFmod()
    {
        // FMOD has a separate output from Godot's audio driver.
        if (Engine.HasSingleton("FmodServer"))
        {
            var master = Engine.GetSingleton("FmodServer").Call("get_bus", "bus:/").AsGodotObject();
            if (master != null && master.Call("is_valid").AsBool())
            {
                master.Call("set_mute", true);
                if (master.Call("get_mute").AsBool())
                {
                    GD.Print("[SpireDuel] AI FMOD master bus muted");
                    return;
                }
            }
        }

        GD.PushWarning("[SpireDuel] Could not mute the AI FMOD master bus");
    }

    private static async Task LaunchAsync()
    {
        launching = true;
        try
        {
            if (IsReplayWorker)
            {
                await LoadDeathReplay();
                return;
            }
            if (nativeHost && nativeSave == null) UseDuelSave(folder);
            if (warmedAi)
            {
                var settings = JsonSerializer.Deserialize<MatchSettings>(File.ReadAllText(Path.Combine(folder, "match.json")))
                    ?? throw new InvalidOperationException(DuelText.Get("확정된 대결 설정이 없습니다.", "The duel settings were not confirmed.", "未找到已确认的对决设置。"));
                character = settings.character;
                ascension = settings.ascension;
                seed = settings.seed;
            }
            var model = ModelDb.AllCharacters.First(item => item.Id.Entry.Equals(character, StringComparison.OrdinalIgnoreCase));
            var unlocks = smoke ? UnlockState.all : SaveManager.Instance.GenerateUnlockStateFromProgress();
            var player = Player.CreateForNewRun(model, unlocks, 1);
            if (!nativeHost)
            {
                NModalContainer.Instance?.Clear();
                SaveManager.Instance.SetFtuesEnabled(false);
            }
            if (nativeHost)
            {
                loadingOverlay?.Update(embarking: true, failed: false, message: "");
                await game.Transition.FadeOut(0.6f, model.CharacterSelectTransitionPath, null);
#if SPIREDUEL_TESTS
                if (NativeCheck != null) SaveCheckImage("04-duel-loading");
#endif
            }
            if (warmedAi) resumeProgress = ReadMatchJson<Progress>(Path.Combine(folder, ResumeAiFile));
            bool loadSaved = resumeMatch || warmedAi && resumeProgress != null;
            trackedRun = loadSaved ? await LoadSavedDuel()
                : await game.StartNewSingleplayerRun(player, nativeHost || warmedAi, ActModel.GetDefaultList(),
                    Array.Empty<ModifierModel>(), seed, GameMode.Standard, false, ascension, null);
            started = true;
            self = (loadSaved && resumeProgress != null ? resumeProgress : new Progress(Phase.Playing)) with
            {
                Phase = Phase.Playing,
                Cleared = loadSaved ? Math.Min(resumeProgress?.Cleared ?? -1, trackedRun.TotalFloor - 1) : -1,
                SpectatorOpen = self.SpectatorOpen,
            };
            ObserveRun();
            Publish();
            if (loadSaved) GD.Print($"[SpireDuel] {own} resumed at floor {trackedRun.TotalFloor}");
            GD.Print($"[SpireDuel] {own} started {character} A{ascension} {trackedRun.Rng.StringSeed}");
            if (nativeHost) GD.Print($"[SpireDuel] Match load after confirmation: {(Time.GetTicksMsec() - confirmAt) / 1000.0:F1}s");
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private static void Tick()
    {
        ulong now = Time.GetTicksMsec();
        if (now < pollAt) return;
        pollAt = now + 200;
        try
        {
            if (warmedAi && (exitingOpponent || File.Exists(Path.Combine(folder, "cancel"))))
            {
                if (!exitingOpponent) _ = ExitSavedOpponent();
                return;
            }
            if (nativeHost)
            {
                ReapWorkers();
                if (suspendingMatch) return;
                if (manualStage != ManualReplayStage.None)
                {
                    if (manualStage == ManualReplayStage.Results)
                    {
                        UpdateDeathReplay();
                        RenderDuelResult();
                    }
#if SPIREDUEL_TESTS
                    CheckLocalManualReplay();
                    CheckNativeTest();
#endif
                    return;
                }
                adviceGuide?.Update(nativeSave != null);
                if (ActiveReview != null) adviceGuide?.SampleForReview();
                review?.Save();
                if (folder.Length == 0)
                {
                    UpdateDuelMenu();
                    return;
                }
            }
            if (!changingOpponent && !terminalOpponent) peer = ReadPeer();
            if (nativeHost)
            {
                if (replayFolder != null) UpdateDeathReplay();
                else CheckOpponentProcess();
            }
            if (ai) UpdateSpectator();
            if (started && self.Phase == Phase.Playing)
            {
                if (ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), trackedRun))
                {
                    runMissingSince = 0;
                    ObserveRun();
                }
                else if (!nativeHost || RunReplacementTimedOut())
                    self = self with { Phase = Phase.Cancelled, Room = DuelText.Get("런 종료", "Run ended", "冒险结束") };
            }
            SetResult();
            Publish();
            if (!launching && !changingOpponent && self.Phase == Phase.Ready &&
                (result == Result.Pending || resumeMatch && terminalOpponent) &&
                (terminalOpponent || (IsReplayWorker || peer.Phase is Phase.Ready or Phase.Playing) &&
                File.Exists(Path.Combine(folder, "start"))))
                _ = LaunchAsync();
            if (nativeHost && started && (terminalOpponent || peer.Phase is Phase.Playing or Phase.Cleared or Phase.Defeated))
            {
                loadingOverlay?.Close(fade: true);
                loadingOverlay = null;
            }
            Render();
#if SPIREDUEL_TESTS
            CheckDeathWorker();
            if (nativeHost) CheckNativeTest();
#endif
        }
        catch (Exception error)
        {
            Fail(error);
        }
    }

    private static bool RunReplacementTimedOut()
    {
        // Floor-restart mods temporarily clear RunManager before launching the saved run.
        ulong now = Time.GetTicksMsec();
        if (runMissingSince == 0) runMissingSince = now;
        return now - runMissingSince >= 30_000;
    }

    private static void AfterReloadedRunLaunch(RunState __result)
    {
        if (!started || nativeSave == null || suspendingMatch || IsManualReplay ||
            self.Phase != Phase.Playing || trackedRun is not { } previous || ReferenceEquals(__result, previous) ||
            __result.Rng.StringSeed != previous.Rng.StringSeed || __result.AscensionLevel != previous.AscensionLevel ||
            __result.Players.Count != 1 || __result.Players[0].Character.Id != previous.Players[0].Character.Id)
            return;

        trackedRun = __result;
        runMissingSince = 0;
        self = self with { Cleared = Math.Min(self.Cleared, __result.TotalFloor - 1) };
        clearedCombat = null;
        entranceRoom = null;
        entranceSave = null;
        review?.ResetAfterReload();
        GD.Print($"[SpireDuel] Reattached duel after floor restart at floor {__result.TotalFloor}");
    }

    private static void ObserveRun()
    {
        var run = trackedRun!;
        var creature = run.Players[0].Creature;
        if (smoke && !ai && self.Floor == 2 && run.TotalFloor == 3 && peer.Floor < 3)
            GD.Print($"[SpireDuel] Player advanced to floor 3 while AI was on floor {peer.Floor}");
        self = self with { Floor = run.TotalFloor, Hp = creature.CurrentHp, MaxHp = creature.MaxHp,
            Room = RoomName(run.CurrentRoom?.RoomType.ToString()) };
        if (NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true, IsTraveling: false } ||
            peer.Phase == Phase.Defeated && clearedCombat != null && ReferenceEquals(run.CurrentRoom, clearedCombat))
            MarkCleared();
        if (smoke && ai && !simulatedLoss && self.Floor >= 3 && self.Cleared >= 2 &&
            CombatManager.Instance.IsInProgress)
        {
            simulatedLoss = true;
            GD.Print("[SpireDuel] smoke: forcing AI combat death");
            _ = CreatureCmd.Kill(creature, force: true);
        }
    }

    private static void MarkCleared()
    {
        if (self.Cleared >= self.Floor) return;
        self = self with { Cleared = self.Floor };
        GD.Print($"[SpireDuel] {own} cleared floor {self.Floor} (peer: {peer.Cleared})");
    }

    private static bool BeforeMapChoice(NMapScreen __instance, NMapPoint point)
    {
        if (IsReplayWorker || IsManualReplay || suspendingMatch || exitingOpponent) return false;
        if (nativeHost && trackedRun == null) return true;
        if (!started || self.Phase != Phase.Playing) return false;
        if (!ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), trackedRun)) return false;
        if (__instance.IsOpen && __instance.IsTravelEnabled && !__instance.IsTraveling && point.IsEnabled)
        {
            ObserveRun();
            MarkCleared();
            Publish();
        }
        return DuelRules.MayAdvance(ai, self, peer, result) &&
            (!smoke || self.Floor != 1 || AllowSmokeMapChoice(__instance, point));
    }

    private static bool changingSmokeChoice;

    private static bool AllowSmokeMapChoice(NMapScreen map, NMapPoint point)
    {
        if (changingSmokeChoice) return true;
        var path = Path.Combine(folder, "smoke-ai-route");
        var column = point.Point.coord.col;
        if (ai)
        {
            File.WriteAllText(path, column.ToString());
            return true;
        }
        if (!File.Exists(path) || !int.TryParse(File.ReadAllText(path), out var aiColumn)) return false;
        var alternative = DescendantMapPoints(map).FirstOrDefault(candidate =>
            candidate.IsEnabled && candidate.IsVisibleInTree() && candidate.Point.coord.col != aiColumn);
        if (alternative == null) throw new InvalidOperationException("The smoke-test seed needs two map paths.");
        changingSmokeChoice = true;
        try
        {
            map.OnMapPointSelectedLocally(alternative);
            GD.Print($"[SpireDuel] Same-seed split verified: player column {alternative.Point.coord.col}, AI column {aiColumn}");
        }
        finally { changingSmokeChoice = false; }
        return false;
    }

    private static System.Collections.Generic.IEnumerable<NMapPoint> DescendantMapPoints(Node node)
    {
        foreach (var child in node.GetChildren())
        {
            if (child is NMapPoint point) yield return point;
            foreach (var nested in DescendantMapPoints(child)) yield return nested;
        }
    }

    private static bool BeforeNextAct(RunManager __instance, ref Task __result)
    {
        if (nativeHost && trackedRun == null) return true;
        if (IsReplayWorker || IsManualReplay || !started || self.Phase != Phase.Playing || ai && result != Result.Pending)
        {
            __result = Task.CompletedTask;
            return false;
        }
        ObserveRun();
        MarkCleared();
        Publish();
        if (DuelRules.MayAdvance(ai, self, peer, result)) return true;
        __result = nextAct ??= WaitForNextAct(__instance, trackedRun);
        return false;
    }

    private static async Task WaitForNextAct(RunManager manager, RunState? run)
    {
        try
        {
            while (result == Result.Pending && self.Phase == Phase.Playing &&
                ReferenceEquals(manager.DebugOnlyGetState(), run))
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                if (!DuelRules.MayAdvance(ai, self, peer, result)) continue;
                await manager.EnterNextAct();
                return;
            }
        }
        finally
        {
            nextAct = null;
        }
    }

    private static bool BeforeAutoPlay(object? __instance)
    {
        if (exitingOpponent) return false;
        if (ai && __instance != null) ApplyAiTiming(__instance);
        if (IsReplayWorker) return started && self.Phase == Phase.Playing &&
            CombatManager.Instance.IsInProgress;
        if (nativeHost) return folder.Length == 0;
        if (!started || result != Result.Pending || self.Phase != Phase.Playing) return false;
#if SPIREDUEL_TESTS
        if (DeathCheck && ai && CombatManager.Instance.IsInProgress) return false;
#endif
        if (smoke && ai && self.Floor == 2 && peer.Floor < 3) return false;
        if (self.Cleared < self.Floor) return true;
        return DuelRules.MayAdvance(ai, self, peer, result) &&
            (!smoke || ai || self.Floor != 1 || File.Exists(Path.Combine(folder, "smoke-ai-route")));
    }

    private static void AfterRunEnded(RunManager __instance, bool isVictory, PostRunProgressUpdateResult __result)
    {
        if (IsManualReplay && ReferenceEquals(__instance.DebugOnlyGetState(), manualRun))
        {
            FinishManualReplay(__instance.IsAbandoned ? Phase.Cancelled : isVictory ? Phase.Cleared : Phase.Defeated);
            return;
        }
        if (!started || self.Phase != Phase.Playing) return;
        if (IsReplayWorker)
        {
            FinishDeathReplay(__instance.IsAbandoned ? Phase.Cancelled : isVictory ? Phase.Cleared : Phase.Defeated);
            return;
        }
        peer = ReadPeer();
        ObserveRun();
        self = self with { Phase = __instance.IsAbandoned ? Phase.Cancelled :
            isVictory ? Phase.Cleared : Phase.Defeated };
        if (self.Phase == Phase.Defeated) SaveDefeatCheckpoint();
        if (self.Phase == Phase.Cleared)
        {
            MarkCleared();
            self = self with { Score = ScoreUtility.CalculateScore(__result.run, true) };
        }
        SetResult();
        if (nativeHost && self.Phase == Phase.Defeated && result == Result.Pending && dock is { IsOpen: false })
            dock.Toggle();
        Publish();
        GD.Print($"[SpireDuel] {own} {self.Phase} on floor {self.Floor}");
    }

    private static Progress ReadPeer()
    {
        var stop = Path.Combine(folder, other + ".stopped");
        var latest = peer;
        try
        {
            using var stream = new FileStream(Path.Combine(folder, other + ".json"), FileMode.Open,
                System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            latest = JsonSerializer.Deserialize<Progress>(stream) ?? peer;
        }
        catch (IOException) { }
        catch (JsonException) { }
        catch (UnauthorizedAccessException) { }
        if (!File.Exists(stop)) return latest;
        if (latest.Phase is Phase.Cleared or Phase.Defeated or Phase.Error)
            return latest with { SpectatorOpen = null };
        return latest with { Phase = Phase.Cancelled, Room = DuelText.Get("게임 연결 종료", "Game disconnected", "游戏连接已断开"), SpectatorOpen = null };
    }

    private static void Publish()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (published != null && (self with { At = published.At }) == published && now - published.At < 1000) return;
        var next = self with { At = now };
        var path = Path.Combine(folder, own + ".json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(next));
        try
        {
            File.Move(path + ".tmp", path, true);
            published = next;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void SetResult()
    {
        if (IsReplayWorker || result != Result.Pending) return;
        result = DuelRules.Resolve(ai ? peer : self, ai ? self : peer);
        if (result != Result.Pending) GD.Print($"[SpireDuel] result: {result}");
    }

    private static void Fail(Exception error)
    {
        GD.PushError("[SpireDuel] " + error);
#if SPIREDUEL_TESTS
        if (nativeHost && NativeCheck != null)
            GD.PushError("[SpireDuel] Native check failed: " + error.Message);
#endif
        self = self with { Phase = Phase.Error, Room = error.Message };
        SetResult();
        try { if (folder.Length != 0) Publish(); }
        catch (IOException) { }
        if (!nativeHost && tree != null) tree.ProcessFrame -= Tick;
        Render();
    }

    private static void CreateScoreboard()
    {
        if (ai || OS.HasFeature("dedicated_server") || DisplayServer.GetName() == "headless") return;
        hud = new DuelHud(tree, ToggleSpectator, nativeHost ? () => { _ = ReturnToMenuAsync(); } : null, adviceGuide);
        startAt = Time.GetTicksMsec();
    }

    private static void StartCapture()
    {
        captureFeed = new SpectatorFeed(folder);
        var graphics = captureFeed.ReadGraphics();
        SpectatorFrame.ParkForCapture(graphics.WindowSize.X > 0 ? graphics.WindowSize : tree.Root.Size);
        ApplyCaptureGraphics(graphics);
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled, tree.Root.GetWindowId());
        tree.ProcessFrame += SyncCaptureSettings;
        RenderingServer.FramePostDraw += CaptureNextFrame;
        tree.Root.TreeExiting += () =>
        {
            tree.ProcessFrame -= SyncCaptureSettings;
            RenderingServer.FramePostDraw -= CaptureNextFrame;
            captureFeed?.Dispose();
            captureFeed = null;
        };
    }

    private static void CaptureNextFrame()
    {
        if (started && captureFeed is { Watching: true } feed) feed.Capture(tree.Root);
    }

    private static void SyncCaptureSettings()
    {
        if (captureFeed == null) return;
        int limit = captureFeed.FpsLimit;
        // The player presents at its own cap. The AI needs a little headroom so the
        // transfer can finish before the next presentation on a separate clock.
        if (limit > 0 && captureFeed.Watching) limit += (limit + 3) / 4;
        if (Engine.MaxFps != limit) Engine.MaxFps = limit;
        ulong now = Time.GetTicksMsec();
        if (now < captureSettingsAt) return;
        captureSettingsAt = now + 200;
        ApplyCaptureGraphics(captureFeed.ReadGraphics());
    }

    private static void ApplyCaptureGraphics(SpectatorGraphics graphics)
    {
        if (graphics.WindowSize.X <= 0 || graphics.WindowSize.Y <= 0 || graphics == captureGraphics) return;
        var root = tree.Root;
        root.ContentScaleMode = graphics.ScaleMode;
        root.ContentScaleSize = graphics.ContentSize;
        root.ContentScaleAspect = graphics.Aspect;
        root.ContentScaleStretch = graphics.Stretch;
        root.ContentScaleFactor = graphics.Scale;
        root.Oversampling = graphics.Oversampling != 0;
        root.OversamplingOverride = graphics.OversamplingOverride;
        root.Size = graphics.WindowSize;
        var msaa = graphics.Msaa switch { 2 => 1, 4 => 2, 8 => 3, _ => 0 };
        RenderingServer.ViewportSetMsaa2D(root.GetViewportRid(), (RenderingServer.ViewportMsaa)msaa);
        captureGraphics = graphics;
        GD.Print($"[SpireDuel] AI display: {root.Size.X}x{root.Size.Y}, MSAA {graphics.Msaa}");
    }

    private static void ToggleSpectator()
    {
        if (nativeHost)
        {
            dock?.Toggle();
            Render();
            return;
        }
        if (peer.SpectatorOpen is not bool open || folder.Length == 0) return;
        string command = Path.Combine(folder, "spectator.command");
        try
        {
            File.WriteAllText(command + ".tmp", $"{(open ? '0' : '1')}{Guid.NewGuid():N}");
            File.Move(command + ".tmp", command, true);
        }
        catch (IOException error) { GD.PushWarning("[SpireDuel] " + error.Message); }
        catch (UnauthorizedAccessException error) { GD.PushWarning("[SpireDuel] " + error.Message); }
    }

    private static void UpdateSpectator()
    {
        if (SpectatorFrame.IsOpen == null) return;
        try
        {
            using var reader = new StreamReader(new FileStream(Path.Combine(folder, "spectator.command"),
                FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            string request = reader.ReadToEnd();
            if (request.Length == 33 && request != lastWatchCommand && request[0] is '0' or '1')
            {
                lastWatchCommand = request;
                SpectatorFrame.SetWatchVisible(request[0] == '1');
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        self = self with { SpectatorOpen = SpectatorFrame.IsOpen };
    }

    private static void Render()
    {
        if (hud == null) return;
        var loadingMessage = self.Phase is Phase.Error or Phase.Cancelled ? self.Room : peer.Room;
        loadingOverlay?.Update(launching && !started, result == Result.Cancelled, loadingMessage,
            changingOpponent || !started && opponentRetries > 0, retryAllowed: !launching || started);
        string status = result switch
        {
            _ when self.Phase == Phase.Playing && peer.Phase == Phase.Defeated =>
                result == Result.Human ? DuelText.Get("대결 승리 · 내 런 진행 중", "Duel won · Your run continues", "对决获胜 · 你的冒险仍在继续") : DuelText.Get("AI {0}층 사망 · {0}층 클리어 시 승리", "AI fell on floor {0} · Clear it to win", "AI 在第 {0} 层倒下 · 通过该层即可获胜", peer.Floor),
            Result.Human or Result.Ai or Result.Draw => DuelRules.ResultLabel(result, self, peer),
            Result.Cancelled => DuelText.Get("대결 중단 · ", "Duel ended · ", "对决中断 · ") + (self.Phase is Phase.Error or Phase.Cancelled ? self.Room : peer.Room),
            _ when self.Phase == Phase.Defeated => DuelText.Get("AI의 {0}층 결과를 기다리는 중", "Waiting for the AI on floor {0}", "等待 AI 完成第 {0} 层", self.Floor),
            _ when peer.Phase == Phase.Defeated => DuelText.Get("이 층을 클리어하면 승리", "Clear this floor to win", "通过这一层即可获胜"),
            _ when self.Phase == Phase.Cleared => DuelText.Get("AI의 최종 결과를 기다리는 중", "Waiting for the AI to finish", "等待 AI 完成冒险"),
            _ when self.Phase is Phase.Loading or Phase.Ready =>
                Time.GetTicksMsec() - startAt > 30000 ? DuelText.Get("AI 시작 대기 중…", "Waiting for the AI to start…", "等待 AI 开始…") : DuelText.Get("대결 시작 대기", "Waiting for the duel to start", "等待对决开始"),
            _ when peer.Phase == Phase.Playing && peer.Cleared >= peer.Floor &&
                !DuelRules.MayAdvance(true, peer, self, result) => DuelText.Get("AI가 내 층 완료를 기다리는 중", "The AI is waiting for you to clear this floor", "AI 正在等待你通过当前楼层"),
            _ => DuelText.Get("AI 대결 진행 중", "Duel in progress", "对决进行中"),
        };
        string? leave = !started && nativeSave == null && !launching ? DuelText.Get("대결 취소", "Cancel Duel", "取消对决") : null;
        var visiblePeer = nativeHost ? peer with { SpectatorOpen = dock?.IsOpen } : peer;
        hud.Render(self, visiblePeer, status, seed, leave, replayFolder != null);
        RenderDuelResult();
    }

    private static string RoomName(string? room) => room switch
    {
        "Monster" => DuelText.Get("전투", "Combat", "战斗"), "Elite" => DuelText.Get("정예 전투", "Elite", "精英战斗"), "Boss" => DuelText.Get("보스", "Boss", "首领"),
        "Treasure" => DuelText.Get("보물", "Treasure", "宝藏"), "Shop" => DuelText.Get("상점", "Shop", "商店"), "RestSite" => DuelText.Get("휴식처", "Rest Site", "休息处"),
        "Event" => DuelText.Get("이벤트", "Event", "事件"), "Map" => DuelText.Get("지도", "Map", "地图"), _ => DuelText.Get("이동 중", "Traveling", "移动中"),
    };
}
