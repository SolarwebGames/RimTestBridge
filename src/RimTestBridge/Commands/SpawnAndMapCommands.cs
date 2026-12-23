using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

internal static class SpawnAndMapCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("spawn.thing", "Spawns any ThingDef at (x, z) with optional stuff, rot, stackCount, quality, faction, and wipeMode.", ctx =>
        {
            Map map = ctx.RequireMap();
            ThingDef def = ctx.RequireDef<ThingDef>("defName");
            IntVec3 cell = ctx.RequireCell();
            EnsureInBounds(cell, map);

            ThingDef? stuff = ctx.GetDef<ThingDef>("stuff");
            if (stuff == null && def.MadeFromStuff)
                stuff = GenStuff.DefaultStuffFor(def);

            Rot4 rot = ParseRot(ctx.GetString("rot"));
            int stackCount = ctx.GetInt("stackCount", 1)!.Value;
            bool minified = ctx.GetBool("minified", false);
            bool direct = ctx.GetBool("direct", true);
            string? wipeModeStr = ctx.GetString("wipeMode");
            string? factionStr = ctx.GetString("faction");
            string? qualityStr = ctx.GetString("quality");

            Thing thing = ThingMaker.MakeThing(def, stuff);

            if (!string.IsNullOrWhiteSpace(qualityStr) &&
                Enum.TryParse<QualityCategory>(qualityStr, ignoreCase: true, out var qc))
            {
                thing.TryGetComp<CompQuality>()?.SetQuality(qc, ArtGenerationContext.Colony);
            }

            if (thing.def.CanHaveFaction)
            {
                Faction? faction = ResolveFaction(factionStr, defaultPlayer: true);
                if (faction != null)
                    thing.SetFaction(faction);
            }

            if (stackCount > 0)
                thing.stackCount = Math.Min(stackCount, def.stackLimit);

            if (minified && thing.def.Minifiable)
                thing = thing.MakeMinified();

            Thing spawned;
            if (!string.IsNullOrWhiteSpace(wipeModeStr) &&
                Enum.TryParse<WipeMode>(wipeModeStr, ignoreCase: true, out var wipeMode))
            {
                spawned = GenSpawn.Spawn(thing, cell, map, rot, wipeMode);
            }
            else if (def.category == ThingCategory.Building)
            {
                spawned = GenSpawn.Spawn(thing, cell, map, rot, WipeMode.Vanish);
            }
            else
            {
                GenPlace.TryPlaceThing(thing, cell, map, direct ? ThingPlaceMode.Direct : ThingPlaceMode.Near);
                spawned = thing;
            }

            spawned.Notify_DebugSpawned();

            return new
            {
                thingId = spawned.thingIDNumber,
                loadId = spawned.GetUniqueLoadID(),
                defName = spawned.def.defName,
                stuff = spawned.Stuff?.defName,
                pos = new { x = spawned.Position.x, z = spawned.Position.z },
                rot = spawned.Rotation.ToStringWord(),
                stackCount = spawned.stackCount,
                faction = spawned.Faction?.Name
            };
        }, Str("defName", "ThingDef defName.", true), Int("x", "Cell x.", true), Int("z", "Cell z.", true),
           Str("stuff", "Stuff ThingDef defName."), Str("rot", "North, East, South, or West."), Int("stackCount", "Stack count (default 1)."),
           Bool("minified", "Spawn minified if minifiable."), Bool("direct", "Place directly (default true); false uses Near."),
           Str("wipeMode", "Vanish, FullRefund, VanishOrMoveAside, etc."), Str("faction", "'player', 'none', FactionDef, or faction name."),
           Str("quality", "Awful..Legendary."), MapIndex);

        registry.Register("spawn.pawn", "Generates and spawns a Pawn of PawnKindDef at (x, z).", ctx =>
        {
            Map map = ctx.RequireMap();
            PawnKindDef kind = ctx.RequireDef<PawnKindDef>("kindDef");
            IntVec3 cell = ctx.RequireCell();
            EnsureInBounds(cell, map);

            string? factionStr = ctx.GetString("faction");
            Faction? faction = !string.IsNullOrWhiteSpace(factionStr)
                ? ResolveFaction(factionStr, defaultPlayer: false)
                : FactionUtility.DefaultFactionFrom(kind.defaultFactionDef) ?? Faction.OfPlayerSilentFail;

            float? fixedAge = ctx.GetFloat("age");
            // Random backstories, traits and genes can disable work: capableOf makes the generator re-roll
            // until none of the listed work types is disabled.
            List<WorkTypeDef> capableOf = ctx.Has("capableOf")
                ? ctx.GetStringList("capableOf")
                    .Select(n => DefDatabase<WorkTypeDef>.GetNamedSilentFail(n)
                        ?? throw new BridgeCommandException("UNKNOWN_WORKTYPE", $"WorkTypeDef '{n}' not found."))
                    .ToList()
                : new List<WorkTypeDef>();
            // skills {SkillDef: level} are set after generation; the generator only re-rolls a pawn for whom
            // one of them is totally disabled, since its level could not be raised.
            var skills = new List<(SkillDef def, int level)>();
            if (ctx.TryGetProperty("skills", out var skillsEl) && skillsEl.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var s in skillsEl.EnumerateObject())
                    skills.Add((DefDatabase<SkillDef>.GetNamedSilentFail(s.Name)
                        ?? throw new BridgeCommandException("UNKNOWN_SKILL", $"SkillDef '{s.Name}' not found."), s.Value.GetInt32()));
            IEnumerable<string> Missing(Pawn p) =>
                capableOf.Where(p.WorkTypeIsDisabled).Select(w => w.defName)
                    .Concat(skills.Where(s => p.skills?.GetSkill(s.def) is not { TotallyDisabled: false }).Select(s => s.def.defName));
            bool Capable(Pawn p) => !Missing(p).Any();
            var request = new PawnGenerationRequest(
                kind,
                faction,
                PawnGenerationContext.NonPlayer,
                map.Tile,
                validatorPreGear: capableOf.Count + skills.Count > 0 ? Capable : null,
                fixedBiologicalAge: fixedAge);

            Pawn pawn = PawnGenerator.GeneratePawn(request);
            // After 100 failed tries vanilla gives up on the validator and returns any pawn.
            if (!Capable(pawn))
            {
                string disabled = string.Join(", ", Missing(pawn));
                Find.WorldPawns.PassToWorld(pawn, RimWorld.Planet.PawnDiscardDecideMode.Discard);
                throw new BridgeCommandException("PAWN_INCAPABLE", $"Could not generate a {kind.defName} able to do {disabled}.");
            }
            foreach (var (def, level) in skills)
                pawn.skills!.GetSkill(def).Level = Math.Clamp(level, 0, 20);
            string? customName = ctx.GetString("name");
            if (!string.IsNullOrWhiteSpace(customName))
                pawn.Name = new NameSingle(customName);

            GenSpawn.Spawn(pawn, cell, map);

            if (ctx.GetBool("drafted", false) && pawn.drafter != null)
                pawn.drafter.Drafted = true;

            return new
            {
                pawnId = pawn.thingIDNumber,
                thingId = pawn.thingIDNumber,
                kindDef = pawn.kindDef.defName,
                name = pawn.LabelShort,
                faction = pawn.Faction?.Name,
                pos = new { x = pawn.Position.x, z = pawn.Position.z }
            };
        }, Str("kindDef", "PawnKindDef defName (e.g. Colonist).", true), Int("x", "Cell x.", true), Int("z", "Cell z.", true),
           Str("faction", "'player', 'none', FactionDef, or faction name."), Num("age", "Fixed biological age."),
           Str("name", "Custom pawn short name."), Bool("drafted", "Spawn drafted (default false)."),
           Any("capableOf", "WorkTypeDef names (comma-separated string or array) the pawn must be able to do; generation re-rolls until none is disabled."),
           Any("skills", "Object {SkillDef: level 0-20} set after generation; re-rolls only past a pawn with one of them totally disabled."), MapIndex);

        registry.Register("spawn.blueprint", "Places a construction blueprint for a BuildableDef at (x, z).", ctx =>
        {
            Map map = ctx.RequireMap();
            BuildableDef? def = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(ctx.RequireString("defName"))
                ?? DefDatabase<TerrainDef>.GetNamedSilentFail(ctx.RequireString("defName"));
            if (def == null)
                throw new BridgeCommandException("UNKNOWN_DEF", $"BuildableDef '{ctx.RequireString("defName")}' not found.");

            IntVec3 cell = ctx.RequireCell();
            EnsureInBounds(cell, map);

            ThingDef? stuff = ctx.GetDef<ThingDef>("stuff");
            if (stuff == null && def.MadeFromStuff)
                stuff = GenStuff.DefaultStuffFor(def);

            Rot4 rot = ParseRot(ctx.GetString("rot"));
            Faction faction = ResolveFaction(ctx.GetString("faction"), defaultPlayer: true) ?? Faction.OfPlayer;

            Blueprint_Build bp = GenConstruct.PlaceBlueprintForBuild(def, cell, map, rot, faction, stuff);
            return new
            {
                thingId = bp.thingIDNumber,
                loadId = bp.GetUniqueLoadID(),
                defName = bp.def.defName,
                pos = new { x = bp.Position.x, z = bp.Position.z }
            };
        }, Str("defName", "BuildableDef (ThingDef or TerrainDef) defName.", true), Int("x", "Cell x.", true), Int("z", "Cell z.", true),
           Str("stuff", "Stuff ThingDef defName."), Str("rot", "North, East, South, or West."), Str("faction", "Faction (default player)."), MapIndex);

        registry.Register("map.setTerrain", "Sets TerrainDef on a single cell or rectangle (x1,z1..x2,z2).", ctx =>
        {
            Map map = ctx.RequireMap();
            TerrainDef terrain = ctx.RequireDef<TerrainDef>("terrainDef");
            CellRect rect = ReadCellOrRect(ctx, map);

            int changed = 0;
            foreach (IntVec3 c in rect)
            {
                if (!c.InBounds(map)) continue;
                map.terrainGrid.SetTerrain(c, terrain);
                changed++;
            }

            return new { terrainDef = terrain.defName, cellsUpdated = changed };
        }, Str("terrainDef", "TerrainDef defName.", true), Int("x", "Single cell x."), Int("z", "Single cell z."),
           Int("x1", "Rect corner x1."), Int("z1", "Rect corner z1."), Int("x2", "Rect corner x2."), Int("z2", "Rect corner z2."), MapIndex);

        registry.Register("map.setRoof", "Sets or clears RoofDef on a single cell or rectangle (roofDef=null clears roof).", ctx =>
        {
            Map map = ctx.RequireMap();
            RoofDef? roof = ctx.GetDef<RoofDef>("roofDef");
            CellRect rect = ReadCellOrRect(ctx, map);

            int changed = 0;
            foreach (IntVec3 c in rect)
            {
                if (!c.InBounds(map)) continue;
                map.roofGrid.SetRoof(c, roof);
                changed++;
            }

            return new { roofDef = roof?.defName, cellsUpdated = changed };
        }, Str("roofDef", "RoofDef defName (omit/null to clear roof)."), Int("x", "Single cell x."), Int("z", "Single cell z."),
           Int("x1", "Rect corner x1."), Int("z1", "Rect corner z1."), Int("x2", "Rect corner x2."), Int("z2", "Rect corner z2."), MapIndex);

        registry.Register("map.clearRect", "Destroys things in a rectangle to prepare a clean test pad.", ctx =>
        {
            Map map = ctx.RequireMap();
            CellRect rect = ReadCellOrRect(ctx, map);
            bool clearRoof = ctx.GetBool("clearRoof", false);
            bool includePawns = ctx.GetBool("includePawns", false);

            int destroyed = 0;
            foreach (IntVec3 c in rect)
            {
                if (!c.InBounds(map)) continue;
                var things = c.GetThingList(map).ToList();
                foreach (Thing t in things)
                {
                    if (t is Pawn && !includePawns) continue;
                    if (!t.Destroyed && t.def.destroyable)
                    {
                        t.Destroy(DestroyMode.Vanish);
                        destroyed++;
                    }
                }
                if (clearRoof)
                    map.roofGrid.SetRoof(c, null);
            }

            if (clearRoof)
                map.roofCollapseBuffer.Clear();

            return new { destroyedCount = destroyed, cells = rect.Area };
        }, Int("x1", "Rect corner x1."), Int("z1", "Rect corner z1."), Int("x2", "Rect corner x2."), Int("z2", "Rect corner z2."),
           Int("x", "Single cell x."), Int("z", "Single cell z."), Bool("clearRoof", "Also remove roofs."), Bool("includePawns", "Also destroy pawns."), MapIndex);

        registry.Register("map.buildRoom", "Builds an enclosed test room (walls, floor, roof, optional door) at (x, z, width, height).", ctx =>
        {
            Map map = ctx.RequireMap();
            int x = ctx.RequireInt("x");
            int z = ctx.RequireInt("z");
            int width = ctx.RequireInt("width");
            int height = ctx.RequireInt("height");
            if (width < 3 || height < 3)
                throw new BridgeCommandException("INVALID_PARAM", "Room width and height must be >= 3.");

            var rect = new CellRect(x, z, width, height);
            if (!rect.FullyContainedWithin(new CellRect(0, 0, map.Size.x, map.Size.z)))
                throw new BridgeCommandException("OUT_OF_BOUNDS", $"Room rect ({x},{z},{width}x{height}) exceeds map bounds ({map.Size.x}x{map.Size.z}).");

            ThingDef wallDef = ctx.GetDef<ThingDef>("wallDef") ?? ThingDefOf.Wall;
            ThingDef? wallStuff = ctx.GetDef<ThingDef>("stuff") ?? (wallDef.MadeFromStuff ? ThingDefOf.Steel : null);
            TerrainDef? floorDef = ctx.GetDef<TerrainDef>("floorDef") ?? DefDatabase<TerrainDef>.GetNamedSilentFail("MetalTile");
            RoofDef? roofDef = ctx.GetBool("roofed", true)
                ? (ctx.GetDef<RoofDef>("roofDef") ?? RoofDefOf.RoofConstructed)
                : null;
            string? doorSide = ctx.GetString("doorSide");
            ThingDef doorDef = ctx.GetDef<ThingDef>("doorDef") ?? ThingDefOf.Door;

            IntVec3? doorCell = doorSide?.ToLowerInvariant() switch
            {
                "south" => new IntVec3(x + width / 2, 0, z),
                "north" => new IntVec3(x + width / 2, 0, z + height - 1),
                "west" => new IntVec3(x, 0, z + height / 2),
                "east" => new IntVec3(x + width - 1, 0, z + height / 2),
                _ => null
            };

            foreach (IntVec3 c in rect)
            {
                foreach (Thing t in c.GetThingList(map).ToList())
                {
                    if (t is not Pawn && !t.Destroyed && t.def.destroyable)
                        t.Destroy(DestroyMode.Vanish);
                }

                if (floorDef != null)
                    map.terrainGrid.SetTerrain(c, floorDef);

                map.roofGrid.SetRoof(c, roofDef);
            }

            int wallCount = 0;
            int? doorThingId = null;

            foreach (IntVec3 c in rect.EdgeCells)
            {
                bool isDoor = doorCell.HasValue && c == doorCell.Value;
                ThingDef pieceDef = isDoor ? doorDef : wallDef;
                ThingDef? pieceStuff = pieceDef.MadeFromStuff ? (wallStuff ?? GenStuff.DefaultStuffFor(pieceDef)) : null;

                Thing piece = ThingMaker.MakeThing(pieceDef, pieceStuff);
                if (piece.def.CanHaveFaction)
                    piece.SetFaction(Faction.OfPlayerSilentFail);

                Thing spawned = GenSpawn.Spawn(piece, c, map, WipeMode.Vanish);
                if (isDoor) doorThingId = spawned.thingIDNumber;
                else wallCount++;
            }

            map.roofCollapseBuffer.Clear();

            IntVec3 center = rect.CenterCell;
            return new
            {
                bounds = new { x, z, width, height },
                interior = new { x = x + 1, z = z + 1, width = width - 2, height = height - 2 },
                center = new { x = center.x, z = center.z },
                wallCount,
                doorThingId,
                doorCell = doorCell.HasValue ? new { x = doorCell.Value.x, z = doorCell.Value.z } : null,
                roomId = center.GetRoom(map)?.ID
            };
        }, Int("x", "Bottom-left x.", true), Int("z", "Bottom-left z.", true), Int("width", "Room width (>=3).", true), Int("height", "Room height (>=3).", true),
           Str("wallDef", "Wall ThingDef (default Wall)."), Str("stuff", "Wall/door stuff (default Steel)."), Str("floorDef", "Floor TerrainDef (default MetalTile)."),
           Bool("roofed", "Build roof (default true)."), Str("roofDef", "RoofDef (default RoofConstructed)."), Str("doorSide", "north, south, east, or west."),
           Str("doorDef", "Door ThingDef (default Door)."), MapIndex);

        registry.Register("map.destroyThing", "Destroys a spawned thing by thingId or loadId.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = FindThingById(ctx, map);
            string modeStr = ctx.GetString("mode", "Vanish")!;
            if (!Enum.TryParse<DestroyMode>(modeStr, ignoreCase: true, out var mode))
                mode = DestroyMode.Vanish;

            int id = thing.thingIDNumber;
            string defName = thing.def.defName;
            thing.Destroy(mode);
            return new { destroyed = true, thingId = id, defName, mode = mode.ToString() };
        }, Int("thingId", "Thing id."), Str("loadId", "Unique loadId (alternative to thingId)."), Str("mode", "DestroyMode (default Vanish)."), MapIndex);

        registry.Register("map.moveCamera", "Jumps the camera to cell (x, z) with optional zoom.", ctx =>
        {
            Map map = ctx.RequireMap();
            IntVec3 cell = ctx.RequireCell();
            EnsureInBounds(cell, map);

            if (Find.CurrentMap != map)
                Current.Game.CurrentMap = map;

            Find.CameraDriver.JumpToCurrentMapLoc(cell);
            float? zoom = ctx.GetFloat("rootSize");
            if (zoom.HasValue && zoom.Value > 0f)
                Find.CameraDriver.SetRootPosAndSize(cell.ToVector3Shifted(), zoom.Value);

            return new { x = cell.x, z = cell.z };
        }, Int("x", "Cell x.", true), Int("z", "Cell z.", true), Num("rootSize", "Optional camera zoom (smaller = closer)."), MapIndex);
    }

    internal static void EnsureInBounds(IntVec3 cell, Map map)
    {
        if (!cell.InBounds(map))
            throw new BridgeCommandException("OUT_OF_BOUNDS", $"Cell ({cell.x}, {cell.z}) is outside map bounds ({map.Size.x}x{map.Size.z}).");
    }

    internal static CellRect ReadCellOrRect(CommandContext ctx, Map map)
    {
        if (ctx.TryGetProperty("x1", out _))
        {
            int x1 = ctx.RequireInt("x1");
            int z1 = ctx.RequireInt("z1");
            int x2 = ctx.RequireInt("x2");
            int z2 = ctx.RequireInt("z2");
            return CellRect.FromLimits(x1, z1, x2, z2);
        }

        IntVec3 c = ctx.RequireCell();
        EnsureInBounds(c, map);
        return CellRect.SingleCell(c);
    }

    internal static Thing FindThingById(CommandContext ctx, Map map)
    {
        int? thingId = ctx.GetInt("thingId");
        string? loadId = ctx.GetString("loadId");

        foreach (Thing t in map.listerThings.AllThings)
        {
            if (thingId.HasValue && t.thingIDNumber == thingId.Value) return t;
            if (!string.IsNullOrEmpty(loadId) && t.GetUniqueLoadID() == loadId) return t;
        }

        throw new BridgeCommandException("THING_NOT_FOUND", $"Thing not found (thingId={thingId}, loadId={loadId}).");
    }

    private static Rot4 ParseRot(string? rotStr)
    {
        if (string.IsNullOrWhiteSpace(rotStr)) return Rot4.North;
        return rotStr.ToLowerInvariant() switch
        {
            "north" or "n" or "0" => Rot4.North,
            "east" or "e" or "1" => Rot4.East,
            "south" or "s" or "2" => Rot4.South,
            "west" or "w" or "3" => Rot4.West,
            _ => throw new BridgeCommandException("INVALID_PARAM", $"Invalid rotation '{rotStr}'.")
        };
    }

    private static Faction? ResolveFaction(string? factionStr, bool defaultPlayer)
    {
        if (string.IsNullOrWhiteSpace(factionStr))
            return defaultPlayer ? Faction.OfPlayerSilentFail : null;

        if (string.Equals(factionStr, "none", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.Equals(factionStr, "player", StringComparison.OrdinalIgnoreCase))
            return Faction.OfPlayerSilentFail;

        FactionDef? fDef = DefDatabase<FactionDef>.GetNamedSilentFail(factionStr);
        if (fDef != null)
            return Find.FactionManager.FirstFactionOfDef(fDef);

        return Find.FactionManager.AllFactionsListForReading
            .FirstOrDefault(f => string.Equals(f.Name, factionStr, StringComparison.OrdinalIgnoreCase));
    }
}
