using System;
using System.Globalization;
using System.IO;
using Godot;

namespace SpireDuel;

internal sealed class AdviceAllowance
{
    private const string Path = "user://spireduel/advice-usage.cfg";
    private readonly ConfigFile config = new();
    private string slot = "";
    private string run = "";
    private int used;
    private ulong? lastDecision;

    internal int Remaining => AdviceSettings.RunLimit - used;

    internal void Begin(string saveSlot, string runId)
    {
        slot = saveSlot;
        run = runId;
        used = 0;
        lastDecision = null;
        _ = config.Load(Path);
        if (config.GetValue(slot, "run", "").AsString() != run) return;
        used = Math.Clamp(config.GetValue(slot, "used", 0).AsInt32(), 0, AdviceSettings.RunLimit);
        if (ulong.TryParse(config.GetValue(slot, "decision", "").AsString(), out ulong decision))
            lastDecision = decision;
    }

    internal bool TrySpend(ulong decision)
    {
        if (lastDecision == decision) return true;
        if (Remaining == 0) return false;
        lastDecision = decision;
        used++;
        config.SetValue(slot, "run", run);
        config.SetValue(slot, "used", used);
        config.SetValue(slot, "decision", decision.ToString(CultureInfo.InvariantCulture));
        Directory.CreateDirectory(ProjectSettings.GlobalizePath("user://spireduel"));
        if (config.Save(Path) != Error.Ok)
            GD.PushWarning("[SpireDuel] Could not save the remaining advice uses.");
        return true;
    }
}
