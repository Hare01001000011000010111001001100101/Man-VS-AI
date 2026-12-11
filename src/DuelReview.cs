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
        string? Context = null, string? Recommendation = null, string Language = "kor", bool IsCombatTurn = false)
    {
        internal double Change => After - Before;
        internal bool DiffersFromRecommendation =>
            !string.IsNullOrWhiteSpace(Recommendation) && !string.Equals(Action, Recommendation, StringComparison.Ordinal);
    }

    // Keep reading the Drops array written by older test builds.
    private sealed record SavedReview(int Compared, Moment[]? Drops, Moment? Rise = null);
    private readonly record struct CombatTurn(int Episode, int Floor, int Number);
    private sealed record Question(long Serial, int Episode, int Step, int Floor, int Turn, string Context, bool StartsTurn = false)
    {
        internal CombatTurn? TurnKey => Turn > 0 ? new CombatTurn(Episode, Floor, Turn) : null;
    }
    private sealed record Estimate(Question Question, JsonObject Reply, double WinRate);
    private sealed record ChosenAction(Estimate Estimate, string Label, string? Recommendation);
    private static readonly HashSet<Type> PatchedLoops = new();
    private static FieldInfo? decisionKind;
    private readonly string savePath;
    private Question? sent;
    private Estimate? latest;
    private ChosenAction? chosen;
    private CombatTurn? lastAskedTurn;
    private Estimate? turnBaseline;
    private ChosenAction? firstDeviation;
    private long lastSerial = -1;
    private int episode = -1;
    private bool resuming;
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
        resuming = resumed;
        if (!resumed) return;
        try
        {
            if (File.Exists(savePath) && JsonSerializer.Deserialize<SavedReview>(File.ReadAllText(savePath)) is { } saved)
            {
                Compared = Math.Max(0, saved.Compared);
                BiggestFall = saved.Drops
                    ?.Where(moment => moment is { Change: <= -MinimumChange, DiffersFromRecommendation: true } &&
                        CanRank(moment))
                    .MinBy(moment => moment.Change);
                if (saved.Rise is { Change: >= MinimumChange, DiffersFromRecommendation: true } rise &&
                    CanRank(rise))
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
            review.lastAskedTurn = null;
            review.ResetTurn();
        }
        review.sent = null;
        if (!____askedOpen || ____shownMapPeek || ____askedReply != null) return;
        var run = RunManager.Instance.DebugOnlyGetState()!;
        var combat = CombatManager.Instance;
        string? kind = decisionKind?.GetValue(__instance)?.ToString();
        int turn = combat.IsInProgress && run.CurrentRoom is CombatRoom && kind is not ("Map" or "Reward" or "CardReward" or "Bundle")
            ? run.Players[0].PlayerCombatState?.TurnNumber ?? 0
            : 0;
        string context = ContextName(run, kind, turn);
        var question = new Question(____serial, ____lastEpisode, ____askedStep, run.TotalFloor, turn, context);
        bool startsTurn = question.TurnKey != null && question.TurnKey != review.lastAskedTurn && !review.resuming;
        review.lastAskedTurn = question.TurnKey;
        review.resuming = false;
        review.sent = question with { StartsTurn = startsTurn };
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
        if (string.IsNullOrWhiteSpace(label)) return;
        var choice = new ChosenAction(estimate, label, RecommendedChoice(estimate.Reply, ____askedLabels));
        if (estimate.Question.Turn > 0) review.NoteTurnChoice(choice);
        else review.chosen = choice;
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
        var current = new Estimate(question, ____reply, pwin);
        review.ObserveTurn(current);
        review.latest = current;
    }

    private void NoteTurnChoice(ChosenAction choice)
    {
        if (firstDeviation != null || turnBaseline == null ||
            choice.Estimate.Question.TurnKey != turnBaseline.Question.TurnKey ||
            string.IsNullOrWhiteSpace(choice.Recommendation) ||
            string.Equals(choice.Label, choice.Recommendation, StringComparison.Ordinal)) return;
        firstDeviation = choice;
    }

    private void ObserveTurn(Estimate estimate)
    {
        var next = estimate.Question.TurnKey;
        if (next == null)
        {
            ResetTurn();
            return;
        }
        var previous = turnBaseline?.Question.TurnKey;
        if (next == previous) return;
        if (estimate.Question.StartsTurn && previous is { } turn &&
            next.Value == (turn with { Number = turn.Number + 1 }))
        {
            if (firstDeviation is { } deviation)
            {
                Record(new Moment(turn.Floor, turn.Number, deviation.Label, turnBaseline!.WinRate,
                    estimate.WinRate, turnBaseline.Question.Context, deviation.Recommendation, DuelText.Language,
                    IsCombatTurn: true));
            }
            else
            {
                Compared++;
                savePending = true;
            }
        }
        ResetTurn();
        if (estimate.Question.StartsTurn) turnBaseline = estimate;
    }

    private void ResetTurn()
    {
        turnBaseline = null;
        firstDeviation = null;
    }

    internal void ResetAfterReload()
    {
        sent = null;
        latest = null;
        chosen = null;
        lastAskedTurn = null;
        ResetTurn();
    }

    internal void Record(Moment moment)
    {
        Compared++;
        savePending = true;
        if (!moment.DiffersFromRecommendation || !CanRank(moment)) return;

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

    // Old save files have combat samples for single actions. They cannot be compared with complete turns.
    private static bool CanRank(Moment moment) =>
        (moment.Turn == 0 || moment.IsCombatTurn) && IsWinRate(moment.Before) && IsWinRate(moment.After);

    private static bool IsWinRate(double number) => double.IsFinite(number) && number is >= 0 and <= 1;

#if SPIREDUEL_TESTS
    internal static void VerifyTurnGrouping(string match)
    {
        Directory.CreateDirectory(match);
        var review = new DuelReview(match, resumed: false);
        Estimate Sample(int turn, double rate, bool atStart, int floor = 2) =>
            new(new Question(0, 1, 0, floor, turn, "테스트 전투", atStart), new JsonObject(), rate);

        var start = Sample(1, .75, atStart: true);
        review.ObserveTurn(start);
        review.NoteTurnChoice(new ChosenAction(start, "타격을 사용", "타격을 사용"));
        var later = Sample(1, .97, atStart: false);
        review.ObserveTurn(later);
        review.NoteTurnChoice(new ChosenAction(later, "수비를 사용", "무력화를 사용"));
        review.NoteTurnChoice(new ChosenAction(later, "턴을 종료", "타격을 사용"));
        if (review.Compared != 0) throw new InvalidOperationException("A single combat action entered the turn review.");

        var second = Sample(2, .70, atStart: true);
        review.ObserveTurn(second);
        if (review.BiggestFall is not
            { Floor: 2, Turn: 1, IsCombatTurn: true, Before: .75, After: .70, Action: "수비를 사용", Recommendation: "무력화를 사용" } ||
            review.BiggestRise != null || review.Compared != 1)
            throw new InvalidOperationException("The turn review did not use the two opening estimates and first differing choice.");

        review.NoteTurnChoice(new ChosenAction(second, "턴을 종료", "타격을 사용"));
        review.ObserveTurn(Sample(3, .3, atStart: false));
        review.ObserveTurn(Sample(4, .99, atStart: true));
        review.ObserveTurn(Sample(1, .2, atStart: true, floor: 3));
        if (review.Compared != 1)
            throw new InvalidOperationException("A mid-turn, missing or different encounter estimate completed a turn.");

        review.Save();
        var restored = new DuelReview(match, resumed: true);
        if (restored.BiggestFall is not { Turn: 1, IsCombatTurn: true, Before: .75, After: .70 } || restored.Compared != 1)
            throw new InvalidOperationException("A saved turn review did not restore its scoring interval.");
        GD.Print("[SpireDuel] Verified that combat review compares only consecutive turn openings and displays the first deviation");
    }
#endif
}

public static partial class DuelMod
{
    private static DuelReview? review;
    internal static DuelReview? ActiveReview =>
        nativeHost && started && !suspendingMatch && self.Phase == Phase.Playing &&
        !RunManager.Instance.HasRunEnded && !IsManualReplay &&
        ReferenceEquals(RunManager.Instance.DebugOnlyGetState(), trackedRun) ? review : null;
}
