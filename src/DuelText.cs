using MegaCrit.Sts2.Core.Localization;

namespace SpireDuel;

internal static class DuelText
{
    internal static string Language => LocManager.Instance?.Language switch
    {
        "kor" => "kor",
        "zhs" or "zht" => "zhs",
        _ => "eng",
    };

    internal static string Get(string korean, string english, string chinese, params object?[] arguments)
    {
        string template = Language switch
        {
            "kor" => korean,
            "zhs" => chinese,
            _ => english,
        };
        return arguments.Length == 0 ? template : string.Format(template, arguments);
    }
}
