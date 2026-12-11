using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.CustomRun;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using MegaCrit.Sts2.Core.Saves.Migrations;
using Environment = System.Environment;

namespace SpireDuel;

public static partial class DuelMod
{
    private sealed record WorkerConfig(string RuntimeRoot);
    private sealed record WorkerMod(string Id, string Path, string[]? Files);
    private sealed record WorkerProfile(string Progress, string Preferences, WorkerMod[] Mods,
        string LegacyConfigPath, string AccountConfigPath);
    private sealed record MatchSettings(string character, int ascension, string seed);
    private sealed record NativeWorker(string Match, Process Process, CaptureParkingWindow Parking) : IDisposable
    {
        public void Dispose()
        {
            Parking.Dispose();
            Process.Dispose();
        }
    }
    private const string EntryName = "SpireDuelButton";
    private const string EntryKey = "SPIRE_DUEL_MAIN_MENU";
#if SPIREDUEL_TESTS
    private static readonly string? NativeCheck = Environment.GetEnvironmentVariable("STS2_DUEL_NATIVE_CHECK");
    private static readonly bool AdviceCheck = Environment.GetEnvironmentVariable("STS2_DUEL_ADVICE_CHECK") == "1";
    private static bool demoMapChosen;
#endif
    private static readonly string ModPath = Path.GetDirectoryName(typeof(DuelMod).Assembly.Location)!;
    private static bool nativeHost;
    private static NMainMenu? currentMenu;
    private static NMainMenuTextButton? menuButton;
    private static NSingleplayerSubmenu? duelModes;
    private static NCharacterSelectScreen? duelSelect;
    private static LineEdit? seedInput;
    private static MegaLabel? setupMessage;
    private static string? pendingMatch;
    private static NativeWorker? worker;
    private static readonly List<NativeWorker> stoppingWorkers = new();
    private static Process? preparation;
    private static bool preparationAttempted;
    private static SaveManager? nativeSave;
    private static SaveManager? originalSave;
    private static readonly System.Reflection.FieldInfo RunSaveManagerField =
        AccessTools.Field(typeof(SaveManager), "_runSaveManager");
    private static RunSaveManager? ordinaryRunSaves;
    private static bool returning;
    private static ulong confirmAt;
#if SPIREDUEL_TESTS
    private enum NativeCheckStage { MainMenu, Modes, CharacterBack, ModesAgain, Character, Start, Match, WatchFirstOpened, WatchClosed, WatchOpened, Detached, ChangedRate, ChangedResolution, Returned, Done }
    private static NativeCheckStage nativeTestStep;
    private static int watchSampleFrames;
    private static long watchSamplePublished;
    private static ulong watchSampleHostFrames;
    private static ulong watchSampleStart;
    private static ulong nextNativeStep;
    private enum AdviceCheckStage { CollapseHud, HudCollapsed, Settings, AskEvent, EventAdvice, ManualScreenshot, Map, CombatAdvice, Screenshot, Watch }
    private static AdviceCheckStage adviceCheckStage;
    private static string? originalRunPath;
    private static string? originalRunHash;
#endif

    private static void InstallDuelMenu()
    {
        harmony.Patch(AccessTools.PropertyGetter(typeof(NMainMenu), "MainMenuButtons"),
            postfix: Patch(nameof(IncludeDuelMainMenuButton)));
        harmony.Patch(AccessTools.Method(typeof(NSingleplayerSubmenu), "OpenCharacterSelect"),
            prefix: Patch(nameof(BeforeModeSelectsCharacter)));
        harmony.Patch(AccessTools.Method(typeof(NCharacterSelectScreen), "OnEmbarkPressed"),
            prefix: Patch(nameof(BeforeEmbark)));
        harmony.Patch(AccessTools.Method(typeof(NCharacterSelectScreen), nameof(NCharacterSelectScreen.MaxAscensionChanged)),
            postfix: Patch(nameof(AfterMaxAscensionChanged)));
        harmony.Patch(AccessTools.Method(typeof(NMainMenuTextButton), "RefreshLabel"),
            prefix: Patch(nameof(BeforeRefreshMenuLabel)));
    }

    private static void BeforeRefreshMenuLabel(NMainMenuTextButton __instance)
    {
        if (__instance.Name != EntryName) return;
        var table = LocManager.Instance.GetTable("main_menu_ui");
        if (!table.HasEntry(EntryKey))
            table.MergeWith(new Dictionary<string, string> { [EntryKey] = DisplayName });
    }

    private static void IncludeDuelMainMenuButton(NMainMenu __instance, ref NButton[] __result)
    {
        if (__instance.GetNodeOrNull<NMainMenuTextButton>("MainMenuTextButtons/" + EntryName) is not { } button) return;
        var buttons = __result.ToList();
        var index = buttons.FindIndex(item => item?.Name == "SingleplayerButton");
        if (index < 0) return;
        buttons.Insert(index, button);
        __result = buttons.ToArray();
    }

    private static void UpdateDuelMenu()
    {
        var menu = game.MainMenu;
        if (menu == null || !GodotObject.IsInstanceValid(menu)) return;
        if (currentMenu != menu)
        {
            currentMenu = menu;
            var standard = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/SingleplayerButton");
            var list = standard.GetParent();
            var button = (NMainMenuTextButton)standard.Duplicate((int)Node.DuplicateFlags.Scripts);
            button.Name = EntryName;
            list.AddChild(button);
            list.MoveChild(button, standard.GetIndex());
            button.SetLocalization(EntryKey);
            button.Enable();
            button.Show();
            button.Released += _ => OpenDuelModes(menu);
            var focus = AccessTools.Method(typeof(NMainMenu), "MainMenuButtonFocused")
                .CreateDelegate<Action<NMainMenuTextButton>>(menu);
            var unfocus = AccessTools.Method(typeof(NMainMenu), "MainMenuButtonUnfocused")
                .CreateDelegate<Action<NMainMenuTextButton>>(menu);
            button.Focused += _ => Callable.From(() =>
            {
                if (GodotObject.IsInstanceValid(button) && button.IsVisibleInTree()) focus(button);
            }).CallDeferred();
            button.Unfocused += _ => unfocus(button);
            menuButton = button;
#if SPIREDUEL_TESTS
            if (NativeCheck != null) nextNativeStep = Time.GetTicksMsec() + 2200;
#endif
            PrepareAtMainMenu();
        }
#if SPIREDUEL_TESTS
        CheckMenuTest(menu);
#endif
    }

    private static void OpenDuelModes(NMainMenu menu)
    {
        if (menu.SubmenuStack.SubmenusOpen) return;
#if SPIREDUEL_TESTS
        if (NModalContainer.Instance?.OpenModal != null && NativeCheck == null) return;
#else
        if (NModalContainer.Instance?.OpenModal != null) return;
#endif
        var modes = NSingleplayerSubmenu.Create();
        modes.Name = "SpireDuelModeSelect";
        modes.Hide();
        menu.SubmenuStack.AddChild(modes);
        duelModes = modes;
        modes.SubmenuClosed += () =>
        {
            duelModes = null;
            modes.QueueFree();
        };
        menu.SubmenuStack.Push(modes);
        var standard = modes.GetNode<NSubmenuButton>("%StandardButton");
        foreach (var button in standard.GetParent().GetChildren().OfType<NSubmenuButton>())
            if (button != standard) button.Hide();
        ((Control)standard.GetParent()).Scale = Vector2.One;
        var label = standard.GetNode<MegaRichTextLabel>("Description");
        label.Text = DuelText.Get("같은 시드로\nAI와 대결하세요.", "Play against the AI\non a shared seed.", "使用相同的种子\n与 AI 对决。");
        if (SavedDuel() != null) ShowResumeButton(modes);
        else standard.GrabFocus();
    }

    private static bool BeforeModeSelectsCharacter(NSingleplayerSubmenu __instance)
    {
        if (__instance != duelModes) return true;
        try { OpenDuelCharacterSelect(); }
        catch (Exception error)
        {
            RestoreOrdinarySave();
            GD.PushError("[SpireDuel] " + error);
#if SPIREDUEL_TESTS
            if (NativeCheck != null) GD.PushError("[SpireDuel] Native check failed: " + error.Message);
#endif
        }
        return false;
    }

    private static void OpenDuelCharacterSelect()
    {
        pendingMatch = Path.Combine(ReadRuntimeRoot(), "matches", "native-" + Guid.NewGuid().ToString("N"));
        originalSave = SaveManager.Instance;
#if SPIREDUEL_TESTS
        if (NativeCheck != null)
        {
            pendingMatch = Path.Combine(NativeCheck, !DeathDemo && nativeTestStep == NativeCheckStage.Modes ? "warmup-back" : "match");
            originalRunPath = ProjectSettings.GlobalizePath(originalSave.GetProfileScopedPath("saves/current_run.save"));
            originalRunHash = Fingerprint(originalRunPath);
        }
#endif
        UseDuelSave(pendingMatch);
        var stack = game.MainMenu.SubmenuStack;
        var screen = GD.Load<PackedScene>("res://scenes/screens/character_select_screen.tscn").Instantiate<NCharacterSelectScreen>();
        screen.Name = "SpireDuelCharacterSelect";
        screen.Hide();
        stack.AddChild(screen);
        duelSelect = screen;
        screen.InitializeSingleplayer();
        foreach (var option in CharacterButtons(screen).Where(option => option.Character != null))
            if (option.IsLocked) option.DebugUnlock();
        AddSeedField(screen);
        screen.SubmenuClosed += () =>
        {
            if (folder.Length == 0)
            {
                StopNativeWorker();
                RestoreOrdinarySave();
            }
            duelSelect = null;
            seedInput = null;
            setupMessage = null;
            pendingMatch = null;
            screen.QueueFree();
        };
        stack.Push(screen);
        AfterMaxAscensionChanged(screen);
        try { PrepareOpponent(pendingMatch); }
        catch (Exception error)
        {
            GD.PushWarning("[SpireDuel] " + error.Message);
            ShowSetupMessage(error.Message);
        }
    }

    private static IEnumerable<NCharacterSelectButton> CharacterButtons(NCharacterSelectScreen screen) =>
        screen.GetNode<Control>("CharSelectButtons/ButtonContainer").GetChildren().OfType<NCharacterSelectButton>();

    private static void AfterMaxAscensionChanged(NCharacterSelectScreen __instance)
    {
        if (__instance == duelSelect) __instance.GetNode<NAscensionPanel>("%AscensionPanel").SetMaxAscension(10);
    }

    private static void AddSeedField(NCharacterSelectScreen screen)
    {
        var template = NCustomRunScreen.Create();
        var input = template.GetNode<LineEdit>("%SeedInput");
        var row = (Control)input.GetParent();
        row.GetParent().RemoveChild(row);
        template.Free();
        screen.AddChild(row);
        row.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        row.OffsetLeft = -446;
        row.OffsetRight = -38;
        row.OffsetTop = 91;
        row.OffsetBottom = 137;
        row.AddThemeConstantOverride("separation", 10);
        var label = row.GetNode<MegaLabel>("SeedLabel");
        label.SetTextAutoSize(DuelText.Get("공통 시드", "Shared Seed", "共用种子"));
        label.AddThemeFontOverride("font", DuelFont(FontType.Bold));
        input.PlaceholderText = DuelText.Get("무작위", "Random", "随机");
        input.MaxLength = 12;
        seedInput = input;
        setupMessage = (MegaLabel)label.Duplicate((int)Node.DuplicateFlags.Scripts);
        setupMessage.Name = "DuelSetupMessage";
        screen.AddChild(setupMessage);
        setupMessage.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        setupMessage.OffsetLeft = -446;
        setupMessage.OffsetRight = -38;
        setupMessage.OffsetTop = 145;
        setupMessage.OffsetBottom = 180;
        setupMessage.Hide();
    }

    private static bool BeforeEmbark(NCharacterSelectScreen __instance)
    {
        if (__instance != duelSelect) return true;
        var value = seedInput?.Text.Trim().ToUpperInvariant() ?? "";
        if (value.Length != 0 && !Regex.IsMatch(value, "^[A-Z0-9]{1,12}$", RegexOptions.CultureInvariant))
        {
            ShowSetupMessage(DuelText.Get("시드는 영문과 숫자 12자 이내로 입력하세요.", "Enter a seed of up to 12 letters or digits.", "种子最多可包含 12 个英文字母或数字。"));
            return false;
        }
        try
        {
            var options = CharacterButtons(__instance).Where(option => option.Character != null && !option.IsLocked).ToArray();
            var selected = options.FirstOrDefault(option => option.IsSelected);
            var model = (selected ?? options[System.Security.Cryptography.RandomNumberGenerator.GetInt32(options.Length)]).Character;
            StartNativeMatch(model.Id.Entry, __instance.GetNode<NAscensionPanel>("%AscensionPanel").Ascension, value);
        }
        catch (Exception error)
        {
            GD.PushError("[SpireDuel] " + error);
            ShowSetupMessage(error.Message);
#if SPIREDUEL_TESTS
            if (NativeCheck != null) GD.PushError("[SpireDuel] Native check failed: " + error.Message);
#endif
        }
        return false;
    }

    private static void ShowSetupMessage(string message)
    {
        setupMessage?.SetTextAutoSize(message);
        setupMessage?.Show();
    }

    internal static Font DuelFont(FontType type)
    {
        var lang = LocManager.Instance?.Language ?? "eng";
        if (FontManager.NeedsFontSubstitution(lang)) return FontManager.GetSubstituteFont(lang, type);
        return GD.Load<Font>(type == FontType.Bold ? "res://themes/kreon_bold_glyph_space_one.tres" :
            "res://themes/kreon_regular_shared.tres");
    }

    private static string ReadRuntimeRoot()
    {
        string config = Path.Combine(ModPath, "SpireDuel.cfg");
        if (File.Exists(config) && JsonSerializer.Deserialize<WorkerConfig>(File.ReadAllText(config)) is { } settings &&
            !string.IsNullOrWhiteSpace(settings.RuntimeRoot))
            return settings.RuntimeRoot;
        string local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "SpireDuel", "runtime");
    }

#if SPIREDUEL_TESTS
    private static void CheckMenuTest(NMainMenu menu)
    {
        if (NativeCheck == null || Time.GetTicksMsec() < nextNativeStep) return;
        if (WorkshopUndo == "RestartTravel")
        {
            if (nativeTestStep != NativeCheckStage.MainMenu || menuButton?.IsVisibleInTree() != true) return;
            string match = SavedDuel() ?? throw new InvalidOperationException("The floor restart fixture is missing.");
            nativeTestStep = NativeCheckStage.Match;
            _ = ResumeNativeDuel(match);
            return;
        }
        if (CheckResumeMenu()) return;
        switch (nativeTestStep)
        {
            case NativeCheckStage.MainMenu:
                if (menuButton == null || !menuButton.IsVisibleInTree() || menu.SubmenuStack.SubmenusOpen) return;
                if (WorkshopUndo == "Installed")
                    ConfigureInstalledSpeed();
                var singleplayer = menu.GetNode<NMainMenuTextButton>("MainMenuTextButtons/SingleplayerButton");
                if (menuButton.GetIndex() + 1 != singleplayer.GetIndex() ||
                    menuButton.GetChild<MegaLabel>(0).Text != DisplayName)
                    throw new InvalidOperationException($"{DisplayName} must appear directly above Singleplayer.");
                SaveCheckImage("01-main-menu");
                menuButton.ForceClick();
                nativeTestStep = NativeCheckStage.Modes;
                break;
            case NativeCheckStage.Modes:
                if (duelModes == null || menu.SubmenuStack.Peek() != duelModes) return;
                SaveCheckImage("02-standard");
                duelModes.GetNode<NSubmenuButton>("%StandardButton").ForceClick();
                nativeTestStep = DeathDemo ? NativeCheckStage.Character : NativeCheckStage.CharacterBack;
                break;
            case NativeCheckStage.CharacterBack:
                if (duelSelect == null || menu.SubmenuStack.Peek() != duelSelect) return;
                if (worker == null || worker.Process.HasExited)
                    throw new InvalidOperationException("The first character screen did not launch AI warmup.");
                if (worker.Parking.HasVisiblePopupOnDesktop())
                    throw new InvalidOperationException("The AI startup window was visible on the desktop.");
                if (!File.Exists(Path.Combine(worker.Match, "warm-ready"))) return;
                duelSelect.GetNode<NBackButton>("BackButton").ForceClick();
                nativeTestStep = NativeCheckStage.ModesAgain;
                break;
            case NativeCheckStage.ModesAgain:
                if (duelModes == null || menu.SubmenuStack.Peek() != duelModes) return;
                if (worker != null || !File.Exists(Path.Combine(NativeCheck, "warmup-back", "cancel")))
                    throw new InvalidOperationException("Backing out of character selection did not cancel AI warmup.");
                if (stoppingWorkers.Count != 0) return;
                if (!ReferenceEquals(SaveManager.Instance, originalSave) || ordinaryRunSaves != null)
                    throw new InvalidOperationException("Backing out of character selection did not restore the regular save.");
                duelModes.GetNode<NSubmenuButton>("%StandardButton").ForceClick();
                nativeTestStep = NativeCheckStage.Character;
                break;
            case NativeCheckStage.Character:
                if (duelSelect == null || menu.SubmenuStack.Peek() != duelSelect) return;
                var character = CharacterButtons(duelSelect).First(option => option.Character?.Id.Entry == "SILENT");
                if (character.IsLocked) throw new InvalidOperationException("Duel character selection must remain unlocked.");
                character.Select();
                duelSelect.GetNode<NAscensionPanel>("%AscensionPanel").SetAscensionLevel(2);
                seedInput!.Text = Environment.GetEnvironmentVariable("STS2_DUEL_SEED") ?? "7MYM8ZF79Q";
                nativeTestStep = NativeCheckStage.Start;
                break;
            case NativeCheckStage.Start:
                if (duelSelect == null) return;
                if (worker == null || worker.Process.HasExited)
                    throw new InvalidOperationException("AI warmup ended before character confirmation.");
                if (worker.Parking.HasVisiblePopupOnDesktop())
                    throw new InvalidOperationException("The AI startup window was visible on the desktop.");
                if (!File.Exists(Path.Combine(worker.Match, "warm-ready"))) return;
                if (File.Exists(Path.Combine(worker.Match, "match.json")) || File.Exists(Path.Combine(worker.Match, "start")))
                    throw new InvalidOperationException("AI started a run before the character was confirmed.");
                GD.Print("[SpireDuel] AI game and inference server ready before confirmation with no visible startup popup");
                SaveCheckImage("03-character");
                nativeTestStep = NativeCheckStage.Match;
                duelSelect.GetNode<NConfirmButton>("ConfirmButton").ForceClick();
                if (ResumeCheck)
                {
                    File.WriteAllText(Path.Combine(folder, "cancel"), "");
                    resumeCheckStep = ResumeCheckStep.Save;
                }
                break;
            case NativeCheckStage.Returned:
                nativeTestStep = NativeCheckStage.Done;
                bool restored = ReferenceEquals(SaveManager.Instance, originalSave) &&
                    originalRunHash == Fingerprint(originalRunPath) && ordinaryRunSaves == null;
                var normalModes = menu.OpenSingleplayerSubmenu();
                bool standardMenuAvailable = normalModes != duelModes &&
                    normalModes.GetNode<NSubmenuButton>("%DailyButton").Visible;
                string tested = DisplayServer.GetName() == "headless" || AdviceCheck
                    ? "Native menu, warmup, shared seed, and save isolation verified"
                    : "Native menu, shared seed, spectator, and save isolation verified";
                GD.Print(restored && standardMenuAvailable ? "[SpireDuel] " + tested :
                    "[SpireDuel] Native check failed: player save was not restored");
                break;
        }
        nextNativeStep = Time.GetTicksMsec() + 800;
    }

    private static void SaveCheckImage(string file)
    {
        if (NativeCheck == null || DisplayServer.GetName() == "headless") return;
        using var image = tree.Root.GetTexture().GetImage();
        image.SavePng(Path.Combine(NativeCheck, file + ".png"));
    }

#endif

    private static Process CreateLauncher(string runtimeRoot, string log, params string[] options)
    {
        using var host = Process.GetCurrentProcess();
        string gamePath = Path.GetDirectoryName(host.MainModule!.FileName)!;
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = ModPath,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            },
        };
        foreach (var arg in new[] {
            "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(ModPath, "Start-Duel.ps1"),
            "-RuntimeRoot", runtimeRoot, "-HostProcessId", host.Id.ToString(), "-GamePath", gamePath,
            "-GameLanguage", LocManager.Instance?.Language ?? "eng",
        }) process.StartInfo.ArgumentList.Add(arg);
        foreach (string option in options) process.StartInfo.ArgumentList.Add(option);
        var logGuard = new object();
        DataReceivedEventHandler logLine = (_, line) =>
        {
            if (line.Data == null) return;
            lock (logGuard) { File.AppendAllText(log, line.Data + "\n"); }
        };
        process.OutputDataReceived += logLine;
        process.ErrorDataReceived += logLine;
        return process;
    }

    private static void StartLauncher(Process process)
    {
        if (!process.Start()) throw new InvalidOperationException(DuelText.Get("대결 준비 프로세스를 열지 못했습니다.", "Could not start duel preparation.", "无法启动对决准备进程。"));
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    private static void PrepareAtMainMenu()
    {
        if (preparationAttempted || OS.GetName() != "Windows") return;
        preparationAttempted = true;
        try
        {
            string runtime = ReadRuntimeRoot();
            if (AdviceSession.IsBundledReady(runtime) &&
                File.Exists(Path.Combine(runtime, "prepared")) &&
                File.Exists(Path.Combine(runtime, "game", "SlayTheSpire2.exe"))) return;
            if (!File.Exists(Path.Combine(ModPath, "SpireDuel.AI-v1.zip"))) return;
            Directory.CreateDirectory(runtime);
            preparation = CreateLauncher(runtime, Path.Combine(runtime, "preparation.log"), "-PrepareOnly");
            StartLauncher(preparation);
            GD.Print("[SpireDuel] Preparing first-run files from the main menu");
        }
        catch (Exception error)
        {
            preparation?.Dispose();
            preparation = null;
            GD.PushWarning("[SpireDuel] " + error.Message);
        }
    }

    private static void PrepareOpponent(string match)
    {
        if (worker?.Match == match)
        {
            if (!worker.Process.HasExited) return;
            StopNativeWorker();
            ClearOpponentMarkers(match);
        }
        if (OS.GetName() != "Windows")
            throw new PlatformNotSupportedException(DuelText.Get("현재 AI 관전창은 Windows용입니다.", "The AI spectator window is available on Windows.", "AI 观战窗口目前支持 Windows。"));
        if (!File.Exists(Path.Combine(ModPath, "SpireDuel.AI-v1.zip")))
            throw new InvalidOperationException(DuelText.Get("{0} 설치 폴더에 내장 AI 파일이 없습니다.", "The bundled AI files are missing from the {0} folder.", "{0} 安装目录中缺少内置 AI 文件。", DisplayName));
        StopNativeWorker();
        Directory.CreateDirectory(match);
        var nextParking = new CaptureParkingWindow();
        SpectatorDock? nextDock = null;
        Process? process = null;
        try
        {
            SaveWorkerProfile(match);
            nextDock = new SpectatorDock(tree, match);
            process = CreateLauncher(ReadRuntimeRoot(), Path.Combine(match, "worker.log"), "-NativeMatch", match,
                "-WarmNative", "-ParentWindow", nextParking.Handle.ToInt64().ToString());
            StartLauncher(process);
        }
        catch
        {
            nextDock?.Dispose();
            nextParking.Dispose();
            process?.Dispose();
            throw;
        }
        dock = nextDock;
        worker = new NativeWorker(match, process, nextParking);
        GD.Print($"[SpireDuel] Warming up the AI from character selection in {match}");
    }

    private static void StartNativeMatch(string selectedCharacter, int selectedAscension, string selectedSeed)
    {
        if (folder.Length != 0 || RunManager.Instance.IsInProgress)
            throw new InvalidOperationException(DuelText.Get("메인 메뉴에서 새 대결을 시작할 수 있습니다.", "Start a new duel from the main menu.", "请在主菜单中开始新的对决。"));
        var match = pendingMatch ?? throw new InvalidOperationException(DuelText.Get("캐릭터 선택 화면을 다시 열어 주세요.", "Reopen the character selection screen.", "请重新打开角色选择界面。"));
        var localSeed = selectedSeed.Length != 0 ? selectedSeed : NewSeed();
        Directory.CreateDirectory(match);
        var settings = new MatchSettings(selectedCharacter, selectedAscension, localSeed);
        WriteMatchJson(Path.Combine(match, "match.json"), settings);
        BeginNativeMatch(match, settings);
        try { PrepareOpponent(match); }
        catch (Exception error) { RetryOpponent(null, error.Message); }
    }

    private static void BeginNativeMatch(string match, MatchSettings settings)
    {
        confirmAt = Time.GetTicksMsec();
        opponentStartDeadline = confirmAt + 125000;
        folder = match;
        review = new DuelReview(match, resumeMatch);
        seed = settings.seed;
        character = settings.character;
        ascension = settings.ascension;
        if (menuButton != null) menuButton.Hide();
        if (currentMenu != null) currentMenu.ProcessMode = Node.ProcessModeEnum.Disabled;
        self = (resumeProgress ?? new Progress(Phase.Ready)) with { Phase = Phase.Ready };
        peer = DuelRules.Loading;
        result = Result.Pending;
        if (DisplayServer.GetName() != "headless")
            loadingOverlay = new DuelLoadingOverlay(tree, () => { _ = ReturnToMenuAsync(); },
                () => RetryOpponent(peer, DuelText.Get("사용자가 다시 시도했습니다.", "The player retried.", "玩家已重试。")));
        CreateScoreboard();
        Render();
        Publish();
        GD.Print($"[SpireDuel] Match confirmed in {match}");
    }

    private static string NewSeed()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return string.Create(10, alphabet, static (buffer, choices) =>
        {
            for (var i = 0; i < buffer.Length; i++)
                buffer[i] = choices[System.Security.Cryptography.RandomNumberGenerator.GetInt32(choices.Length)];
        });
    }

    private static void UseDuelSave(string match)
    {
        var save = SaveManager.Instance;
        var location = DuelSaveLocation(match);
        var store = new GodotFileIo(location);
        // Keep the same slot layout so a duel saved in an earlier build is resumable.
        var savePath = RunSaveManager.GetRunSavePath(1, RunSaveManager.runSaveFileName);
        store.CreateDirectory(Path.GetDirectoryName(savePath)!);
        var duelRunSaves = new RunSaveManager(1, store, new MigrationManager(store), forceSynchronous: true);
        var previous = (RunSaveManager)RunSaveManagerField.GetValue(save)!;
        RunSaveManagerField.SetValue(save, duelRunSaves);
        ordinaryRunSaves = previous;
        nativeSave = save;
    }

    private static SaveManager CreateIsolatedSave(string location)
    {
        Directory.CreateDirectory(ProjectSettings.GlobalizePath(location));
        var store = new GodotFileIo(location);
        var save = new SaveManager(store, true);
        save.InitSettingsData();
        var regularGraphics = SaveManager.Instance.SettingsSave;
        save.SettingsSave.Msaa = regularGraphics.Msaa;
        save.SettingsSave.LimitFpsInBackground = regularGraphics.LimitFpsInBackground;
        save.InitProfileId();
        if (save.CurrentProfileId != 1) save.SwitchProfileId(1);
        var progressPath = ProgressSaveManager.GetProgressPathForProfile(save.CurrentProfileId);
        store.CreateDirectory(Path.GetDirectoryName(progressPath)!);
        store.WriteFile(progressPath, PlayerProgressJson(store));
        save.InitProgressData();
        save.InitPrefsData();
        save.PrefsSave.UploadData = false;
        return save;
    }

    private static string PlayerProgressJson(GodotFileIo store)
    {
        var progress = SaveManager.Instance.Progress.ToSerializable();
        progress.SchemaVersion = new MigrationManager(store).GetLatestVersion<SerializableProgress>();
        return JsonSerializationUtility.ToJson(progress);
    }

    private static void SaveWorkerProfile(string match)
    {
        var gameModRoot = Path.Combine(Path.GetDirectoryName(OS.GetExecutablePath())!, "mods");
        var mods = ModManager.GetLoadedMods()
            .Where(mod => mod.manifest?.id is not (null or "SpireDuel" or "SpireAdvisor"))
            .Select(mod =>
            {
                var manifest = mod.manifest!;
                var path = Path.GetFullPath(mod.path);
                bool shared = path.Equals(gameModRoot, StringComparison.OrdinalIgnoreCase) ||
                    ModManager.Mods.Count(candidate => candidate.path == mod.path) > 1;
                return new WorkerMod(manifest.id!, path, shared
                    ? [manifest.id + ".json", manifest.id + ".dll", manifest.id + ".pck",
                        ..ExtraCompanionFiles(manifest, "extraDlls"), ..ExtraCompanionFiles(manifest, "extraPcks")] : null);
            }).ToArray();
        var accountPath = ProjectSettings.GlobalizePath(UserDataPathProvider.GetAccountScopedBasePath("mod_data"));
        var profile = new WorkerProfile(PlayerProgressJson(new GodotFileIo(DuelSaveLocation(match))),
            JsonSerializationUtility.ToJson(SaveManager.Instance.PrefsSave), mods,
            ProjectSettings.GlobalizePath("user://mod_configs"), accountPath);
        WriteMatchJson(Path.Combine(match, "player-profile.json"), profile);
        WriteMatchJson(Path.Combine(match, AiTimingFile), LoadAiTiming());
    }

    private static IEnumerable<string> ExtraCompanionFiles(ModManifest manifest, string field) =>
        AccessTools.Field(typeof(ModManifest), field)?.GetValue(manifest) as IEnumerable<string> ?? [];

    private static void CheckOpponentProcess()
    {
        if (changingOpponent || suspendingMatch || terminalOpponent || worker == null) return;
        if (peer.Phase is Phase.Cleared or Phase.Defeated) return;
        var reason = worker.Process.HasExited || peer.Phase is Phase.Error or Phase.Cancelled
            ? DuelText.Get("AI 실행이 중단됐습니다.", "The AI stopped running.", "AI 已停止运行。")
            : peer.Phase != Phase.Playing && Time.GetTicksMsec() >= opponentStartDeadline
                ? DuelText.Get("AI 준비 시간이 초과됐습니다.", "AI preparation timed out.", "AI 准备超时。") : null;
        if (reason == null) return;
        if (launching && !started) return;
        if (opponentRetries == 0)
        {
            RetryOpponent(peer, reason);
            return;
        }
        StopNativeWorker();
        peer = peer with { Phase = Phase.Error, Room = reason + DuelText.Get(" · worker.log 확인", " · See worker.log", " · 请查看 worker.log"), SpectatorOpen = null };
    }

    private static async void RetryOpponent(Progress? previous, string reason)
    {
        if (launching && !started || changingOpponent || folder.Length == 0) return;
        changingOpponent = true;
        opponentRetries++;
        result = Result.Pending;
        if (!started) self = self with { Phase = Phase.Ready, Room = "" };
        peer = DuelRules.Loading;
        GD.Print("[SpireDuel] Retrying AI startup: " + reason);
        try { await RestartOpponent(previous, Time.GetTicksMsec()); }
        catch (Exception error) { if (folder.Length != 0) Fail(error); }
        finally { changingOpponent = false; }
    }

    private static void StopNativeWorker()
    {
        if (worker == null) return;
        try { File.WriteAllText(Path.Combine(worker.Match, "cancel"), ""); }
        catch (IOException) { }
        dock?.Dispose();
        dock = null;
        if (worker.Process.HasExited) worker.Dispose();
        else stoppingWorkers.Add(worker);
        worker = null;
    }

    private static void ReapWorkers()
    {
        if (preparation?.HasExited == true)
        {
            preparation.Dispose();
            preparation = null;
        }
        stoppingWorkers.RemoveAll(stopping =>
        {
            if (!stopping.Process.HasExited) return false;
            stopping.Dispose();
            return true;
        });
    }

    private static async Task ReturnToMenuAsync()
    {
        if (returning) return;
        if (nativeSave == null)
        {
            EndNativeMatch();
            return;
        }
        returning = true;
        try { await game.ReturnToMainMenu(); }
        catch (Exception error)
        {
            returning = false;
            GD.PushError("[SpireDuel] " + error);
        }
    }

    private static void BeforeMainMenuLoads()
    {
        if (nativeHost) EndNativeMatch();
    }

    private static void RestoreOrdinarySave()
    {
        if (nativeSave != null)
        {
            RunSaveManagerField.SetValue(nativeSave, ordinaryRunSaves);
            ordinaryRunSaves = null;
            SaveManager.ClearInstanceForTesting();
            nativeSave = null;
        }
    }

    private static void EndNativeMatch()
    {
        RestoreOrdinarySave();
        StopNativeWorker();
        if (folder.Length == 0) return;
        ClearManualReplay();
        ResetDeathReplay();
        if (GodotObject.IsInstanceValid(currentMenu) && currentMenu!.IsInsideTree())
            currentMenu.ProcessMode = Node.ProcessModeEnum.Inherit;
        hud?.Remove();
        hud = null;
        loadingOverlay?.Close(fade: false);
        loadingOverlay = null;
        trackedRun = null;
        runMissingSince = 0;
        nextAct = null;
        resumeMatch = false;
        resumeProgress = null;
        terminalOpponent = false;
        suspendingMatch = false;
        opponentRetries = 0;
        started = false;
        launching = false;
        returning = false;
        published = null;
        duelModes = null;
        duelSelect = null;
        seedInput = null;
        setupMessage = null;
        pendingMatch = null;
        folder = "";
    }

#if SPIREDUEL_TESTS
    private static string? Fingerprint(string? path) =>
        path != null && File.Exists(path) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : null;

    private static void CheckNativeTest()
    {
        if (NativeCheck == null || Time.GetTicksMsec() < nextNativeStep) return;
        CaptureRetryCheck();
        if (DeathCheck && deathCheckStage != DeathCheckStage.None)
        {
            CheckDeathExperiment();
            return;
        }
        if (result == Result.Cancelled)
        {
            GD.PushError("[SpireDuel] Native check failed: " + self.Room);
            nativeTestStep = NativeCheckStage.Done;
            return;
        }
        if (!started || peer.Phase != Phase.Playing) return;
        if (CheckWorkshopUndo()) return;
        if (CheckResumeRun() || ResumeCheck) return;
        if (DeathDemo)
        {
            if (nativeTestStep != NativeCheckStage.Match || !CheckNativeOpponent()) return;
            if (CombatManager.Instance.IsInProgress) StartDeathExperimentCheck();
            else if (!demoMapChosen) demoMapChosen = EnterFirstTestCombat();
            return;
        }
        if (DisplayServer.GetName() == "headless" || AdviceCheck)
        {
            if (nativeTestStep != NativeCheckStage.Match || !CheckNativeOpponent()) return;
            if (AdviceCheck && !reviewCheckStarted && !CheckAdvice()) return;
            if (ReviewCheck)
            {
                reviewCheckStarted = true;
                AdvanceReviewCheck();
                return;
            }
            if (DeathCheck)
            {
                StartDeathExperimentCheck();
                return;
            }
            nativeTestStep = NativeCheckStage.Returned;
            _ = ReturnToMenuAsync();
            return;
        }
        if (hud == null || dock == null) return;
        if (nativeTestStep == NativeCheckStage.Detached)
        {
            if (!dock.IsDetached) throw new InvalidOperationException("The detached spectator closed before verification.");
            CheckWatchRate("Detached", 60);
            dock.VerifyDetached(Path.Combine(NativeCheck, "06-detached-watch.png"));
            GD.Print("[SpireDuel] Native external watch window received live frames and reattached on close");
            Engine.MaxFps = 30;
            SampleWatchRate(NativeCheckStage.ChangedRate);
            return;
        }
        if (nativeTestStep == NativeCheckStage.ChangedRate)
        {
            CheckWatchRate("In-game after changing the cap", 30);
            tree.Root.Mode = Window.ModeEnum.Windowed;
            tree.Root.Size = new Vector2I(1280, 720);
            SaveManager.Instance.SettingsSave.Msaa = 4;
            SampleWatchRate(NativeCheckStage.ChangedResolution);
            return;
        }
        if (nativeTestStep == NativeCheckStage.ChangedResolution)
        {
            CheckWatchResolution();
            using var reader = new StreamReader(new FileStream(Path.Combine(folder, "ai", "game.log"),
                FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite));
            if (!reader.ReadToEnd().Contains("AI display: 1280x720, MSAA 4", StringComparison.Ordinal))
                throw new InvalidOperationException("The hidden AI game did not adopt the display changes.");
            nativeTestStep = NativeCheckStage.Returned;
            _ = ReturnToMenuAsync();
            return;
        }
        if (nativeTestStep == NativeCheckStage.WatchClosed && dock.IsOpen == false)
        {
            if (dock.IsInGameVisible || dock.IsDetached || dock.FramesShown != watchSampleFrames)
                throw new InvalidOperationException("Closing the spectator must hide the view and pause the feed.");
            SaveCheckImage("04-duel-panel");
            hud.Watch.EmitSignal(Button.SignalName.Pressed);
            SampleWatchRate(NativeCheckStage.WatchOpened);
            return;
        }
        if (nativeTestStep == NativeCheckStage.WatchOpened && dock.IsOpen == true)
        {
            var mode = DisplayServer.WindowGetMode();
            if (mode is not (DisplayServer.WindowMode.Fullscreen or DisplayServer.WindowMode.ExclusiveFullscreen))
                throw new InvalidOperationException("In-game spectator needs to be verified with the test host in fullscreen.");
            CheckWatchResolution();
            CheckWatchRate("Fullscreen", 60);
            SaveCheckImage("05-fullscreen-watch");
            dock.DetachButton.EmitSignal(Button.SignalName.Pressed);
            if (!dock.IsDetached) throw new InvalidOperationException("The detach action did not show the external spectator.");
            SampleWatchRate(NativeCheckStage.Detached);
            return;
        }
        if (nativeTestStep == NativeCheckStage.Match && CheckNativeOpponent())
        {
            CheckInitialSpectator();
            hud.Watch.EmitSignal(Button.SignalName.Pressed);
            nativeTestStep = NativeCheckStage.WatchFirstOpened;
            return;
        }
        if (nativeTestStep != NativeCheckStage.WatchFirstOpened || dock.IsOpen != true || dock.FramesShown < 3) return;
        hud.VerifyDrag();
        hud.Watch.EmitSignal(Button.SignalName.Pressed);
        watchSampleFrames = dock.FramesShown;
        nativeTestStep = NativeCheckStage.WatchClosed;
        nextNativeStep = Time.GetTicksMsec() + 950;
    }

    private static bool CheckAdvice()
    {
        var guide = adviceGuide ?? throw new InvalidOperationException("The solo advice guide did not open.");
        switch (adviceCheckStage)
        {
            case AdviceCheckStage.CollapseHud:
                CheckInitialSpectator();
                hud!.VerifyCollapse();
                adviceCheckStage = AdviceCheckStage.HudCollapsed;
                nextNativeStep = Time.GetTicksMsec() + 350;
                break;
            case AdviceCheckStage.HudCollapsed:
                SaveCheckImage("05-collapsed-hud");
                hud!.VerifyExpand();
                GD.Print("[SpireDuel] Duel HUD collapsed to an icon and restored its controls");
                adviceCheckStage = AdviceCheckStage.Settings;
                break;
            case AdviceCheckStage.Settings:
                CheckInitialSpectator();
                guide.VerifyLayout();
                guide.SetOptions(new AdviceSettings());
                VerifyAdviceRules();
                hud!.Settings!.EmitSignal(Button.SignalName.Pressed);
                hud.AdvicePanel!.VerifyMasterSwitch();
                adviceCheckStage = AdviceCheckStage.AskEvent;
                nextNativeStep = Time.GetTicksMsec() + 350;
                break;
            case AdviceCheckStage.AskEvent:
                SaveCheckImage("06-advice-settings");
                hud!.AdvicePanel!.VerifyBack();
                if (guide.CurrentAdvice.Length != 0 || guide.AllowanceText != DuelText.Get("남은 조언 10/10회", "Advice left 10/10", "建议剩余 10/10 次"))
                    throw new InvalidOperationException("The guide must start with ten manual uses and no advice.");
                guide.Ask.EmitSignal(Button.SignalName.Pressed);
                adviceCheckStage = AdviceCheckStage.EventAdvice;
                break;
            case AdviceCheckStage.EventAdvice:
                if (guide.CurrentAdvice is not { Length: > 0 } eventAdvice) return false;
                guide.VerifyLayout();
                if (guide.AllowanceText != DuelText.Get("남은 조언 9/10회", "Advice left 9/10", "建议剩余 9/10 次"))
                    throw new InvalidOperationException("The visible advice count did not decrement.");
                GD.Print($"[SpireDuel] Button-triggered event advice for {character}: {eventAdvice}");
                adviceCheckStage = AdviceCheckStage.ManualScreenshot;
                nextNativeStep = Time.GetTicksMsec() + 350;
                break;
            case AdviceCheckStage.ManualScreenshot:
                var option = NRun.Instance?.EventRoom?.Layout?.OptionButtons.FirstOrDefault(button =>
                    button.IsEnabled && !button.IsQueuedForDeletion() && button.Option != null);
                if (option == null) return false;
                SaveCheckImage("06-manual-advice");
                option.ForceClick();
                hud!.Settings!.EmitSignal(Button.SignalName.Pressed);
                hud.AdvicePanel!.VerifyAlwaysSwitch();
                adviceCheckStage = AdviceCheckStage.Map;
                break;
            case AdviceCheckStage.Map:
                if (!EnterFirstTestCombat()) return false;
                adviceCheckStage = AdviceCheckStage.CombatAdvice;
                break;
            case AdviceCheckStage.CombatAdvice:
                if (!CombatManager.Instance.IsInProgress || guide.CurrentAdvice is not { Length: > 0 } combatAdvice ||
                    (!combatAdvice.Contains(DuelText.Get(" 사용", "Play ", "使用"), StringComparison.Ordinal) &&
                     !combatAdvice.Contains(AdviceText.ReviewLabel("End turn"), StringComparison.Ordinal))) return false;
                GD.Print($"[SpireDuel] Automatic combat advice for {character}: {combatAdvice}");
                adviceCheckStage = AdviceCheckStage.Screenshot;
                nextNativeStep = Time.GetTicksMsec() + 500;
                break;
            case AdviceCheckStage.Screenshot:
                guide.VerifyLayout();
                if (guide.AllowanceText != DuelText.Get("상시 조언 · 무제한", "Auto advice · Unlimited", "自动 · 不限"))
                    throw new InvalidOperationException("Automatic advice should show its unlimited availability.");
                SaveCheckImage("07-character-advice");
                guide.SetOptions(new AdviceSettings());
                if (guide.AllowanceText != DuelText.Get("남은 조언 9/10회", "Advice left 9/10", "建议剩余 9/10 次"))
                    throw new InvalidOperationException("Automatic advice used a manual advice charge.");
                hud!.Watch.EmitSignal(Button.SignalName.Pressed);
                adviceCheckStage = AdviceCheckStage.Watch;
                break;
            case AdviceCheckStage.Watch:
                if (dock is not { IsInGameVisible: true, FramesShown: >= 3 }) return false;
                SaveCheckImage("08-ai-spectator");
                hud!.VerifyCollapse();
                if (!dock.IsInGameVisible) throw new InvalidOperationException("Collapsing the duel HUD also closed the spectator.");
                hud.VerifyExpand();
                hud!.Watch.EmitSignal(Button.SignalName.Pressed);
                if (dock.IsOpen || dock.IsInGameVisible)
                    throw new InvalidOperationException("The spectator could not be closed again.");
                GD.Print("[SpireDuel] Verified the spectator starts closed, opens with video, and closes again");
                return true;
        }
        return false;
    }

    private static bool EnterFirstTestCombat()
    {
        var map = NMapScreen.Instance;
        if (map is not { IsOpen: true, IsTravelEnabled: true, IsTraveling: false })
        {
            var layout = NRun.Instance?.EventRoom?.Layout;
            var option = layout?.OptionButtons.FirstOrDefault(button => button.IsVisibleInTree() && button.IsEnabled &&
                !button.IsQueuedForDeletion() && button.Option != null);
            if (option != null) option.ForceClick();
            else if (layout is NAncientEventLayout ancient &&
                AccessTools.Field(typeof(NAncientEventLayout), "_dialogueHitbox").GetValue(ancient) is
                    NClickableControl { Visible: true, IsEnabled: true } dialogue)
                dialogue.EmitSignal(NClickableControl.SignalName.Released, dialogue);
            return false;
        }
        var point = DescendantMapPoints(map).FirstOrDefault(item => item.IsEnabled && item.Point.PointType == MapPointType.Monster);
        if (point == null) throw new InvalidOperationException("Test map needs a selectable encounter.");
        map.OnMapPointSelectedLocally(point);
        return true;
    }

    private static void VerifyAdviceRules()
    {
        string example = DuelText.Get("Play 강타 -> 압축벌레", "Play Bash -> Slime", "Play 痛击 -> 史莱姆");
        var line = AdviceText.Format("IRONCLAD", example, 0);
        if (line.Text != DuelText.Get("압축벌레에게 강타를 사용해라.", "No hesitation. Play Bash on Slime.", "别犹豫。对史莱姆使用痛击。") ||
            line.Highlights.Length != 2)
            throw new InvalidOperationException("Highlight only the names in the advice sentence.");
        foreach (string speaker in new[] { "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL" })
        {
            var variants = Enumerable.Range(0, DuelText.Language == "kor" ? 6 : 2)
                .Select(index => AdviceText.Format(speaker, example, (uint)index)).ToArray();
            var names = DuelText.Get("압축벌레|강타", "Bash|Slime", "史莱姆|痛击").Split('|');
            if (variants.Select(exampleLine => exampleLine.Text).Distinct(StringComparer.Ordinal).Count() != variants.Length ||
                variants.Any(exampleLine => !exampleLine.Highlights.Select(span => exampleLine.Text.Substring(span.Start, span.Length))
                    .SequenceEqual(names)))
                throw new InvalidOperationException("Each character needs varied advice with both names still highlighted.");
        }
        var allowance = new AdviceAllowance();
        string check = Guid.NewGuid().ToString("N");
        allowance.Begin("verification", check);
        for (ulong i = 1; i <= 10; i++)
            if (!allowance.TrySpend(i) || !allowance.TrySpend(i))
                throw new InvalidOperationException("The manual advice limit blocked an allowed decision.");
        var resumed = new AdviceAllowance();
        resumed.Begin("verification", check);
        if (resumed.Remaining != 0 || resumed.TrySpend(11))
            throw new InvalidOperationException("More than ten manual advice decisions were permitted after reloading.");
        resumed.Begin("verification", check + "-next");
        if (resumed.Remaining != 10) throw new InvalidOperationException("A new run did not restore the manual advice limit.");
    }

    private static void CheckInitialSpectator()
    {
        if (dock is not { IsOpen: false, IsInGameVisible: false, IsDetached: false, FramesShown: 0 } ||
            hud?.Watch is not { Disabled: false } watch || watch.Text != DuelText.Get("AI 관전", "Watch AI", "观看 AI"))
            throw new InvalidOperationException("The spectator must start collapsed with the watch button available.");
    }

    private static bool CheckNativeOpponent()
    {
        var path = Path.Combine(folder, "ai", "game.log");
        if (!File.Exists(path)) return false;
        string log;
        using (var reader = new StreamReader(new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite)))
            log = reader.ReadToEnd();
        if (!log.Contains($"[SpireDuel] ai started {character} A{ascension} {seed}", StringComparison.Ordinal) ||
            !log.Contains("[SpectatorFrame] AI renderer is attached to a hidden startup host", StringComparison.Ordinal) ||
            !ReferenceEquals(SaveManager.Instance, nativeSave)) return false;
        string workerSettings = Path.Combine(folder, "ai", "roaming", "SlayTheSpire2", "default", "190902", "settings.save");
        using var languageCheck = JsonDocument.Parse(File.ReadAllText(workerSettings));
        if (languageCheck.RootElement.GetProperty("language").GetString() != LocManager.Instance.Language)
            throw new InvalidOperationException("The AI spectator must use the player's game language.");
        if (!ReferenceEquals(nativeSave, originalSave) || ordinaryRunSaves == null ||
            Fingerprint(originalRunPath) != originalRunHash && !ResumeCheck)
            throw new InvalidOperationException("The duel must share the existing profile and keep the ordinary run file.");
        if (character != "SILENT" || ascension != 2)
            throw new InvalidOperationException("Duel launch did not use the character selection and ascension controls.");
        return true;
    }

    private static void SampleWatchRate(NativeCheckStage stage)
    {
        watchSampleStart = Time.GetTicksMsec();
        watchSampleFrames = dock!.FramesShown;
        watchSamplePublished = dock.FramesPublished;
        watchSampleHostFrames = Engine.GetProcessFrames();
        nativeTestStep = stage;
        nextNativeStep = watchSampleStart + 3000;
    }

    private static void CheckWatchRate(string mode, int cap)
    {
        int target = dock!.TargetFps;
        double seconds = (Time.GetTicksMsec() - watchSampleStart) / 1000.0;
        double delivered = (dock.FramesShown - watchSampleFrames) / seconds;
        double published = (dock.FramesPublished - watchSamplePublished) / seconds;
        double host = (Engine.GetProcessFrames() - watchSampleHostFrames) / seconds;
        GD.Print($"[SpireDuel] {mode} spectator: {delivered:F1} FPS, target {target}, game cap {cap}, source {published:F1}, player {host:F1}");
        double available = Math.Min(target, Math.Min(published, host));
        if (target <= 0 || target > cap || (cap == 30 && target != 30) || available < 20 ||
            delivered < available * .82 || delivered > target * 1.10)
            throw new InvalidOperationException($"{mode} spectator did not keep up with the available video frames.");
    }

    private static void CheckWatchResolution()
    {
        using var playerFrame = tree.Root.GetTexture().GetImage();
        var expected = playerFrame.GetSize();
        if (dock!.VideoSize != expected)
            throw new InvalidOperationException($"Spectator video size {dock.VideoSize} did not match the player viewport {expected}.");
        GD.Print($"[SpireDuel] Spectator video matched the player viewport at {expected.X}x{expected.Y}");
    }
#endif
}
