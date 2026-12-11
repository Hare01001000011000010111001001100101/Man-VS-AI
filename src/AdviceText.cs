using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace SpireDuel;

internal sealed record AdviceLine(string Text, (int Start, int Length)[] Highlights);

internal static class AdviceText
{
    private const char HighlightStart = '\u0001', HighlightEnd = '\u0002';

    // The optional second argument is the Necrobinder's address to Osty in combat.
    private static readonly Dictionary<string, string[]> VoicePatterns = new(StringComparer.Ordinal)
    {
        ["IRONCLAD"] =
        [
            "{0}해라.",
            "망설이지 말고 {0}해.",
            "지금은 {0}하도록.",
            "바로 {0}해라.",
            "우선 {0}하는 거다.",
            "시간 끌지 말고 {0}해.",
        ],
        ["SILENT"] =
        [
            "…{0}해.",
            "조용히 {0}해 둬.",
            "지금은 {0}하는 게 좋아.",
            "때를 놓치지 말고 {0}해.",
            "우선 {0}하는 거야.",
            "…이번엔 {0}해 봐.",
        ],
        ["DEFECT"] =
        [
            "삐빅… <{0}하십시오>",
            "<분석 결과, {0}하는 편이 좋습니다>",
            "<우선순위에 따라 {0}하십시오>",
            "삑… <{0}하는 것을 권장합니다>",
            "<다음 행동은 {0}하는 것입니다>",
            "<계산 완료, 지금은 {0}해야 합니다>",
        ],
        ["REGENT"] =
        [
            "이몸의 명이니, {0}하라!",
            "좋다, 이번엔 {0}하여라.",
            "이몸을 따르려거든 {0}하도록!",
            "망설일 것 없다, {0}하라!",
            "당장 {0}하는 것이 옳다!",
            "이몸이 보기에 {0}해야 마땅하군!",
        ],
        ["NECROBINDER"] =
        [
            "{1}우선 {0}하자.",
            "지금은 {0}하는 게 좋겠어.",
            "{1}이번엔 {0}해 보자.",
            "서두르지 말고 {0}하면 돼.",
            "먼저 {0}해 두는 편이 낫겠지.",
            "이번엔 {0}해야겠어.",
        ],
        ["FOOL"] =
        [
            "키…! ({0}해 보자.)",
            "초… (먼저 {0}하자는 손짓이다.)",
            "와! (지금 {0}하라고 가리킨다.)",
            "키? (이번엔 {0}해 보라는 눈치다.)",
            "초! ({0}하면 된다는 듯 고개를 끄덕인다.)",
            "와… (다음엔 {0}하라고 손짓한다.)",
        ],
    };

    internal static AdviceLine Format(string character, string raw, uint variant)
    {
        string text = Clean(raw);
        string language = DuelText.Language;
        string action = Action(text, language);

        // Korean character and Ancient dialogue in the game inform the register of these original lines.
        bool combat = text.StartsWith("Play ", StringComparison.Ordinal) || text.StartsWith("Use ", StringComparison.Ordinal) ||
            text == "End turn";
        bool alternate = variant % 2 != 0;
        string formatted = language switch
        {
            "kor" when VoicePatterns.TryGetValue(character, out var patterns) =>
                string.Format(patterns[variant % patterns.Length], action, combat ? "골골이, " : ""),
            "kor" => action + "해 봐.",
            "zhs" => character switch
            {
                "IRONCLAD" => alternate ? $"就现在。{action}。" : $"别犹豫。{action}。",
                "SILENT" => alternate ? $"把握时机。{action}。" : $"……{action}。",
                "DEFECT" => alternate ? $"〈运算完毕：{action}〉" : $"哔……〈建议：{action}〉",
                "REGENT" => alternate ? $"本王已有妙计！{action}！" : $"听本王的！{action}！",
                "NECROBINDER" => alternate ? $"嗯，就这么办吧。{action}。" : $"先试试这一步吧。{action}。",
                "FOOL" => alternate ? $"呀！（比划着：{action}。）" : $"咿……！（指了指：{action}。）",
                _ => action + "。",
            },
            _ => character switch
            {
                "IRONCLAD" => alternate ? $"Now. {action}." : $"No hesitation. {action}.",
                "SILENT" => alternate ? $"Wait for the opening. {action}." : $"…{action}.",
                "DEFECT" => alternate ? $"<Calculation complete: {action}>" : $"BEEP. <Recommended action: {action}>",
                "REGENT" => alternate ? $"Your sovereign has a plan! {action}!" : $"By my royal decree! {action}!",
                "NECROBINDER" => alternate ? $"I think this will work. {action}." : $"Let's try this. {action}.",
                "FOOL" => alternate ? $"Ah! (Points: {action}.)" : $"Eep! (Gestures: {action}.)",
                _ => action + ".",
            },
        };
        var names = new List<(int, int)>();
        foreach (Match name in Regex.Matches(formatted, "\u0001([^\u0002]+)\u0002"))
            names.Add((name.Index - names.Count * 2, name.Groups[1].Length));
        return new AdviceLine(formatted.Replace("\u0001", "").Replace("\u0002", ""), names.ToArray());
    }

    internal static string ReviewLabel(string raw) =>
        Action(Clean(raw), DuelText.Language).Replace("\u0001", "").Replace("\u0002", "");

    private static string Clean(string raw) =>
        Regex.Replace(raw, @"\[/?[A-Za-z][^\]\r\n]*\]", "").Replace("\u0001", "").Replace("\u0002", "").Trim();

    private static string Action(string text, string language) => language == "kor" ? KoreanAction(text) : OtherAction(text, language == "zhs");

    private static string OtherAction(string text, bool chinese)
    {
        if (text.StartsWith("Go ", StringComparison.Ordinal))
        {
            string route = text[3..];
            if (!chinese) return "Take the route marked " + Highlight(route);
            route = Regex.Replace(route, @"(\d+)(?:st|nd|rd|th) from left", "左起第 $1 个");
            route = Regex.Replace(route, @"\(row (\d+)\)", "（第 $1 行）");
            route = Regex.Replace(route, @"\b(only|middle|left|right|Unknown|Treasure|Shop|Rest|Monster|Elite|Boss)\b",
                match => match.Value switch
                {
                    "only" => "唯一路线", "middle" => "中间", "left" => "左侧", "right" => "右侧",
                    "Unknown" => "未知", "Treasure" => "宝藏", "Shop" => "商店", "Rest" => "休息处",
                    "Monster" => "战斗", "Elite" => "精英", _ => "首领",
                });
            return "选择路线：" + Highlight(route);
        }

        if (text is "End turn" or "Confirm" or "Cancel" or "Skip" or "Skip relic" or "Skip bundle" or
            "Skip card reward" or "Reroll" or "Proceed" or "Proceed (skip the rest)" or "Leave shop" or
            "Leave rest site" or "Open chest" or "Rest" or "Smith (upgrade)" or "Yes" or "No")
        {
            if (!chinese) return text;
            return text switch
            {
                "End turn" => "结束回合", "Confirm" => "确认", "Cancel" => "取消", "Skip" => "跳过",
                "Skip relic" => "跳过遗物", "Skip bundle" => "跳过卡牌组合", "Skip card reward" => "跳过卡牌奖励",
                "Reroll" => "重新随机", "Proceed" => "继续", "Proceed (skip the rest)" => "跳过剩余奖励并继续",
                "Leave shop" => "离开商店", "Leave rest site" => "离开休息处", "Open chest" => "打开宝箱",
                "Rest" => "休息", "Smith (upgrade)" => "升级卡牌", "Yes" => "选择“是”", _ => "选择“否”",
            };
        }

        int separator = text.IndexOf(' ');
        if (separator < 0) return (chinese ? "选择" : "Choose ") + Highlight(text);
        string verb = text[..separator];
        string[] parts = text[(separator + 1)..].Split(" -> ", 2, StringSplitOptions.TrimEntries);
        string item = Highlight(verb == "Option" ? Regex.Replace(parts[0], @"^\d+:\s*", "") : parts[0]);
        string target = parts.Length == 2 ? Highlight(parts[1] == "self" ? (chinese ? "自己" : "yourself") : parts[1]) : "";
        if (verb is "Play" or "Use")
            return chinese
                ? (target.Length == 0 ? "" : "对" + target) + "使用" + item
                : verb + " " + item + (target.Length == 0 ? "" : " on " + target);
        string command = chinese ? verb switch
        {
            "Discard" => "弃掉", "Take" => "拿取", "Buy" => "购买", "Upgrade" => "升级",
            "Transform" => "变化", "Enchant" => "附魔", "Remove" => "移除", _ => "选择",
        } : verb is "Option" or "Pick" or "Bundle" ? "Choose " : verb + " ";
        return command + item;
    }

    private static string KoreanAction(string text) => text switch
        {
            "End turn" => "턴을 종료",
            "Confirm" => "이 선택을 확정",
            "Cancel" => "이 선택을 취소",
            "Skip" => "그대로 통과",
            "Skip relic" => "유물을 건너뛰고 진행",
            "Skip bundle" => "카드 묶음을 건너뛰고 진행",
            "Skip card reward" => "카드 보상을 건너뛰고 진행",
            "Reroll" => "한 번 더 굴려 새로 선택",
            "Proceed" => "다음으로 이동",
            "Proceed (skip the rest)" => "남은 보상을 넘기고 진행",
            "Leave shop" => "상점에서 나와 이동",
            "Leave rest site" => "휴식처에서 나와 이동",
            "Open chest" => "상자를 개봉",
            "Rest" => "여기서 휴식",
            "Smith (upgrade)" => "카드를 강화",
            "Yes" => "‘예’를 선택",
            "No" => "‘아니오’를 선택",
            _ => Describe(text),
        };

    private static string Describe(string text)
    {
        if (text.StartsWith("Go ", StringComparison.Ordinal))
        {
            string path = Regex.Replace(text[3..], @"(\d+)(?:st|nd|rd|th) from left", "왼쪽에서 $1번째");
            path = Regex.Replace(path, @"\(row (\d+)\)", "($1번째 줄)")
                .Replace("only", "유일한 길").Replace("middle", "가운데").Replace("left", "왼쪽").Replace("right", "오른쪽")
                .Replace("Unknown", "미지").Replace("Treasure", "보물").Replace("Shop", "상점")
                .Replace("Rest", "휴식처").Replace("Monster", "전투").Replace("Elite", "정예").Replace("Boss", "보스");
            return $"지도에서 {Highlight(path)} 경로를 선택";
        }

        int separator = text.IndexOf(' ');
        if (separator == -1) return $"‘{text}’ 선택";
        string verb = text[..separator];
        string[] parts = text[(separator + 1)..].Split(" -> ", 2, StringSplitOptions.TrimEntries);
        string item = parts[0];
        string target = parts.Length == 2 ? Highlight(parts[1] == "self" ? "자신" : parts[1]) + "에게 " : "";
        string subject = Object(item);
        return verb switch
        {
            "Play" or "Use" => target + subject + " 사용",
            "Discard" => subject + " 버릴 카드로 선택",
            "Take" => subject + " 획득",
            "Buy" => subject + " 구매",
            "Upgrade" => subject + " 강화",
            "Transform" => subject + " 변환",
            "Enchant" => Highlight(item) + "에 마법을 부여",
            "Remove" => subject + " 제거",
            "Option" => Object(Regex.Replace(item, @"^\d+:\s*", "")) + " 선택",
            "Pick" or "Bundle" => subject + " 선택",
            _ => $"‘{text}’ 선택",
        };
    }

    private static string Object(string name)
    {
        string word = name.TrimEnd(' ', ')', ']', '\'', '"');
        if (word.Length == 0) return name + "를";
        char last = word[^1];
        bool consonant = last is >= '가' and <= '힣' ? (last - '가') % 28 != 0 : "013678".Contains(last);
        return Highlight(name) + (consonant ? "을" : "를");
    }

    private static string Highlight(string name) => name.Length == 0 ? name : HighlightStart + name + HighlightEnd;
}
