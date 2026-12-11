using System.IO;
using Godot;

namespace SpireDuel;

internal sealed record AdviceSettings(bool Enabled = true, bool Always = false, bool Limited = true, bool SoloEnabled = false)
{
    private const string Path = "user://spireduel/advice-settings.cfg";
    internal const int RunLimit = 10;

    internal static AdviceSettings Load()
    {
        var config = new ConfigFile();
        _ = config.Load(Path);
        return new(
            config.GetValue("advice", "enabled", true).AsBool(),
            config.GetValue("advice", "always", false).AsBool(),
            config.GetValue("advice", "limited", true).AsBool(),
            config.GetValue("advice", "solo_enabled", false).AsBool());
    }

    internal void Save()
    {
        var config = new ConfigFile();
        config.SetValue("advice", "enabled", Enabled);
        config.SetValue("advice", "always", Always);
        config.SetValue("advice", "limited", Limited);
        config.SetValue("advice", "solo_enabled", SoloEnabled);
        Directory.CreateDirectory(ProjectSettings.GlobalizePath("user://spireduel"));
        if (config.Save(Path) != Error.Ok)
            GD.PushWarning("[SpireDuel] Could not save the advice settings.");
    }
}
