using UnityEngine;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

public sealed class RimTestBridgeSettings : ModSettings
{
    public bool enabled;
    public int port = BridgeBootstrap.DefaultPort;
    public string token = "";
    public bool allowReflection;
    public float frameMaxFps = 2f;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref enabled, "enabled", false);
        Scribe_Values.Look(ref port, "port", BridgeBootstrap.DefaultPort);
        Scribe_Values.Look(ref token, "token", "");
        Scribe_Values.Look(ref allowReflection, "allowReflection", false);
        Scribe_Values.Look(ref frameMaxFps, "frameMaxFps", 2f);
    }
}

/// <summary>
/// Mod entry point. Command-line flags force the bridge on (and override port/token):
/// <c>-testbridge</c>, <c>-testbridge-port=N</c>, <c>-testbridge-token=SECRET</c>,
/// <c>-testbridge-reflection</c>. Otherwise the mod setting decides.
/// </summary>
public sealed class RimTestBridgeMod : Mod
{
    public static RimTestBridgeMod? Instance { get; private set; }
    public RimTestBridgeSettings Settings { get; }

    public static bool ForcedByCommandLine { get; private set; }
    public static int? CommandLinePort { get; private set; }
    public static string? CommandLineToken { get; private set; }

    private string? portBuffer;

    public RimTestBridgeMod(ModContentPack content) : base(content)
    {
        Instance = this;
        Settings = GetSettings<RimTestBridgeSettings>();
        BridgeBootstrap.Settings = Settings;

        ForcedByCommandLine = GenCommandLine.CommandLineArgPassed("testbridge");
        if (GenCommandLine.TryGetCommandLineArg("testbridge-port", out string portRaw) &&
            int.TryParse(portRaw, out int parsedPort) && parsedPort is > 0 and <= 65535)
        {
            CommandLinePort = parsedPort;
            ForcedByCommandLine = true;
        }
        if (GenCommandLine.TryGetCommandLineArg("testbridge-token", out string tokenRaw) && !string.IsNullOrWhiteSpace(tokenRaw))
        {
            CommandLineToken = tokenRaw;
            ForcedByCommandLine = true;
        }
        if (GenCommandLine.CommandLineArgPassed("testbridge-reflection"))
            Settings.allowReflection = true;

        Apply();
    }

    public override string SettingsCategory() => "RimTestBridge";

    /// <summary>Starts or stops the server to match the command line / settings.</summary>
    public void Apply()
    {
        if (ForcedByCommandLine)
            BridgeBootstrap.Start(CommandLinePort ?? Settings.port, CommandLineToken ?? Settings.token);
        else if (Settings.enabled)
            BridgeBootstrap.Start(Settings.port, Settings.token);
        else
            BridgeBootstrap.Stop();
    }

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var listing = new Listing_Standard();
        listing.Begin(inRect);

        Rect enableRect = listing.GetRect(Text.LineHeight);
        bool shown = ForcedByCommandLine || Settings.enabled;
        Widgets.CheckboxLabeled(enableRect, "SolarWeb_RimTestBridge_Enable".Translate(), ref shown, disabled: ForcedByCommandLine);
        if (!ForcedByCommandLine) Settings.enabled = shown;
        string tip = "SolarWeb_RimTestBridge_Enable_Desc".Translate(Settings.port).Resolve();
        if (ForcedByCommandLine) tip += "\n\n" + "SolarWeb_RimTestBridge_Forced".Translate().Resolve();
        TooltipHandler.TipRegion(enableRect, tip);

        if (shown)
        {
            portBuffer ??= Settings.port.ToString();
            listing.TextFieldNumericLabeled("SolarWeb_RimTestBridge_Port".Translate(), ref Settings.port, ref portBuffer, 1024f, 65535f);

            Rect tokenRect = listing.GetRect(Text.LineHeight);
            Settings.token = Widgets.TextEntryLabeled(tokenRect, "SolarWeb_RimTestBridge_Token".Translate(), Settings.token ?? "");
            TooltipHandler.TipRegion(tokenRect, "SolarWeb_RimTestBridge_Token_Desc".Translate());

            Rect reflRect = listing.GetRect(Text.LineHeight);
            Widgets.CheckboxLabeled(reflRect, "SolarWeb_RimTestBridge_AllowReflection".Translate(), ref Settings.allowReflection);
            TooltipHandler.TipRegion(reflRect, "SolarWeb_RimTestBridge_AllowReflection_Desc".Translate());

            listing.Label("SolarWeb_RimTestBridge_FrameMaxFps".Translate(Settings.frameMaxFps.ToString("0.#")));
            Settings.frameMaxFps = Mathf.Round(listing.Slider(Settings.frameMaxFps, 0.5f, 10f) * 2f) / 2f;

            listing.Gap();
            string status = BridgeBootstrap.IsRunning
                ? "SolarWeb_RimTestBridge_Status_Running".Translate(BridgeBootstrap.ActivePort, BridgeBootstrap.ClientCount).Resolve()
                : BridgeBootstrap.LastStartError != null
                    ? "SolarWeb_RimTestBridge_Status_Failed".Translate(BridgeBootstrap.LastStartError).Resolve()
                    : "SolarWeb_RimTestBridge_Status_Stopped".Translate().Resolve();
            listing.Label(status);
        }

        listing.End();
        base.DoSettingsWindowContents(inRect);
    }

    public override void WriteSettings()
    {
        base.WriteSettings();
        Apply();
    }
}
