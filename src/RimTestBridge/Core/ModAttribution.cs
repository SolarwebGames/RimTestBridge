using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>Maps assemblies, types, defs and log text to the mod they came from.</summary>
public static class ModAttribution
{
    public sealed record ModInfo(string PackageId, string Name);

    private static readonly ModInfo GameCore = new("ludeon.rimworld", "RimWorld");
    private static readonly ModInfo Unknown = new("?", "?");
    private static Dictionary<Assembly, ModInfo>? byAssembly;

    public static IEnumerable<ModContentPack> RunningMods => LoadedModManager.RunningModsListForReading;

    public static ModInfo Of(ModContentPack? pack) => pack == null ? Unknown : new ModInfo(pack.PackageIdPlayerFacing, pack.Name);

    public static ModInfo OfAssembly(Assembly? assembly)
    {
        if (assembly == null) return Unknown;
        if (byAssembly == null)
        {
            var map = new Dictionary<Assembly, ModInfo>();
            foreach (var pack in RunningMods)
                foreach (var asm in pack.assemblies?.loadedAssemblies ?? new List<Assembly>())
                    map[asm] = Of(pack);
            byAssembly = map;
        }
        if (byAssembly.TryGetValue(assembly, out var info)) return info;
        string name = assembly.GetName().Name ?? "";
        if (name is "Assembly-CSharp" or "RimWorld" or "Verse" || name.StartsWith("Unity", StringComparison.Ordinal) || name.StartsWith("Waylith", StringComparison.Ordinal))
            return GameCore;
        return new ModInfo("?", name);
    }

    public static ModInfo OfType(Type? type) => OfAssembly(type?.Assembly);

    public static ModInfo OfMethod(MethodBase? method) => OfType(method?.DeclaringType);

    public static ModInfo OfDef(Def def) => def.modContentPack != null ? Of(def.modContentPack) : Unknown;

    /// <summary>Mods that are libraries: they show up in other mods' stack traces and messages, so they are never blamed from those.</summary>
    private static bool IsLibrary(ModContentPack pack) =>
        pack.IsCoreMod || pack.IsOfficialMod || pack.PackageIdPlayerFacing.Equals("brrainz.harmony", StringComparison.OrdinalIgnoreCase)
        || pack.PackageIdPlayerFacing.Equals("solarweb.rimtestbridge", StringComparison.OrdinalIgnoreCase);

    private static readonly System.Text.RegularExpressions.Regex TypeInMessage =
        new(@"\b(?:[Tt]ype|class|[Dd]ef[Cc]lass|[Ww]orker[Cc]lass)\s+'?([A-Za-z_][\w\.\+`]*)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex FrameType =
        new(@"^\s*at\s+([A-Za-z_][\w\.\+`<>]*)\.[^.(]+\(", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>
    /// Best-effort owner of a log entry, in order: a non-library mod named in the message; the mod
    /// that owns a type the message names ("Type Foo probably needs..."); the first stack frame (top
    /// down) in a non-library mod's assembly. Falls back to the game.
    /// </summary>
    public static ModInfo OfLogEntry(string message, string? stackTrace)
    {
        foreach (var pack in RunningMods)
        {
            if (IsLibrary(pack)) continue;
            if (message.IndexOf(pack.PackageIdPlayerFacing, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (pack.Name.Length > 3 && message.IndexOf(pack.Name, StringComparison.OrdinalIgnoreCase) >= 0) ||
                (pack.RootDir.Length > 3 && message.IndexOf(pack.RootDir, StringComparison.OrdinalIgnoreCase) >= 0))
                return Of(pack);
        }
        foreach (System.Text.RegularExpressions.Match m in TypeInMessage.Matches(message))
        {
            var pack = PackOfTypeName(m.Groups[1].Value);
            if (pack != null) return Of(pack);
        }
        if (!string.IsNullOrEmpty(stackTrace))
        {
            foreach (System.Text.RegularExpressions.Match m in FrameType.Matches(stackTrace))
            {
                var pack = PackOfTypeName(m.Groups[1].Value);
                if (pack != null) return Of(pack);
            }
        }
        return GameCore;
    }

    /// <summary>The non-library mod whose assembly defines this type (full or short name), or null.</summary>
    private static ModContentPack? PackOfTypeName(string name)
    {
        name = name.Replace('+', '.');
        int generic = name.IndexOf('`');
        if (generic >= 0) name = name[..generic];
        foreach (var pack in RunningMods)
        {
            if (IsLibrary(pack)) continue;
            foreach (var asm in pack.assemblies?.loadedAssemblies ?? new List<Assembly>())
            {
                foreach (var t in TypesOf(asm))
                {
                    string full = (t.FullName ?? t.Name).Replace('+', '.');
                    if (full == name || t.Name == name || full.EndsWith("." + name, StringComparison.Ordinal)) return pack;
                }
            }
        }
        return null;
    }

    private static readonly Dictionary<Assembly, Type[]> typesCache = new();

    private static Type[] TypesOf(Assembly asm)
    {
        lock (typesCache)
        {
            if (!typesCache.TryGetValue(asm, out var types)) typesCache[asm] = types = SafeTypes(asm).ToArray();
            return types;
        }
    }

    private static IEnumerable<Type> SafeTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null)!; }
        catch { return Array.Empty<Type>(); }
    }
}
