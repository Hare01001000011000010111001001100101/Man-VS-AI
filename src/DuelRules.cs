namespace SpireDuel;

internal enum Phase { Loading, Ready, Playing, Defeated, Cleared, Cancelled, Error }
internal enum Result { Pending, Human, Ai, Draw, Cancelled }

internal sealed record Progress(Phase Phase, int Floor = 0, int Cleared = -1,
    int Hp = 0, int MaxHp = 0, string Room = "", long At = 0, bool? SpectatorOpen = null, int? Score = null);

internal static class DuelRules
{
    internal static readonly Progress Loading = new(Phase.Loading);

    internal static Result Resolve(Progress human, Progress ai)
    {
        if (human.Phase == Phase.Error || ai.Phase == Phase.Error)
            return Result.Cancelled;
        if (human.Phase == Phase.Cleared && ai.Phase == Phase.Cleared)
            return human.Score > ai.Score ? Result.Human : ai.Score > human.Score ? Result.Ai : Result.Draw;
        if (human.Phase == Phase.Defeated && ai.Phase == Phase.Defeated)
            return human.Cleared > ai.Cleared ? Result.Human : ai.Cleared > human.Cleared ? Result.Ai : Result.Draw;
        if (human.Phase == Phase.Defeated && (ai.Phase == Phase.Cleared || ai.Cleared >= human.Floor))
            return Result.Ai;
        if (ai.Phase == Phase.Defeated && (human.Phase == Phase.Cleared || human.Cleared >= ai.Floor))
            return Result.Human;
        if (human.Phase == Phase.Cancelled || ai.Phase == Phase.Cancelled)
            return Result.Cancelled;
        return Result.Pending;
    }

    internal static string ResultLabel(Result result, Progress human, Progress ai)
    {
        bool bothCleared = human.Phase == Phase.Cleared && ai.Phase == Phase.Cleared;
        return result switch
        {
            Result.Human => bothCleared ? DuelText.Get("승리?", "Victory?", "胜利？") : DuelText.Get("승리", "Victory", "胜利"),
            Result.Ai => bothCleared ? DuelText.Get("패배?", "Defeat?", "失败？") : DuelText.Get("패배", "Defeat", "失败"),
            Result.Draw => DuelText.Get("무승부", "Draw", "平局"),
            _ => "",
        };
    }

    internal static bool MayAdvance(bool ai, Progress self, Progress peer, Result result) =>
        self.Phase == Phase.Playing && (!ai || result == Result.Pending &&
            (peer.Cleared >= self.Floor || peer.Phase == Phase.Cleared));
}
