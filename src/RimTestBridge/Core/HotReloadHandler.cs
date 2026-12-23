#if DEBUG
using System;
using System.Reflection.Metadata;
using SolarWeb.RimTestBridge.Testing;
using Verse;

[assembly: MetadataUpdateHandler(typeof(SolarWeb.RimTestBridge.Core.HotReloadHandler))]

namespace SolarWeb.RimTestBridge.Core;

internal static class HotReloadHandler
{
    public static void ClearCache(Type[]? updatedTypes)
    {
        GenTypes.ClearCache();
    }

    public static void UpdateApplication(Type[]? updatedTypes)
    {
        LongEventHandler.ExecuteWhenFinished(() =>
        {
            BridgeTestDiscovery.Discover();
            Log.Message($"[RimTestBridge] Hot reload applied ({updatedTypes?.Length ?? 0} updated types).");
        });
    }
}
#endif
