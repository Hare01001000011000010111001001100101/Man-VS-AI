using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;

namespace SpireDuel;

public static partial class DuelMod
{
    internal sealed record AiDelay(string Key, string Property, int Default, int Min, string Korean, string English, string Chinese);

    internal static readonly AiDelay[] AiDelays =
    [
        new("autoplay_delay_combat_card_ms", "CombatCardMs", 500, 50, "카드 사용", "Play card", "出牌"),
        new("autoplay_delay_combat_end_turn_ms", "CombatEndTurnMs", 500, 50, "턴 종료", "End turn", "结束回合"),
        new("autoplay_delay_map_ms", "MapMs", 1000, 50, "층 이동", "Choose next floor", "选择下一层"),
        new("autoplay_delay_macro_ms", "MacroMs", 1000, 50, "이벤트 등 선택", "Events and other choices", "事件等选项"),
        new("autoplay_delay_card_select_ms", "CardSelectMs", 700, 50, "카드 선택", "Select card", "选择卡牌"),
        new("autoplay_delay_shop_open_ms", "ShopOpenMs", 600, 600, "상점 열기", "Open shop", "打开商店"),
        new("autoplay_delay_auto_proceed_ms", "AutoProceedMs", 500, 50, "다음 화면", "Proceed", "继续"),
    ];
    internal const int MaxAiDelay = 5000;
    private const string AiTimingFile = "ai-timing.json";
    private static string AiTimingPath => ProjectSettings.GlobalizePath("user://spireduel/" + AiTimingFile);
    private static ulong checkAiTimingAt;
    private static DateTime lastAiTimingFileWrite;
    private static PropertyInfo?[]? timingProperties;
    private static PropertyInfo? endTurnDelayProperty;
    private static FieldInfo? decisionKindField;
    private static FieldInfo? decisionActionsField;
    private static FieldInfo? actionVerbField;

    internal static Dictionary<string, int> LoadAiTiming()
    {
        var saved = ReadMatchJson<Dictionary<string, int>>(AiTimingPath);
        return AiDelays.ToDictionary(delay => delay.Key, delay => saved != null && saved.TryGetValue(delay.Key, out int value)
            ? Math.Clamp(value, delay.Min, MaxAiDelay) : delay.Default);
    }

    internal static void ChangeAiDelay(AiDelay delay, int value)
    {
        var timings = LoadAiTiming();
        timings[delay.Key] = Math.Clamp(value, delay.Min, MaxAiDelay);
        Directory.CreateDirectory(Path.GetDirectoryName(AiTimingPath)!);
        WriteMatchJson(AiTimingPath, timings);
        if (folder.Length != 0) WriteMatchJson(Path.Combine(folder, AiTimingFile), timings);
        if (replayFolder != null) WriteMatchJson(Path.Combine(replayFolder, AiTimingFile), timings);
    }

    private static void InstallAiEndTurnTiming(Type autoplay)
    {
        var computeDelay = AccessTools.Method(autoplay, "ComputeDelayMs");
        if (computeDelay == null) return;
        endTurnDelayProperty = autoplay.GetProperty("CombatEndTurnMs");
        var decisionType = computeDelay.GetParameters()[0].ParameterType;
        decisionKindField = decisionType.GetField("Kind");
        decisionActionsField = decisionType.GetField("Actions");
        var actionType = decisionActionsField?.FieldType.GetGenericArguments().FirstOrDefault();
        actionVerbField = actionType?.GetField("Verb");
        harmony.Patch(computeDelay, postfix: Patch(nameof(UseAiEndTurnDelay)));
    }

    private static void UseAiEndTurnDelay(object __instance, object __0, int __1, ref int __result)
    {
        // Advisor classifies the only available combat action as automatic.
        if (decisionKindField?.GetValue(__0)?.ToString() != "Combat" ||
            decisionActionsField?.GetValue(__0) is not IList actions ||
            actionVerbField?.GetValue(actions[__1])?.ToString() != "EndTurn" ||
            endTurnDelayProperty?.GetValue(__instance) is not int delay) return;
        __result = delay;
    }

    private static void ApplyAiTiming(object autoplay)
    {
        ulong now = Time.GetTicksMsec();
        if (now < checkAiTimingAt) return;
        checkAiTimingAt = now + 400;
        string path = Path.Combine(folder, AiTimingFile);
        DateTime written = File.GetLastWriteTimeUtc(path);
        if (written == lastAiTimingFileWrite || ReadMatchJson<Dictionary<string, int>>(path) is not { } timings) return;
        timingProperties ??= AiDelays.Select(delay => autoplay.GetType().GetProperty(delay.Property)).ToArray();
        for (int i = 0; i < AiDelays.Length; i++)
        {
            var delay = AiDelays[i];
            if (timings.TryGetValue(delay.Key, out int value))
                timingProperties[i]?.SetValue(autoplay, Math.Clamp(value, delay.Min, MaxAiDelay));
        }
        lastAiTimingFileWrite = written;
    }
}
