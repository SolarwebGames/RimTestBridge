using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using UnityEngine;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>
/// UI automation (<c>ui.*</c>): windows and dialogs, selection, gizmos, float menus, designators,
/// main tabs, key bindings and screenshots. Works through RimWorld's own objects rather than
/// synthetic mouse events, so it is resolution-independent.
/// </summary>
internal static class UiCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        // ---- windows ---------------------------------------------------------------------------

        registry.Register("ui.windows.list", "Lists open windows (top first) with type, title, rect, whether they pause or absorb input, and the buttons/options of message boxes and dialog trees.", _ =>
        {
            var windows = Find.WindowStack.Windows.Reverse().Select((w, i) => DescribeWindow(w, i)).ToList();
            return new { count = windows.Count, windows };
        });

        registry.Register("ui.windows.close", "Closes windows: by id, by type name (substring), or all closable windows (all=true). Defaults to the top window.", ctx =>
        {
            var stack = Find.WindowStack;
            List<Window> targets;
            if (ctx.GetInt("id") is int id) targets = stack.Windows.Where(w => w.ID == id).ToList();
            else if (ctx.GetString("type") is { Length: > 0 } type) targets = stack.Windows.Where(w => w.GetType().Name.Contains(type, StringComparison.OrdinalIgnoreCase)).ToList();
            else if (ctx.GetBool("all", false)) targets = stack.Windows.ToList();
            else targets = stack.Windows.Count > 0 ? new List<Window> { stack.Windows[stack.Windows.Count - 1] } : new List<Window>();

            int closed = 0;
            foreach (var w in targets)
                if (stack.TryRemove(w, doCloseSound: false)) closed++;
            return new { closed, remaining = stack.Count };
        }, Int("id", "Window ID."), Str("type", "Window type name substring."), Bool("all", "Close every window."));

        registry.Register("ui.dialog.choose", "Presses a button in a Dialog_MessageBox (button: A/B/C or its text) or picks an option in a Dialog_NodeTree (option: index or text). Defaults to the top such dialog.", ctx =>
        {
            Window w = FindDialog(ctx);
            if (w is Dialog_MessageBox box)
            {
                string which = ctx.GetString("button", "A")!;
                (string? text, Action? action) chosen = which.ToUpperInvariant() switch
                {
                    "A" => (box.buttonAText, box.buttonAAction),
                    "B" => (box.buttonBText, box.buttonBAction),
                    "C" => (box.buttonCText, box.buttonCAction),
                    _ => Match(box, which)
                };
                chosen.action?.Invoke();
                // Message boxes close after any button unless the action reopened something.
                Find.WindowStack.TryRemove(box, doCloseSound: false);
                return new { dialog = box.GetType().Name, pressed = chosen.text ?? which };
            }
            if (w is Dialog_NodeTree tree)
            {
                var node = Traverse.Create(tree).Field("curNode").GetValue<DiaNode>();
                if (node == null) throw new BridgeCommandException("NO_NODE", "Dialog has no current node.");
                DiaOption opt = PickOption(ctx, node);
                if (opt.disabled && !ctx.GetBool("force", false))
                    throw new BridgeCommandException("OPTION_DISABLED", $"Option is disabled: {opt.disabledReason}");
                AccessTools.Method(typeof(DiaOption), "Activate").Invoke(opt, null);
                return new { dialog = tree.GetType().Name, chose = OptionText(opt), stillOpen = Find.WindowStack.IsOpen(tree) };
            }
            throw new BridgeCommandException("NOT_A_DIALOG", $"{w.GetType().Name} is not a message box or node tree.");
        }, Int("id", "Window ID (default: top dialog)."), Str("button", "Message box: A, B, C or the button text."),
           Any("option", "Node tree: option index or text."), Bool("force", "Choose disabled options."));

        // ---- selection & inspection ------------------------------------------------------------

        registry.Register("ui.select", "Selects things by id (thingIds array or thingId), replacing the selection unless add=true. Empty clears it.", ctx =>
        {
            Map map = ctx.RequireMap();
            var sel = Find.Selector;
            if (!ctx.GetBool("add", false)) sel.ClearSelection();
            foreach (int id in Ids(ctx))
            {
                Thing t = RimWorldCommandContextExtensions.FindThingById(map, id) ?? throw new BridgeCommandException("THING_NOT_FOUND", $"Thing #{id} not found.");
                sel.Select(t, playSound: false, forceDesignatorDeselect: false);
            }
            return Selection();
        }, Any("thingIds", "Thing ids (array) to select."), Int("thingId", "One thing id."), Bool("add", "Add to the selection."), MapIndex);

        registry.Register("ui.selection", "The current selection.", _ => Selection());

        registry.Register("ui.inspect", "The inspect-pane string of a thing (what the bottom-left panel shows).", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing t = ctx.RequireThing(map);
            string text;
            try { text = t.GetInspectString(); } catch (Exception ex) { text = "(error: " + ex.Message + ")"; }
            return new { thingId = t.thingIDNumber, label = t.LabelCap.ToString(), inspect = text };
        }, Int("thingId", "Thing id.", true), MapIndex);

        // ---- gizmos ----------------------------------------------------------------------------

        registry.Register("ui.gizmos", "Lists the gizmos (command buttons) of a thing (thingId) or of the current selection, with index, label, description, type and disabled reason.", ctx =>
        {
            var gizmos = Gizmos(ctx);
            return new { count = gizmos.Count, gizmos = gizmos.Select((g, i) => DescribeGizmo(g, i)).ToList() };
        }, Int("thingId", "Thing id (default: current selection)."), MapIndex);

        registry.Register("ui.gizmo.invoke", "Invokes a gizmo by label (case-insensitive, substring) or index. Targeting gizmos are completed with target (thing id) or targetX/targetZ.", ctx =>
        {
            Map map = ctx.RequireMap();
            var gizmos = Gizmos(ctx);
            Gizmo g;
            if (ctx.GetInt("index") is int index)
            {
                if (index < 0 || index >= gizmos.Count) throw new BridgeCommandException("INVALID_PARAM", $"index {index} out of range ({gizmos.Count}).");
                g = gizmos[index];
            }
            else
            {
                string label = ctx.RequireString("label");
                g = gizmos.FirstOrDefault(x => string.Equals(GizmoLabel(x), label, StringComparison.OrdinalIgnoreCase))
                    ?? gizmos.FirstOrDefault(x => GizmoLabel(x)?.Contains(label, StringComparison.OrdinalIgnoreCase) == true)
                    ?? throw new BridgeCommandException("GIZMO_NOT_FOUND", $"No gizmo labelled '{label}'. Available: {string.Join(", ", gizmos.Select(GizmoLabel))}");
            }
            if (g.Disabled && !ctx.GetBool("force", false))
                throw new BridgeCommandException("GIZMO_DISABLED", $"'{GizmoLabel(g)}' is disabled: {g.disabledReason}");

            string how;
            switch (g)
            {
                case Command_Action ca when ca.action != null:
                    ca.action();
                    how = "action";
                    break;
                case Command_Toggle ct when ct.toggleAction != null:
                    ct.toggleAction();
                    how = "toggle";
                    break;
                default:
                    g.ProcessInput(Event.current ?? new Event());
                    how = "processInput";
                    break;
            }

            bool targeted = false;
            if (Find.Targeter.IsTargeting && TryGetTarget(ctx, map, out LocalTargetInfo target))
            {
                CompleteTargeting(target);
                targeted = true;
                how += "+target";
            }

            return new
            {
                invoked = GizmoLabel(g),
                how,
                targeted,
                stillTargeting = Find.Targeter.IsTargeting,
                toggleState = (g as Command_Toggle)?.isActive?.Invoke()
            };
        }, Str("label", "Gizmo label (exact, then substring)."), Int("index", "Gizmo index from ui.gizmos."), Int("thingId", "Owner thing (default: selection)."),
           Int("target", "Target thing id for targeting gizmos."), Int("targetX", "Target cell x."), Int("targetZ", "Target cell z."), Bool("force", "Invoke even if disabled."), MapIndex);

        registry.Register("ui.target", "Completes an active targeter (after a gizmo started one) on a thing (target) or cell (targetX/targetZ), or cancels it (cancel=true).", ctx =>
        {
            if (!Find.Targeter.IsTargeting) throw new BridgeCommandException("NOT_TARGETING", "No targeting is in progress.");
            if (ctx.GetBool("cancel", false)) { Find.Targeter.StopTargeting(); return new { cancelled = true }; }
            Map map = ctx.RequireMap();
            if (!TryGetTarget(ctx, map, out LocalTargetInfo target)) throw new BridgeCommandException("MISSING_PARAM", "Give target or targetX/targetZ.");
            CompleteTargeting(target);
            return new { targeted = true, stillTargeting = Find.Targeter.IsTargeting };
        }, Int("target", "Thing id."), Int("targetX", "Cell x."), Int("targetZ", "Cell z."), Bool("cancel", "Cancel targeting."), MapIndex);

        // ---- float menus -----------------------------------------------------------------------

        registry.Register("ui.floatMenu", "The right-click menu options a pawn (pawnId, or the selected pawns) would get at cell (x, z): index, label, disabled.", ctx =>
        {
            Map map = ctx.RequireMap();
            var options = FloatOptions(ctx, map, out var pawns);
            return new
            {
                pawns = pawns.Select(p => p.thingIDNumber).ToList(),
                count = options.Count,
                options = options.Select((o, i) => new { index = i, label = o.Label, disabled = o.Disabled, priority = o.Priority.ToString() }).ToList()
            };
        }, Int("pawnId", "Pawn (default: selected pawns)."), Int("x", "Cell x.", true), Int("z", "Cell z.", true), MapIndex);

        registry.Register("ui.floatMenu.choose", "Chooses a right-click option for a pawn at (x, z) by label (exact, then substring) or index.", ctx =>
        {
            Map map = ctx.RequireMap();
            var options = FloatOptions(ctx, map, out var pawns);
            FloatMenuOption opt;
            if (ctx.GetInt("index") is int index)
            {
                if (index < 0 || index >= options.Count) throw new BridgeCommandException("INVALID_PARAM", $"index {index} out of range ({options.Count}).");
                opt = options[index];
            }
            else
            {
                string label = ctx.RequireString("label");
                opt = options.FirstOrDefault(o => string.Equals(o.Label, label, StringComparison.OrdinalIgnoreCase))
                      ?? options.FirstOrDefault(o => o.Label?.Contains(label, StringComparison.OrdinalIgnoreCase) == true)
                      ?? throw new BridgeCommandException("OPTION_NOT_FOUND", $"No option '{label}'. Available: {string.Join(" | ", options.Select(o => o.Label))}");
            }
            if (opt.Disabled) throw new BridgeCommandException("OPTION_DISABLED", $"'{opt.Label}' is disabled.");
            opt.Chosen(colonistOrdering: true, floatMenu: null);
            return new
            {
                chose = opt.Label,
                pawns = pawns.Select(p => new { pawnId = p.thingIDNumber, curJob = p.CurJobDef?.defName }).ToList()
            };
        }, Int("pawnId", "Pawn (default: selected pawns)."), Int("x", "Cell x.", true), Int("z", "Cell z.", true),
           Str("label", "Option label."), Int("index", "Option index from ui.floatMenu."), MapIndex);

        // ---- designators -----------------------------------------------------------------------

        registry.Register("ui.designators", "Lists designators per architect category (or one category) with their type, label and build def.", ctx =>
        {
            string? category = ctx.GetString("category");
            var cats = DefDatabase<DesignationCategoryDef>.AllDefsListForReading
                .Where(c => category == null || string.Equals(c.defName, category, StringComparison.OrdinalIgnoreCase));
            return new
            {
                categories = cats.Select(c => new
                {
                    category = c.defName,
                    designators = c.AllResolvedDesignators.Select(d => new
                    {
                        type = d.GetType().Name,
                        label = d.LabelCap.ToString(),
                        buildDef = (d as Designator_Build)?.PlacingDef?.defName,
                        visible = d.Visible
                    }).ToList()
                }).ToList()
            };
        }, Str("category", "DesignationCategoryDef defName."));

        registry.Register("ui.designate", "Uses a designator as the player would: buildDef (+stuff, rot) for building, or designator (type name or label, e.g. Designator_Mine, 'Harvest') over cell x,z or rect x1,z1,x2,z2. Reports accepted and rejected cells.", ctx =>
        {
            Map map = ctx.RequireMap();
            Designator d = ResolveDesignator(ctx);
            var cells = ctx.Has("x1") ? ctx.RequireRect(map).Cells.ToList() : new List<IntVec3> { ctx.RequireCellIn(map) };

            var accepted = new List<IntVec3>();
            var rejected = new List<object>();
            foreach (IntVec3 c in cells)
            {
                AcceptanceReport r = d.CanDesignateCell(c);
                if (r.Accepted) accepted.Add(c);
                else if (rejected.Count < 50) rejected.Add(new { x = c.x, z = c.z, reason = r.Reason });
            }
            if (accepted.Count == 1) d.DesignateSingleCell(accepted[0]);
            else if (accepted.Count > 1) d.DesignateMultiCell(accepted);
            d.Finalize(accepted.Count > 0);
            return new { designator = d.GetType().Name, label = d.LabelCap.ToString(), requested = cells.Count, accepted = accepted.Count, rejected };
        }, Str("designator", "Designator type name or label."), Str("buildDef", "ThingDef/TerrainDef to build (uses Designator_Build)."),
           Str("stuff", "Stuff for buildDef."), Str("rot", "Rotation for buildDef."),
           Int("x", "Cell x."), Int("z", "Cell z."), Int("x1", "Rect corner."), Int("z1", "Rect corner."), Int("x2", "Rect corner."), Int("z2", "Rect corner."), MapIndex);

        // ---- tabs, keys, camera ----------------------------------------------------------------

        registry.Register("ui.openTab", "Opens a main tab (MainButtonDef defName, e.g. Work, Research, Architect), or closes the open one (tab omitted).", ctx =>
        {
            var root = Find.MainTabsRoot;
            if (ctx.GetString("tab") is not { Length: > 0 } tabName)
            {
                root.EscapeCurrentTab(playSound: false);
                return new { open = root.OpenTab?.defName };
            }
            MainButtonDef def = DefDatabase<MainButtonDef>.GetNamedSilentFail(tabName)
                ?? throw new BridgeCommandException("UNKNOWN_DEF", $"MainButtonDef '{tabName}' not found. Available: {string.Join(", ", DefDatabase<MainButtonDef>.AllDefs.Select(d => d.defName))}");
            root.SetCurrentTab(def, playSound: false);
            return new { open = root.OpenTab?.defName };
        }, Str("tab", "MainButtonDef defName."));

        registry.Register("ui.pressKeyBinding", "Best effort: makes a KeyBindingDef report pressed (KeyDownEvent/JustPressed/IsDown) for the next frames, as if the player pressed its key.", ctx =>
        {
            KeyBindingDef def = ctx.RequireDef<KeyBindingDef>("keyBinding");
            int frames = Math.Clamp(ctx.GetInt("frames", 1)!.Value, 1, 120);
            Patches.KeyBindingPatches.Press(def, frames);
            return new { keyBinding = def.defName, frames };
        }, Str("keyBinding", "KeyBindingDef defName (e.g. TogglePause, Cancel).", true), Int("frames", "How many frames it reads as pressed (default 1)."));

        // ---- screenshots -----------------------------------------------------------------------

        registry.RegisterAsync("ui.screenshot", "Captures the game window as PNG. Returns base64 (unless includeData=false) and, when save=true or fileName is given, the saved file path.", ctx =>
        {
            string? fileName = ctx.GetString("fileName");
            bool save = ctx.GetBool("save", fileName != null);
            bool includeData = ctx.GetBool("includeData", true);
            int? maxWidth = ctx.GetInt("maxWidth");
            string? path = null;
            if (save)
            {
                Directory.CreateDirectory(GenFilePaths.ScreenshotFolderPath);
                path = Path.Combine(GenFilePaths.ScreenshotFolderPath, (fileName ?? $"rimbridge_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}") + ".png");
            }
            return new ScreenshotContinuation(path, includeData, maxWidth);
        }, Bool("includeData", "Include base64 PNG data (default true)."), Bool("save", "Keep the file in the Screenshots folder."), Str("fileName", "File name (implies save)."), Int("maxWidth", "Optional max width in pixels to downscale the PNG."));
        registry.RegisterAlias("sys.screenshot", "ui.screenshot");
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private sealed class ScreenshotContinuation : IFrameContinuation
    {
        private readonly bool includeData;
        private readonly string? path;
        private readonly int? maxWidth;
        private bool done;
        private byte[]? bytes;
        private string? error;

        public ScreenshotContinuation(string? path, bool includeData, int? maxWidth = null)
        {
            this.path = path;
            this.includeData = includeData;
            this.maxWidth = maxWidth;
            ScreenshotService.Request((b, e) => { bytes = b; error = e; done = true; }, path, maxWidth);
        }

        public bool Step(out object? result)
        {
            if (!done) { result = null; return false; }
            if (bytes == null) throw new BridgeCommandException("SCREENSHOT_FAILED", error ?? "unknown error");
            result = new
            {
                format = "png",
                bytes = bytes.Length,
                width = Screen.width,
                height = Screen.height,
                path,
                base64 = includeData ? Convert.ToBase64String(bytes) : null
            };
            return true;
        }
    }

    private static object DescribeWindow(Window w, int topIndex)
    {
        object? buttons = null, options = null;
        string? text = null;
        if (w is Dialog_MessageBox box)
        {
            text = box.text.Resolve();
            buttons = new[] { ("A", box.buttonAText), ("B", box.buttonBText), ("C", box.buttonCText) }
                .Where(b => !string.IsNullOrEmpty(b.Item2)).Select(b => new { key = b.Item1, text = b.Item2 }).ToList();
        }
        else if (w is Dialog_NodeTree tree && Traverse.Create(tree).Field("curNode").GetValue<DiaNode>() is { } node)
        {
            text = node.text.Resolve();
            options = node.options.Select((o, i) => new { index = i, text = OptionText(o), disabled = o.disabled, disabledReason = o.disabledReason }).ToList();
        }
        if (text != null && text.Length > 600) text = text[..600] + "…";
        return new
        {
            id = w.ID,
            topIndex,
            type = w.GetType().FullName,
            title = w.optionalTitle,
            rect = new { x = w.windowRect.x, y = w.windowRect.y, width = w.windowRect.width, height = w.windowRect.height },
            forcePause = w.forcePause,
            absorbInputAroundWindow = w.absorbInputAroundWindow,
            text,
            buttons,
            options
        };
    }

    private static Window FindDialog(CommandContext ctx)
    {
        var stack = Find.WindowStack.Windows;
        if (ctx.GetInt("id") is int id)
            return stack.FirstOrDefault(w => w.ID == id) ?? throw new BridgeCommandException("WINDOW_NOT_FOUND", $"No window with id {id}.");
        for (int i = stack.Count - 1; i >= 0; i--)
            if (stack[i] is Dialog_MessageBox or Dialog_NodeTree) return stack[i];
        throw new BridgeCommandException("NO_DIALOG", "No message box or node tree is open.");
    }

    private static (string? text, Action? action) Match(Dialog_MessageBox box, string text)
    {
        if (string.Equals(box.buttonAText, text, StringComparison.OrdinalIgnoreCase)) return (box.buttonAText, box.buttonAAction);
        if (string.Equals(box.buttonBText, text, StringComparison.OrdinalIgnoreCase)) return (box.buttonBText, box.buttonBAction);
        if (string.Equals(box.buttonCText, text, StringComparison.OrdinalIgnoreCase)) return (box.buttonCText, box.buttonCAction);
        throw new BridgeCommandException("BUTTON_NOT_FOUND", $"No button '{text}' (have: {box.buttonAText}, {box.buttonBText}, {box.buttonCText}).");
    }

    private static string? OptionText(DiaOption o) => Traverse.Create(o).Field("text").GetValue<string>();

    private static DiaOption PickOption(CommandContext ctx, DiaNode node)
    {
        if (!ctx.TryGetProperty("option", out var el) || el.ValueKind == JsonValueKind.Null)
            return node.options.FirstOrDefault() ?? throw new BridgeCommandException("NO_OPTIONS", "Node has no options.");
        if (el.ValueKind == JsonValueKind.Number)
        {
            int i = el.GetInt32();
            if (i < 0 || i >= node.options.Count) throw new BridgeCommandException("INVALID_PARAM", $"option {i} out of range ({node.options.Count}).");
            return node.options[i];
        }
        string text = el.GetString() ?? "";
        return node.options.FirstOrDefault(o => string.Equals(OptionText(o), text, StringComparison.OrdinalIgnoreCase))
               ?? node.options.FirstOrDefault(o => OptionText(o)?.Contains(text, StringComparison.OrdinalIgnoreCase) == true)
               ?? throw new BridgeCommandException("OPTION_NOT_FOUND", $"No option '{text}'.");
    }

    private static IEnumerable<int> Ids(CommandContext ctx)
    {
        if (ctx.TryGetProperty("thingIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var e in arr.EnumerateArray()) yield return e.GetInt32();
        if (ctx.GetInt("thingId") is int one) yield return one;
    }

    private static object Selection() => new
    {
        count = Find.Selector.NumSelected,
        selected = Find.Selector.SelectedObjectsListForReading.Select(o => o switch
        {
            Thing t => (object)new { kind = "thing", thingId = t.thingIDNumber, def = t.def.defName, label = t.LabelShort },
            Zone z => new { kind = "zone", id = z.ID, label = z.label },
            _ => new { kind = o.GetType().Name, label = o.ToString() }
        }).ToList()
    };

    private static List<Gizmo> Gizmos(CommandContext ctx)
    {
        IEnumerable<ISelectable> owners;
        if (ctx.Has("thingId"))
        {
            Map map = ctx.RequireMap();
            owners = new[] { (ISelectable)ctx.RequireThing(map) };
        }
        else
        {
            owners = Find.Selector.SelectedObjectsListForReading.OfType<ISelectable>().ToList();
            if (!owners.Any()) throw new BridgeCommandException("NOTHING_SELECTED", "Nothing is selected; pass thingId or call ui.select.");
        }
        var list = new List<Gizmo>();
        foreach (var o in owners)
            foreach (var g in o.GetGizmos())
                if (g != null && g.Visible) list.Add(g);
        return list;
    }

    private static string? GizmoLabel(Gizmo g) => g switch
    {
        Command c => c.LabelCap ?? c.defaultLabel,
        _ => g.GetType().Name
    };

    private static object DescribeGizmo(Gizmo g, int index)
    {
        var c = g as Command;
        string? desc = null;
        try { desc = c?.Desc; } catch { }
        if (desc != null && desc.Length > 300) desc = desc[..300] + "…";
        return new
        {
            index,
            label = GizmoLabel(g),
            type = g.GetType().Name,
            description = desc,
            disabled = g.Disabled,
            disabledReason = g.disabledReason,
            toggleActive = (g as Command_Toggle)?.isActive?.Invoke(),
            targeting = g is Command_Target || g is Command_VerbTarget || g is Command_Ability
        };
    }

    private static bool TryGetTarget(CommandContext ctx, Map map, out LocalTargetInfo target)
    {
        if (ctx.GetInt("target") is int id)
        {
            target = RimWorldCommandContextExtensions.FindThingById(map, id) ?? throw new BridgeCommandException("THING_NOT_FOUND", $"Target #{id} not found.");
            return true;
        }
        if (ctx.GetInt("targetX") is int x && ctx.GetInt("targetZ") is int z)
        {
            target = new IntVec3(x, 0, z);
            return true;
        }
        target = LocalTargetInfo.Invalid;
        return false;
    }

    /// <summary>Finishes whatever the targeter is waiting for, as if the player clicked the target.</summary>
    private static void CompleteTargeting(LocalTargetInfo target)
    {
        var targeter = Find.Targeter;
        using (ScopedMouseOverride.WithMapCell(target.Cell))
        {
            if (targeter.targetingSource != null)
            {
                AccessTools.Method(typeof(Targeter), "OrderVerbForceTarget").Invoke(targeter, null);
            }
            else if (Traverse.Create(targeter).Field("action").GetValue<Action<LocalTargetInfo>>() is { } action)
            {
                action(target);
            }
        }
        if (targeter.IsTargeting) targeter.StopTargeting();
    }

    private static List<FloatMenuOption> FloatOptions(CommandContext ctx, Map map, out List<Pawn> pawns)
    {
        pawns = ctx.Has("pawnId")
            ? new List<Pawn> { ctx.RequirePawn(map) }
            : Find.Selector.SelectedPawns.Where(p => p.IsColonistPlayerControlled).ToList();
        if (pawns.Count == 0) throw new BridgeCommandException("NO_PAWN", "Pass pawnId or select colonists first.");
        IntVec3 cell = ctx.RequireCellIn(map);
        if (!ctx.Has("pawnId") || !Find.Selector.IsSelected(pawns[0]))
        {
            Find.Selector.ClearSelection();
            foreach (var p in pawns) Find.Selector.Select(p, playSound: false, forceDesignatorDeselect: false);
        }
        using (ScopedMouseOverride.WithMapCell(cell))
            return FloatMenuMakerMap.GetOptions(pawns, cell.ToVector3Shifted(), out _);
    }

    private static Designator ResolveDesignator(CommandContext ctx)
    {
        if (ctx.GetString("buildDef") is { Length: > 0 } buildName)
        {
            BuildableDef def = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(buildName)
                               ?? DefDatabase<TerrainDef>.GetNamedSilentFail(buildName)
                               ?? throw new BridgeCommandException("UNKNOWN_DEF", $"No buildable '{buildName}'.");
            var build = new Designator_Build(def);
            if (ctx.GetDef<ThingDef>("stuff") is { } stuff) build.SetStuffDef(stuff);
            if (ctx.Has("rot")) Traverse.Create(build).Field("placingRot").SetValue(ctx.GetRot());
            return build;
        }
        string name = ctx.RequireString("designator");
        var all = DefDatabase<DesignationCategoryDef>.AllDefsListForReading.SelectMany(c => c.AllResolvedDesignators).ToList();
        return all.FirstOrDefault(d => string.Equals(d.GetType().Name, name, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(d => string.Equals(d.LabelCap.ToString(), name, StringComparison.OrdinalIgnoreCase))
               ?? all.FirstOrDefault(d => d.GetType().Name.Contains(name, StringComparison.OrdinalIgnoreCase))
               ?? TryCreate(name)
               ?? throw new BridgeCommandException("DESIGNATOR_NOT_FOUND", $"No designator '{name}'. See ui.designators.");
    }

    private static Designator? TryCreate(string typeName)
    {
        Type? t = GenTypes.GetTypeInAnyAssembly(typeName) ?? GenTypes.GetTypeInAnyAssembly("RimWorld." + typeName) ?? GenTypes.GetTypeInAnyAssembly("Verse." + typeName);
        if (t == null || !typeof(Designator).IsAssignableFrom(t) || t.GetConstructor(Type.EmptyTypes) == null) return null;
        return (Designator)Activator.CreateInstance(t)!;
    }
}
