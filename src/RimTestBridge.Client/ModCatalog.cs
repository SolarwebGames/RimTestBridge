using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>One installed mod, read from its About/About.xml.</summary>
public sealed record ModEntry(
    string PackageId,
    string Name,
    string RootDir,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<string> LoadAfter,
    IReadOnlyList<string> LoadBefore,
    bool Official);

/// <summary>
/// The mods installed for a RimWorld install: official content (Data/), the Mods folder and Steam
/// Workshop items. Resolves dependency closures for <c>rimbridge bisect</c> and checks mod lists.
/// Package ids are compared lower-case, as RimWorld does.
/// </summary>
public sealed class ModCatalog
{
    private readonly Dictionary<string, ModEntry> mods = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<ModEntry> All => mods.Values;

    public bool TryGet(string packageId, out ModEntry entry) => mods.TryGetValue(Normalize(packageId), out entry!);

    /// <summary>Lower-case id without the "_steam"/"_copy" suffix ModsConfig adds for duplicate copies.</summary>
    public static string Normalize(string packageId)
    {
        string id = packageId.Trim().ToLowerInvariant();
        foreach (string suffix in new[] { "_steam", "_copy" })
            if (id.EndsWith(suffix, StringComparison.Ordinal)) id = id[..^suffix.Length];
        return id;
    }

    /// <summary>Scans Data/, Mods/ and the Workshop folder next to the game executable.</summary>
    public static ModCatalog Load(string? executablePath = null, IEnumerable<string>? extraModFolders = null)
    {
        var catalog = new ModCatalog();
        string exe = executablePath ?? RimWorldProcessHarness.DefaultExecutablePath;
        string gameDir = Path.GetDirectoryName(exe) ?? ".";
        catalog.ScanFolder(Path.Combine(gameDir, "Data"), official: true);
        catalog.ScanFolder(Path.Combine(gameDir, "Mods"), official: false);
        // steamapps/common/RimWorld -> steamapps/workshop/content/294100
        var steamapps = Directory.GetParent(gameDir)?.Parent;
        if (steamapps != null)
            catalog.ScanFolder(Path.Combine(steamapps.FullName, "workshop", "content", "294100"), official: false);
        foreach (string extra in extraModFolders ?? Array.Empty<string>())
            catalog.ScanFolder(extra, official: false);
        return catalog;
    }

    /// <summary>Adds every subfolder of <paramref name="folder"/> that has About/About.xml.</summary>
    public void ScanFolder(string folder, bool official)
    {
        if (!Directory.Exists(folder)) return;
        foreach (string dir in Directory.GetDirectories(folder))
        {
            var entry = Read(dir, official);
            if (entry != null && !mods.ContainsKey(entry.PackageId)) mods[entry.PackageId] = entry;
        }
    }

    public void Add(ModEntry entry) => mods[Normalize(entry.PackageId)] = entry with { PackageId = Normalize(entry.PackageId) };

    public static ModEntry? Read(string modDir, bool official = false)
    {
        string about = Path.Combine(modDir, "About", "About.xml");
        if (!File.Exists(about)) return null;
        XElement? root;
        try { root = XDocument.Load(about).Root; }
        catch { return null; }
        if (root == null) return null;
        string? packageId = root.Element("packageId")?.Value;
        // Core and the DLCs have no packageId in About.xml before 1.1; their folder names map to ludeon ids.
        if (string.IsNullOrWhiteSpace(packageId))
            packageId = official ? "ludeon.rimworld" + (Path.GetFileName(modDir).Equals("Core", StringComparison.OrdinalIgnoreCase) ? "" : "." + Path.GetFileName(modDir).ToLowerInvariant()) : null;
        if (packageId == null) return null;

        static List<string> Ids(XElement? list) => list?.Elements("li")
            .Select(li => li.Element("packageId")?.Value ?? li.Value)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(Normalize).ToList() ?? new List<string>();

        return new ModEntry(
            Normalize(packageId),
            root.Element("name")?.Value ?? Path.GetFileName(modDir),
            modDir,
            Ids(root.Element("modDependencies")).Concat(Ids(root.Element("modDependenciesByVersion")?.Element("v1.7"))).Distinct().ToList(),
            Ids(root.Element("loadAfter")).Concat(Ids(root.Element("forceLoadAfter"))).Distinct().ToList(),
            Ids(root.Element("loadBefore")).Concat(Ids(root.Element("forceLoadBefore"))).Distinct().ToList(),
            official);
    }

    /// <summary>
    /// <paramref name="subset"/> plus everything it depends on (transitively), kept in the order of
    /// <paramref name="order"/> (the full list the subset was taken from). Dependencies missing from
    /// <paramref name="order"/> are appended in discovery order, and unknown ones are reported.
    /// </summary>
    public List<string> CloseOverDependencies(IEnumerable<string> subset, IReadOnlyList<string> order, ICollection<string>? missing = null)
    {
        var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>(subset.Select(Normalize));
        var extra = new List<string>();
        while (stack.Count > 0)
        {
            string id = stack.Pop();
            if (!needed.Add(id)) continue;
            if (!order.Any(o => Normalize(o) == id)) extra.Add(id);
            if (TryGet(id, out var entry))
                foreach (string dep in entry.Dependencies) stack.Push(dep);
            else missing?.Add(id);
        }
        return order.Select(Normalize).Where(needed.Contains).Concat(extra.Where(e => !order.Any(o => Normalize(o) == e))).Distinct().ToList();
    }

    /// <summary>Reads the active mod list from a ModsConfig.xml.</summary>
    public static List<string> ReadModsConfig(string path)
    {
        var doc = XDocument.Load(path);
        return doc.Root?.Element("activeMods")?.Elements("li").Select(e => Normalize(e.Value)).ToList() ?? new List<string>();
    }
}
