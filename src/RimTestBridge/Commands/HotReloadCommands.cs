using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using SolarWeb.RimTestBridge.Core;
using Verse;

namespace SolarWeb.RimTestBridge.Commands;

internal static class HotReloadCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("hotreload.status", "Reports .NET MetadataUpdater support and runtime environment for C# Hot Reload.", _ =>
        {
            AppContext.TryGetSwitch("System.Reflection.Metadata.MetadataUpdater.IsSupported", out bool switchVal);
            return new
            {
                isSupported = MetadataUpdater.IsSupported,
                appContextSwitch = switchVal,
                dotnetModifiableAssemblies = Environment.GetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES"),
                complusModifiableAssemblies = Environment.GetEnvironmentVariable("COMPLUS_ModifiableAssemblies"),
                frameworkDescription = RuntimeInformation.FrameworkDescription,
                loadedModAssemblies = LoadedModManager.RunningModsListForReading
                    .SelectMany(m => m.assemblies.loadedAssemblies)
                    .Select(a => a.GetName().Name)
                    .Distinct()
                    .OrderBy(n => n)
                    .ToList()
            };
        });

        registry.Register("hotreload.apply",
            "Applies a .NET MetadataUpdate delta (base64 metadata, IL, and optional PDB deltas) to a loaded assembly.",
            ctx =>
            {
                if (!MetadataUpdater.IsSupported)
                    throw new InvalidOperationException("MetadataUpdater.IsSupported is false. Launch RimWorld with Hot Reload enabled (DOTNET_MODIFIABLE_ASSEMBLIES=debug and MetadataUpdater.IsSupported=true).");

                string assemblyName = ctx.RequireString("assembly");
                string metadataB64 = ctx.RequireString("metadataDelta");
                string ilB64 = ctx.RequireString("ilDelta");
                string? pdbB64 = ctx.GetString("pdbDelta");

                Assembly? target = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                    throw new InvalidOperationException($"Loaded assembly '{assemblyName}' not found.");

                byte[] metadata = Convert.FromBase64String(metadataB64);
                byte[] il = Convert.FromBase64String(ilB64);
                byte[] pdb = string.IsNullOrEmpty(pdbB64) ? Array.Empty<byte>() : Convert.FromBase64String(pdbB64);

                MetadataUpdater.ApplyUpdate(target, metadata, il, pdb);

                return new
                {
                    applied = true,
                    assembly = target.GetName().Name,
                    metadataBytes = metadata.Length,
                    ilBytes = il.Length,
                    pdbBytes = pdb.Length
                };
            },
            BridgeParam.Str("assembly", "Simple assembly name, e.g. 'Kalyphos', 'SolarWeb.Pneuma', 'SolarWeb.Stratum'.", required: true),
            BridgeParam.Str("metadataDelta", "Base64-encoded metadata delta (.dmeta).", required: true),
            BridgeParam.Str("ilDelta", "Base64-encoded IL delta (.dil).", required: true),
            BridgeParam.Str("pdbDelta", "Optional base64-encoded PDB delta (.dpdb)."));
    }
}
