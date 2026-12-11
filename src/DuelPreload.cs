using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Nodes;

namespace SpireDuel;

internal static class DuelPreload
{
    private sealed class MainThreadSession
    {
        internal readonly HashSet<string> Retried = new();
    }

    private static readonly long FrameBudget = Stopwatch.Frequency * 8 / 1000;
    private static readonly ConditionalWeakTable<AssetLoadingSession, MainThreadSession> Sessions = new();
    private static Func<bool> enteringDuel = null!;
    private static FieldInfo sessionName = null!;
    private static Action<AssetLoadingSession, Resource?, string> cacheAsset = null!;

    internal static void Install(Harmony harmony, Func<bool> isEnteringDuel)
    {
        enteringDuel = isEnteringDuel;
        sessionName = AccessTools.Field(typeof(AssetLoadingSession), "_name");
        cacheAsset = AccessTools.Method(typeof(AssetLoadingSession), "AddToCache")
            .CreateDelegate<Action<AssetLoadingSession, Resource?, string>>();
        harmony.Patch(AccessTools.Method(typeof(NAssetLoader), nameof(NAssetLoader.LoadInTheBackground)),
            prefix: new HarmonyMethod(typeof(DuelPreload), nameof(BeforeQueue)));
        harmony.Patch(AccessTools.Method(typeof(AssetLoadingSession), "ProcessLoadingQueue"),
            prefix: new HarmonyMethod(typeof(DuelPreload), nameof(BeforeAssetBatch)));
        harmony.Patch(AccessTools.Method(typeof(AssetLoadingSession), "ProcessVfxQueue"),
            prefix: new HarmonyMethod(typeof(DuelPreload), nameof(BeforeEffectBatch)));
    }

    private static void BeforeQueue(AssetLoadingSession session)
    {
        string? name = (string?)sessionName.GetValue(session);
        // The common preload shares the game's single loader queue with the
        // character preload. A hung threaded request stalls every subsequent session.
        if (name != "Common" && !enteringDuel()) return;
        Sessions.GetValue(session, static _ => new MainThreadSession());
        GD.Print($"[SpireDuel] Main-thread preload: {name}");
    }

    private static bool BeforeAssetBatch(AssetLoadingSession __instance, Queue<string> ____toLoad,
        ConcurrentDictionary<string, Resource> ____cache, AssetCache? ____assetCache) =>
        BeforeBatch(__instance, ____toLoad, ____cache, ____assetCache);

    private static bool BeforeEffectBatch(AssetLoadingSession __instance, Queue<string> ____vfxScenes,
        ConcurrentDictionary<string, Resource> ____cache, AssetCache? ____assetCache) =>
        BeforeBatch(__instance, ____vfxScenes, ____cache, ____assetCache);

    private static bool BeforeBatch(AssetLoadingSession session, Queue<string> pending,
        ConcurrentDictionary<string, Resource> cache, AssetCache? assetCache)
    {
        if (!Sessions.TryGetValue(session, out var state)) return true;
        long deadline = Stopwatch.GetTimestamp() + FrameBudget;
        while (pending.TryDequeue(out string? path))
        {
            if (cache.ContainsKey(path)) continue;
            var resource = ResourceLoader.Load<Resource>(path, "", ResourceLoader.CacheMode.Reuse);
            if (resource == null && state.Retried.Add(path))
            {
                GD.PushWarning($"[SpireDuel] Preload failed, retrying on the next frame: {path}");
                pending.Enqueue(path);
                break;
            }
            cacheAsset(session, resource, path);
            if (resource == null)
            {
                GD.PushError($"[SpireDuel] Preload failed after retry: {path}");
                assetCache?.MarkAssetFailed(path);
            }
            if (Stopwatch.GetTimestamp() >= deadline) break;
        }
        return false;
    }
}
