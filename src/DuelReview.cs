using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace SpireDuel;

internal sealed class DuelReview
{
    private const double MinimumChange = .0005;

    internal sealed record Moment(int Floor, int Turn, string Action, double Before, double After,
        string? Context = null, string? Recommendation = null, string Language = "kor")
    {
        internal double Change => After - Before;
        internal bool DiffersFromRecommendation =>
            !string.IsNullOrWhiteSpace(Recommendation) && !string.Equals(Action, Recommendation, StringComparison.Ordinal);
    }

    // Keep reading the Drops array written by older test builds.
    private sealed record SavedReview(int Compared, Moment[]? Drops, Moment? Rise = null);
    private sealed record Question(long Serial, int Episode, int Step, int Floor, int Turn, string Context);
    private sealed record Estimate(Question Question, JsonObject Reply, double WinRate);
    private sealed record ChosenAction(Estimate Estimate, string Label, string? Recommendation);
    private static readonly HashSet<Type> PatchedLoops = new();
    private static FieldInfo? decisionKind;
    private readonly string savePath;
    private Question? sent;
    private Estimate? latest;
    private ChosenAction? chosen;
    private long lastSerial = -1;
    private int episode = -1;
    private bool savePending;
    private bool reportedSaveError;
    internal int Compared { get; private set; }
    internal Moment? BiggestRise { get; private set; }
    internal Moment? BiggestFall { get; private set; }
    internal bool HasEstimate(int floor, int turn) =>
        latest is { } estimate && estimate.Question.Floor == floor && estimate.Question.Turn == turn;

    internal DuelReview(string match, bool resumed)
    {
        savePath = Path.Combine(match, "human-review.json");
        if (!resumed) return;
        try
        {
            if (File.Exists(savePath) && JsonSerializer.Deserialize<SavedReview>(File.ReadAllText(savePath)) is { } saved)
            {
                Compared = Math.Max(0, saved.Compared);
                BiggestFall = saved.Drops
                    ?.Where(moment => moment is { Change: <= -MinimumChange, DiffersFromRecommendation: true } &&
                        HasValidEstimates(moment))
                    .MinBy(moment => moment.Change);
                if (saved.Rise is { Change: >= MinimumChange, DiffersFromRecommendation: true } rise &&
                    HasValidEstimates(rise))
                    BiggestRise = rise;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            GD.PushWarning("[SpireDuel] 대결 복기 파일을 읽지 못했습니다. " + error.Message);
        }
    }

    internal static void Bind(Assembly advisor)
    {
        var loop = advisor.GetType("SpireAdvisor.Advisor.AdvisorLoop");
        if (loop == null || !PatchedLoops.Add(loop)) return;
        decisionKind = AccessTools.Field(loop, "_askedKind");
        var harmony = new Harmony("local.spire.duel.review");
        try
        {
            harmony.Patch(AccessTools.Method(loop, "Step"), postfix: new HarmonyMethod(typeof(DuelReview), nameof(QuestionSent)));
            harmony.Patch(AccessTools.Method(loop, "PollReply"), postfix: new HarmonyMethod(typeof(DuelReview), nameof(ReplyReceived)));
            harmony.Patch(AccessTools.Method(loop, "ResolvePrevious"),
                prefix: new HarmonyMethod(typeof(DuelReview), nameof(BeforeChoiceResolved)),
                postfix: new HarmonyMethod(typeof(DuelReview), nameof(ChoiceResolved)));
        }
        catch (Exception error)
        {
            GD.PushWarning("[SpireDuel] 승률 복기를 시작하지 못했습니다. " + error.Message);
        }
    }

    private static void QuestionSent(object __instance, long ____serial, int ____lastEpisode, int ____askedStep,
        bool ____askedOpen, bool ____shownMapPeek, JsonObject? ____askedReply)
    {
        if (DuelMod.ActiveReview is not { } review || review.lastSerial == ____serial) return;
        review.lastSerial = ____serial;
        if (review.episode != ____lastEpisode)
        {
            review.episode = ____lastEpisode;
            review.latest = null;
            review.chosen = null;
        }
        review.sent = null;
        if (!____askedOpen || ____shownMapPeek || ____askedReply != null) return;
        var run = RunManager.Instance.DebugOnlyGetState()!;
        var combat = CombatManager.Instance;
        int turn = combat.IsInProgress ? combat.DebugOnlyGetState()?.RoundNumber ?? 0 : 0;
        string context = ContextName(run, decisionKind?.GetValue(__instance)?.ToString(), turn);
        review.sent = new Question(____serial, ____lastEpisode, ____askedStep, run.TotalFloor, turn, context);
    }

    private static string ContextName(RunState run, string? kind, int turn)
    {
        if (kind == "Map") return DuelText.Get("경로 선택", "Route Choice", "路线选择");
        if (kind is "Reward" or "CardReward" or "Bundle") return DuelText.Get("보상 선택", "Reward Choice", "奖励选择");
        return run.CurrentRoom switch
        {
            CombatRoom combat when turn > 0 => DuelText.Get("{0} 전투", "{0} Encounter", "战斗：{0}", combat.Encounter.Title.GetFormattedText()),
            EventRoom scene => DuelText.Get("{0} 이벤트", "{0} Event", "事件：{0}", scene.CanonicalEvent.Title.GetFormattedText()),
            { RoomType: RoomType.Shop } => DuelText.Get("상점", "Shop", "商店"),
            { RoomType: RoomType.RestSite } => DuelText.Get("휴식처", "Rest Site", "休息处"),
            { RoomType: RoomType.Treasure } => DuelText.Get("보물", "Treasure", "宝藏"),
            _ => DuelText.Get("선택", "Choice", "选择"),
        };
    }

    private static void BeforeChoiceResolved(bool ____askedOpen, out bool __state) => __state = ____askedOpen;

    private static void ChoiceResolved(bool __state, int ____prevAction, int ____prevStepId,
        JsonObject? ____askedReply, List<string> ____askedLabels)
    {
        if (!__state || DuelMod.ActiveReview is not { } review) return;
        review.chosen = null;
        if (review.latest is not { } estimate || !ReferenceEquals(estimate.Reply, ____askedReply) ||
            estimate.Question.Step != ____prevStepId || ____prevAction < 0 || ____prevAction >= ____askedLabels.Count) return;
        var label = AdviceText.ReviewLabel(____askedLabels[____prevAction]);
        if (!string.IsNullOrWhiteSpace(label))
            review.chosen = new ChosenAction(estimate, label, RecommendedChoice(estimate.Reply, ____askedLabels));
    }

    private static string? RecommendedChoice(JsonObject reply, List<string> labels)
    {
        if (reply["actions"] is not JsonArray actions) return null;
        foreach (var action in actions.OfType<JsonObject>())
        {
            if (action["banned"] is JsonValue blocked && blocked.TryGetValue<bool>(out bool banned) && banned)
                continue;
            if (action["row"] is JsonValue row && row.TryGetValue<int>(out int index) && index >= 0 && index < labels.Count)
                return AdviceText.ReviewLabel(labels[index]);
        }
        return null;
    }

    private static void ReplyReceived(long ____serial, long ____shownSerial, JsonObject? ____reply, JsonObject? ____askedReply)
    {
        if (DuelMod.ActiveReview is not { } review || review.sent is not { } question ||
            question.Serial != ____serial || ____serial != ____shownSerial ||
            ____reply == null || !ReferenceEquals(____askedReply, ____reply) ||
            ReferenceEquals(review.latest?.Reply, ____reply) ||
            ____reply["pwin"] is not JsonValue value || !value.TryGetValue<double>(out double pwin) || !IsWinRate(pwin)) return;

        if (review.chosen is { } prior && question.Episode == prior.Estimate.Question.Episode &&
            question.Step == prior.Estimate.Question.Step + 1)
        {
            var previous = prior.Estimate.Question;
            review.Record(new Moment(previous.Floor, previous.Turn, prior.Label, prior.Estimate.WinRate,
                pwin, previous.Context, prior.Recommendation, DuelText.Language));
        }
        review.chosen = null;
        review.latest = new Estimate(question, ____reply, pwin);
    }

    internal void Record(Moment moment)
    {
        Compared++;
        savePending = true;
        if (!moment.DiffersFromRecommendation) return;

        if (moment.Change >= MinimumChange &&
            (BiggestRise == null || moment.Change > BiggestRise.Change))
            BiggestRise = moment;
        if (moment.Change <= -MinimumChange &&
            (BiggestFall == null || moment.Change < BiggestFall.Change))
            BiggestFall = moment;
    }

    internal void Save()
    {
        if (!savePending) return;
        try
        {
            Moment[] falls = BiggestFall is { } fall ? [fall] : [];
            File.WriteAllText(savePath + ".tmp", JsonSerializer.Serialize(new SavedReview(Compared, falls, BiggestRise)));
            File.Move(savePath + ".tmp", savePath, overwrite: true);
            savePending = false;
            reportedSaveError = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!reportedSaveError) GD.PushWarning("[SpireDuel] 승률 복기를 저장하지 못했습니다. " + error.Message);
            reportedSaveError = true;
        }
    }

    private static bool HasValidEstimates(Moment moment) => IsWinRate(moment.Before) && IsWinRate(moment.After);

    private static bool IsWinRate(double number) => double.IsFinite(number) && number is >= 0 and <= 1;
}

public static partial class DuelMod
{
    private static DuelReview? review;
    internal static DuelReview? ActiveReview =>
        nativeHost && started && !suspendingMatch && self.Phase == Phase.Playing &&
        !RunManager.Instance.HasRunEnded && !IsManualReplay &&
        ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), trackedRun) ? review : null;
}
