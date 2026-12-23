using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>Options for <see cref="RimWorldProcessHarness.ConnectOrLaunchAsync(HarnessOptions, CancellationToken)"/>.</summary>
public sealed class HarnessOptions
{
    public int Port { get; set; } = 8765;

    /// <summary>RimWorld executable; default RIMWORLD_EXE, then the platform's usual Steam path.</summary>
    public string? ExecutablePath { get; set; }

    /// <summary>Start a quick-test colony on launch (-quicktest).</summary>
    public bool QuickTest { get; set; }

    /// <summary>Leave a launched game running on dispose; default RIMBRIDGE_KEEP_OPEN=1.</summary>
    public bool? KeepOpen { get; set; }

    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Bridge token (also passed to the game as -testbridge-token). Default RIMBRIDGE_TOKEN.</summary>
    public string? Token { get; set; }

    /// <summary>Extra command-line arguments for RimWorld.</summary>
    public IList<string> ExtraArgs { get; } = new List<string>();

    /// <summary>Enable reflect.* commands for this run (-testbridge-reflection).</summary>
    public bool AllowReflection { get; set; }

    /// <summary>
    /// Run against a fresh, temporary save-data folder (-savedatafolder) with a generated ModsConfig
    /// (<see cref="Mods"/>) and Prefs (dev mode on, run in background). Never connects to an already
    /// running game. The folder is deleted on dispose unless the game is kept open.
    /// </summary>
    public bool IsolatedProfile { get; set; }

    /// <summary>Mods (packageIds, load order) for an isolated profile. RimTestBridge and Harmony are added if missing.</summary>
    public IList<string> Mods { get; } = new List<string>();

    /// <summary>Copy the user's ModsConfig.xml into the isolated profile when <see cref="Mods"/> is empty.</summary>
    public bool CopyUserModList { get; set; } = true;

    /// <summary>Enable .NET MetadataUpdater (DOTNET_MODIFIABLE_ASSEMBLIES=debug) for C# Hot Reload.</summary>
    public bool HotReload { get; set; }

    /// <summary>Launch with -noaudio (or env RIMBRIDGE_NOAUDIO=1).</summary>
    public bool NoAudio { get; set; }

    /// <summary>Launch with -batchmode -nographics (or env RIMBRIDGE_HEADLESS=1). Opt-in; may break screenshot/texture tests.</summary>
    public bool Headless { get; set; }
}

/// <summary>
/// Connects to a running RimWorld with the bridge, or launches one (optionally in an isolated
/// profile), waits until the bridge answers, and shuts it down on dispose. If the process exits
/// while waiting, the exception includes the tail of Player.log and the bridge's errors.log.
/// </summary>
public sealed class RimWorldProcessHarness : IAsyncDisposable
{
    public const string BridgePackageId = "solarweb.rimtestbridge";

    public Process? Process { get; private set; }
    public RimBridgeClient Client { get; }
    public int Port { get; }

    /// <summary>The save-data folder used by the game (isolated temp folder, or null for the user's own).</summary>
    public string? SaveDataFolder { get; }

    private readonly bool ownsProcess;
    private readonly bool keepOpen;

    private RimWorldProcessHarness(int port, string? token, Process? process, bool ownsProcess, bool keepOpen, string? saveDataFolder)
    {
        Port = port;
        Process = process;
        this.ownsProcess = ownsProcess;
        this.keepOpen = keepOpen;
        SaveDataFolder = saveDataFolder;
        Client = new RimBridgeClient(port, token);
    }

    public static string DefaultExecutablePath
    {
        get
        {
            string? env = Environment.GetEnvironmentVariable("RIMWORLD_EXE");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                foreach (var root in new[] { @"D:\Steam", @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
                {
                    string p = Path.Combine(root, "steamapps", "common", "RimWorld", "RimWorld.exe");
                    if (File.Exists(p)) return p;
                }
                return @"C:\Program Files (x86)\Steam\steamapps\common\RimWorld\RimWorld.exe";
            }
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return Path.Combine(home, "Library/Application Support/Steam/steamapps/common/RimWorld/RimWorldMac.app/Contents/MacOS/RimWorld by Ludeon Studios");
            return Path.Combine(home, ".steam/steam/steamapps/common/RimWorld/RimWorldLinux");
        }
    }

    /// <summary>The user's RimWorld save-data folder (where Config/, Saves/ and Player.log live).</summary>
    public static string UserSaveDataFolder
    {
        get
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return Path.Combine(home, "AppData", "LocalLow", "Ludeon Studios", "RimWorld by Ludeon Studios");
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return Path.Combine(home, "Library/Application Support/RimWorld");
            return Path.Combine(home, ".config/unity3d/Ludeon Studios/RimWorld by Ludeon Studios");
        }
    }

    /// <summary>Compatibility overload (pre-options signature).</summary>
    public static Task<RimWorldProcessHarness> ConnectOrLaunchAsync(
        int port = 8765,
        string? executablePath = null,
        bool quickTest = false,
        bool? keepOpen = null,
        TimeSpan? startupTimeout = null,
        CancellationToken ct = default) =>
        ConnectOrLaunchAsync(new HarnessOptions
        {
            Port = port,
            ExecutablePath = executablePath,
            QuickTest = quickTest,
            KeepOpen = keepOpen,
            StartupTimeout = startupTimeout ?? TimeSpan.FromSeconds(120)
        }, ct);

    public static async Task<RimWorldProcessHarness> ConnectOrLaunchAsync(HarnessOptions options, CancellationToken ct = default)
    {
        bool shouldKeepOpen = options.KeepOpen ?? Environment.GetEnvironmentVariable("RIMBRIDGE_KEEP_OPEN") == "1";
        string? token = options.Token ?? Environment.GetEnvironmentVariable("RIMBRIDGE_TOKEN");

        if (!options.IsolatedProfile)
        {
            using var probe = new RimBridgeClient(options.Port, token);
            var existing = await probe.TryGetHealthAsync(ct).ConfigureAwait(false);
            if (existing != null && existing.Status == "ok")
                return new RimWorldProcessHarness(options.Port, token, null, ownsProcess: false, keepOpen: true, saveDataFolder: null);
            WarnIfBridgeNotInModList(Path.Combine(UserSaveDataFolder, "Config", "ModsConfig.xml"));
        }

        string exe = options.ExecutablePath ?? DefaultExecutablePath;
        if (!File.Exists(exe))
            throw new FileNotFoundException($"RimWorld executable not found at '{exe}'. Set RIMWORLD_EXE or HarnessOptions.ExecutablePath.", exe);

        var args = new List<string> { "-testbridge", $"-testbridge-port={options.Port}" };
        if (!string.IsNullOrEmpty(token)) args.Add($"-testbridge-token={token}");
        if (options.AllowReflection) args.Add("-testbridge-reflection");
        if (options.QuickTest) args.Add("-quicktest");
        if (options.NoAudio || Environment.GetEnvironmentVariable("RIMBRIDGE_NOAUDIO") == "1")
            args.Add("-noaudio");
        if (options.Headless || Environment.GetEnvironmentVariable("RIMBRIDGE_HEADLESS") == "1")
        {
            args.Add("-batchmode");
            args.Add("-nographics");
        }

        string? profile = null;
        if (options.IsolatedProfile)
        {
            profile = CreateIsolatedProfile(options);
            args.Add($"-savedatafolder={profile}");
        }
        args.AddRange(options.ExtraArgs);

        // Shell-execute so the game gets its own console handles: with UseShellExecute=false it would
        // inherit ours, and a caller piping our output (rimbridge launch | ...) would never see EOF.
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(" ", args.Select(Quote)),
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            UseShellExecute = true
        };

        bool enableHotReload = options.HotReload || Environment.GetEnvironmentVariable("RIMBRIDGE_HOTRELOAD") == "1";
        string? prevDotnetMod = null, prevComplusMod = null;
        Process proc;
        try
        {
            if (enableHotReload)
            {
                prevDotnetMod = Environment.GetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES");
                prevComplusMod = Environment.GetEnvironmentVariable("COMPLUS_ModifiableAssemblies");
                Environment.SetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES", "debug");
                Environment.SetEnvironmentVariable("COMPLUS_ModifiableAssemblies", "debug");
            }
            proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start RimWorld process.");
        }
        finally
        {
            if (enableHotReload)
            {
                Environment.SetEnvironmentVariable("DOTNET_MODIFIABLE_ASSEMBLIES", prevDotnetMod);
                Environment.SetEnvironmentVariable("COMPLUS_ModifiableAssemblies", prevComplusMod);
            }
        }
        var harness = new RimWorldProcessHarness(options.Port, token, proc, ownsProcess: true, keepOpen: shouldKeepOpen, saveDataFolder: profile);

        try
        {
            await harness.WaitForBridgeAsync(options.StartupTimeout, ct).ConfigureAwait(false);
            // -quicktest generates a map after the bridge first answers; return only once it is
            // playable, so callers don't start a second game on top of it.
            if (options.QuickTest)
                await harness.Client.WaitUntilPlayingAsync(options.StartupTimeout, ct).ConfigureAwait(false);
            return harness;
        }
        catch
        {
            await harness.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Launches a throwaway game (isolated profile, its own free port unless options.Port is set),
    /// waits for the main menu (or Playing with QuickTest), runs <paramref name="action"/>, then shuts
    /// the game down and deletes the profile. The building block for check, saves and bisect.
    /// </summary>
    public static async Task<T> RunIsolatedAsync<T>(HarnessOptions options, Func<RimWorldProcessHarness, Task<T>> action, CancellationToken ct = default)
    {
        options.IsolatedProfile = true;
        options.KeepOpen = false;
        if (options.Port == 0) options.Port = FreePort();
        else
        {
            using var probe = new RimBridgeClient(options.Port, options.Token);
            if (await probe.TryGetHealthAsync(ct).ConfigureAwait(false) != null)
                throw new InvalidOperationException($"A RimTestBridge game is already answering on port {options.Port}; use another port (or 0 for a free one).");
        }
        await using var harness = await ConnectOrLaunchAsync(options, ct).ConfigureAwait(false);
        if (!options.QuickTest) await harness.WaitForMainMenuAsync(options.StartupTimeout, ct).ConfigureAwait(false);
        return await action(harness).ConfigureAwait(false);
    }

    /// <summary>Waits until loading has finished and the main menu is idle (Entry, no long event).</summary>
    public async Task WaitForMainMenuAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        BridgeHealth? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (Process != null && Process.HasExited)
                throw new InvalidOperationException($"RimWorld exited (code {Process.ExitCode}) while loading.\n{DescribeLogs()}");
            last = await Client.TryGetHealthAsync(ct).ConfigureAwait(false) ?? last;
            if (last is { Status: "ok", InLongEvent: false } && last.ProgramState is "Entry" or "Playing") return;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        throw new TimeoutException($"The game did not finish loading within {timeout.TotalSeconds:F0}s (state {last?.ProgramState}, long event {last?.InLongEvent}).\n{DescribeLogs()}");
    }

    /// <summary>A TCP port nothing is listening on right now.</summary>
    public static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string Quote(string arg) =>
        arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0 ? arg : "\"" + arg.Replace("\"", "\\\"") + "\"";

    private async Task WaitForBridgeAsync(TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (Process != null && Process.HasExited)
                throw new InvalidOperationException($"RimWorld exited (code {Process.ExitCode}) before the bridge answered.\n{DescribeLogs()}");
            var health = await Client.TryGetHealthAsync(ct).ConfigureAwait(false);
            if (health is { Status: "ok" }) return;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"RimTestBridge did not answer on port {Port} within {timeout.TotalSeconds:F0}s. Make sure the RimTestBridge mod " +
            $"({BridgePackageId}) is enabled in the mod list.\n{DescribeLogs()}");
    }

    /// <summary>Tail of Player.log and the bridge's errors.log for the folder this game uses.</summary>
    public string DescribeLogs(int tailLines = 40)
    {
        string folder = SaveDataFolder ?? UserSaveDataFolder;
        var sb = new StringBuilder();
        // Player.log always goes to the user's data folder, even with -savedatafolder.
        foreach (string path in new[] { Path.Combine(folder, "Player.log"), Path.Combine(folder, "Logs", "Player.log"), Path.Combine(UserSaveDataFolder, "Logs", "Player.log"), Path.Combine(folder, "RimTestBridge", "errors.log") }.Distinct())
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                var lines = reader.ReadToEnd().Split('\n');
                sb.AppendLine($"--- {path} (last {Math.Min(tailLines, lines.Length)} lines) ---");
                foreach (var l in lines.Skip(Math.Max(0, lines.Length - tailLines))) sb.AppendLine(l.TrimEnd('\r'));
            }
            catch (Exception ex) { sb.AppendLine($"--- {path}: {ex.Message}"); }
        }
        return sb.ToString();
    }

    private static void WarnIfBridgeNotInModList(string modsConfigPath)
    {
        try
        {
            if (!File.Exists(modsConfigPath)) return;
            var mods = XDocument.Load(modsConfigPath).Root?.Element("activeMods")?.Elements("li").Select(e => e.Value.Trim().ToLowerInvariant());
            if (mods != null && !mods.Contains(BridgePackageId))
                Console.Error.WriteLine($"[RimTestBridge] Warning: {BridgePackageId} is not in the active mod list ({modsConfigPath}); the bridge will not start.");
        }
        catch { }
    }

    private static string CreateIsolatedProfile(HarnessOptions options)
    {
        string root = Path.Combine(Path.GetTempPath(), "RimTestBridge", "profile_" + Guid.NewGuid().ToString("N")[..8]);
        string config = Path.Combine(root, "Config");
        Directory.CreateDirectory(config);

        string userConfig = Path.Combine(UserSaveDataFolder, "Config");
        List<string> mods;
        XElement? knownExpansions = null;
        if (options.Mods.Count > 0)
        {
            mods = options.Mods.Select(m => m.ToLowerInvariant()).ToList();
        }
        else if (options.CopyUserModList && File.Exists(Path.Combine(userConfig, "ModsConfig.xml")))
        {
            var doc = XDocument.Load(Path.Combine(userConfig, "ModsConfig.xml"));
            mods = doc.Root?.Element("activeMods")?.Elements("li").Select(e => e.Value.Trim().ToLowerInvariant()).ToList() ?? new List<string>();
            knownExpansions = doc.Root?.Element("knownExpansions");
        }
        else
        {
            mods = new List<string> { "ludeon.rimworld" };
        }

        // Load order is what the config says (RimWorld does not re-sort by loadAfter). The bridge is a
        // library: it must load right after Harmony, before any mod whose gated assembly references it,
        // or that assembly's types fail to load.
        mods.Remove("brrainz.harmony");
        mods.Remove(BridgePackageId);
        mods.Insert(0, "brrainz.harmony");
        mods.Insert(1, BridgePackageId);
        if (!mods.Contains("ludeon.rimworld")) mods.Insert(2, "ludeon.rimworld");

        knownExpansions ??= new XElement("knownExpansions",
            mods.Where(m => m.StartsWith("ludeon.rimworld.")).Select(m => new XElement("li", m)));
        new XDocument(new XElement("ModsConfigData",
            new XElement("version", "1.7"),
            new XElement("activeMods", mods.Select(m => new XElement("li", m))),
            knownExpansions)).Save(Path.Combine(config, "ModsConfig.xml"));

        // Start from the user's prefs (resolution, volume...) but force test-friendly values.
        XDocument prefs = File.Exists(Path.Combine(userConfig, "Prefs.xml"))
            ? XDocument.Load(Path.Combine(userConfig, "Prefs.xml"))
            : new XDocument(new XElement("PrefsData"));
        var pr = prefs.Root!;
        void Set(string name, string value)
        {
            var el = pr.Element(name);
            if (el == null) pr.Add(new XElement(name, value)); else el.Value = value;
        }
        Set("devMode", "True");
        Set("runInBackground", "True");
        Set("resetModsConfigOnCrash", "False");
        Set("volumeGame", "0");
        Set("volumeMusic", "0");
        Set("volumeAmbient", "0");
        prefs.Save(Path.Combine(config, "Prefs.xml"));

        // Keep the user's key bindings so UI automation behaves the same.
        string keys = Path.Combine(userConfig, "KeyPrefs.xml");
        if (File.Exists(keys)) File.Copy(keys, Path.Combine(config, "KeyPrefs.xml"), overwrite: true);
        return root;
    }

    public async ValueTask DisposeAsync()
    {
        if (ownsProcess && !keepOpen && Process != null && !Process.HasExited)
        {
            try
            {
                await Client.ShutdownAsync().ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                try { Process.Kill(entireProcessTree: true); } catch { }
            }
        }

        Process?.Dispose();
        await Client.DisposeAsync().ConfigureAwait(false);

        if (SaveDataFolder != null && !keepOpen)
        {
            // The exiting game can hold log files for a moment after the process handle closes.
            for (int attempt = 0; attempt < 10 && Directory.Exists(SaveDataFolder); attempt++)
            {
                try { Directory.Delete(SaveDataFolder, recursive: true); }
                catch (IOException) { await Task.Delay(500).ConfigureAwait(false); }
                catch (UnauthorizedAccessException) { await Task.Delay(500).ConfigureAwait(false); }
            }
        }
    }
}
