using System;
using System.IO;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace SpireDuel;

public static partial class DuelMod
{
    private static readonly bool ReviewCheck = System.Environment.GetEnvironmentVariable("STS2_DUEL_REVIEW_CHECK") == "1";
    private static bool reviewCheckStarted;
    private static int reviewCheckTurn;

    private static void AdvanceReviewCheck()
    {
        if (review == null) throw new InvalidOperationException("The duel review recorder did not start.");
        if (review.BiggestFall is { Floor: 2, IsCombatTurn: true } fall && fall.Action == AdviceText.ReviewLabel("End turn"))
        {
            GD.Print($"[SpireDuel] Review measured floor 2 from turn {fall.Turn} to turn {fall.Turn + 1}: {fall.Before:P3} -> {fall.After:P3}, {fall.Change * 100:F2} pp");
            VerifyReviewSave();
            DuelReview.VerifyTurnGrouping(Path.Combine(folder, "turn-review-check"));
            StartDeathExperimentCheck();
            return;
        }
        var combat = CombatManager.Instance.DebugOnlyGetState();
        var endTurn = NCombatRoom.Instance?.Ui.EndTurnButton;
        int turn = trackedRun?.Players[0].PlayerCombatState?.TurnNumber ?? 0;
        if (combat == null || endTurn?.IsEnabled != true || turn <= reviewCheckTurn ||
            !review.HasEstimate(2, turn)) return;
        if (reviewCheckTurn >= 3)
            throw new InvalidOperationException("No measured drop followed the verified end-turn actions.");
        reviewCheckTurn = turn;
        endTurn.ForceClick();
    }

    private static void VerifyReviewSave()
    {
        string path = Path.Combine(folder, "review-check");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "human-review.json"),
            """
            {"Compared":4,
             "Drops":[{"Floor":1,"Turn":0,"Action":"추천대로 선택","Recommendation":"추천대로 선택","Before":0.90,"After":0.65},
                      {"Floor":1,"Turn":0,"Action":"유물을 구매","Recommendation":"카드를 구매","Before":0.79,"After":0.73},
                      {"Floor":2,"Turn":1,"Action":"턴을 종료","Recommendation":"무력화를 사용","Before":0.79,"After":0.73},
                      {"Floor":2,"Turn":2,"Action":"턴을 종료","Before":0.73,"After":0.60}],
             "Rise":{"Floor":1,"Turn":0,"Action":"추천대로 선택","Recommendation":"추천대로 선택","Before":0.60,"After":0.80}}
            """);
        var restored = new DuelReview(path, resumed: true);
        if (restored.BiggestFall is not { Floor: 1, Turn: 0 } || restored.BiggestRise != null)
            throw new InvalidOperationException("The review did not retain noncombat history and exclude legacy combat actions.");
        restored.Record(new DuelReview.Moment(3, 0, "카드를 강화", .73, .81, Recommendation: "휴식"));
        restored.Record(new DuelReview.Moment(4, 0, "유물을 구매", .81, .82, Recommendation: "카드를 구매"));
        restored.Record(new DuelReview.Moment(5, 0, "턴을 종료", .82, .8, Recommendation: "타격을 사용"));
        restored.Record(new DuelReview.Moment(6, 0, "카드를 강화", .8, .97, Recommendation: "카드를 강화"));
        restored.Record(new DuelReview.Moment(7, 0, "턴을 종료", .97, .65, Recommendation: "턴을 종료"));
        restored.Record(new DuelReview.Moment(8, 0, "카드를 구매", .65, .95));
        if (restored is not { BiggestRise.Floor: 3, BiggestFall.Floor: 1 })
            throw new InvalidOperationException("A matching or unknown recommendation was recorded in the extremes.");
        restored.Save();
        var resumed = new DuelReview(path, resumed: true);
        if (resumed is not { BiggestRise.Floor: 3, BiggestFall.Floor: 1, Compared: 10 })
            throw new InvalidOperationException("The review did not preserve both extremes after a new save.");
    }

    private static void VerifyReviewPanel()
    {
        if (!ReviewCheck) return;
        if (reviewPanel?.Container.IsVisibleInTree() != true ||
            review is not { BiggestFall: { Floor: 2, IsCombatTurn: true } fall } || fall.Action != AdviceText.ReviewLabel("End turn"))
            throw new InvalidOperationException("The measured fall was not available in the native score review.");
        var captions = reviewPanel.Container.FindChildren("*", "Label", owned: false).OfType<Label>();
        int expectedRises = review.BiggestRise != null ? 1 : 0;
        if (captions.Count(label => label.Text == DuelText.Get("가장 크게 오른 순간", "Biggest Gain", "最大提升")) != expectedRises ||
            captions.Count(label => label.Text == DuelText.Get("가장 크게 떨어진 순간", "Biggest Drop", "最大下降")) != 1)
            throw new InvalidOperationException("An available review entry was missing or a missing entry was shown.");
        var choices = reviewPanel.Container.FindChildren("*", "RichTextLabel", owned: false)
            .OfType<RichTextLabel>().Select(label => label.GetParsedText()).ToArray();
        foreach (var moment in new[] { review.BiggestRise, fall }.OfType<DuelReview.Moment>())
        {
            string expected = DuelText.Get($"AI는 {moment.Recommendation}하길 권했다.\n나는 {moment.Action}했다.",
                $"AI recommendation    {moment.Recommendation}\nYour choice    {moment.Action}",
                $"AI 建议  {moment.Recommendation}\n你的选择  {moment.Action}");
            if (moment.IsCombatTurn)
                expected = DuelText.Get("이 턴의 첫 차이", "First differing choice this turn", "本回合首个不同的选择") + "\n" + expected;
            if (!moment.DiffersFromRecommendation || !choices.Contains(expected))
                throw new InvalidOperationException("The review did not show a choice that differed from the recommendation.");
        }
        var left = reviewPanel.Container.GetGlobalRect();
        var score = nativeGameOver!.GetNode<Control>("%ScoreLineContainer").GetGlobalRect();
        if (left.Position.X < 0 || left.End.X > score.Position.X || left.End.Y > nativeGameOver.GetGlobalRect().End.Y)
            throw new InvalidOperationException($"The review {left} was not positioned on the left of the score {score}.");
        SaveCheckImage("13-duel-winrate-review");
        GD.Print($"[SpireDuel] Verified the filtered review on the left of the native result ({expectedRises} rise, 1 fall)");
    }
}
