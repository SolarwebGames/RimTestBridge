using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using UnityEngine;
using Verse;
using Verse.AI;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>Generic pawn control and inspection (<c>pawn.*</c>).</summary>
internal static class PawnCommands
{
    private static readonly BridgeParam PawnId = Int("pawnId", "thingIDNumber of the pawn.", required: true);

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("pawn.inspect", "Pawn state: position, job, drafted, needs, health (hediffs, capacities), skills, traits, work, equipment and apparel. Pass sections (e.g. ['job','hediffs','needs']) or brief=true to narrow output.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn p = ctx.RequirePawn(map);
            var sections = ctx.GetStringList("sections");
            bool brief = ctx.GetBool("brief", false);
            return Describe(p, detailed: !brief, sections.Count > 0 ? new HashSet<string>(sections, StringComparer.OrdinalIgnoreCase) : null);
        }, PawnId, Any("sections", "Subset of sections: job, needs, hediffs, capacities, skills, traits, work, equipment."), Bool("brief", "Return only core identity, position, job and health summary."), MapIndex);

        registry.Register("pawn.draft", "Drafts or undrafts a pawn.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn p = ctx.RequirePawn(map);
            if (p.drafter == null) throw new BridgeCommandException("NOT_DRAFTABLE", $"Pawn #{p.thingIDNumber} cannot be drafted.");
            p.drafter.Drafted = ctx.GetBool("drafted", true);
            return new { pawnId = p.thingIDNumber, drafted = p.Drafted };
        }, PawnId, Bool("drafted", "true to draft (default), false to undraft."), MapIndex);

        registry.Register("pawn.goto", "Drafts (optional) and orders a pawn to walk to cell (x, z).", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            IntVec3 dest = ctx.RequireCellIn(map);

            bool draft = ctx.GetBool("draft", true);
            bool playerForced = ctx.GetBool("playerForced", true);
            if (draft && pawn.drafter != null && !pawn.Drafted)
                pawn.drafter.Drafted = true;

            Job job = JobMaker.MakeJob(JobDefOf.Goto, dest);
            job.locomotionUrgency = LocomotionUrgency.Jog;
            bool started;
            if (playerForced)
            {
                started = pawn.jobs.TryTakeOrderedJob(job, JobTag.DraftedOrder);
            }
            else
            {
                job.playerForced = false;
                pawn.jobs.StartJob(job, JobCondition.InterruptForced);
                started = pawn.CurJob == job;
            }

            return new
            {
                pawnId = pawn.thingIDNumber,
                started,
                drafted = pawn.Drafted,
                playerForced,
                from = new { x = pawn.Position.x, z = pawn.Position.z },
                dest = new { x = dest.x, z = dest.z }
            };
        }, PawnId, Int("x", "Destination x.", true), Int("z", "Destination z.", true),
           Bool("draft", "Draft first (default true)."), Bool("playerForced", "Ordered job (default true); false starts it as a normal job."), MapIndex);

        registry.Register("pawn.job", "Starts any JobDef on a pawn with up to three targets. Targets are thing ids (targetA) or cells (targetACell: {x,z}).", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            JobDef def = ctx.RequireDef<JobDef>("jobDef");
            Job job = JobMaker.MakeJob(def, Target(ctx, map, "targetA"), Target(ctx, map, "targetB"), Target(ctx, map, "targetC"));
            if (ctx.GetInt("count") is int count) job.count = count;
            bool forced = ctx.GetBool("playerForced", true);
            job.playerForced = forced;
            bool started = forced
                ? pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc)
                : StartNow(pawn, job);
            return new { pawnId = pawn.thingIDNumber, started, curJob = pawn.CurJobDef?.defName, report = SafeReport(pawn) };
        }, PawnId, Str("jobDef", "JobDef defName.", true),
           Any("targetA", "Thing id, or {x,z} cell."), Any("targetB", "Thing id, or {x,z} cell."), Any("targetC", "Thing id, or {x,z} cell."),
           Int("count", "job.count."), Bool("playerForced", "Take it as an ordered job (default true)."), MapIndex);

        registry.Register("pawn.jobs", "A pawn's current job, its driver toil/report, and the queued jobs.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            return new
            {
                pawnId = pawn.thingIDNumber,
                curJob = JobInfo(pawn.CurJob),
                report = SafeReport(pawn),
                queue = pawn.jobs?.jobQueue?.Select(q => JobInfo(q.job)).ToList(),
                mentalState = pawn.MentalStateDef?.defName
            };
        }, PawnId, MapIndex);

        registry.Register("pawn.stopJobs", "Ends the pawn's current job and clears its queue.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            pawn.jobs?.ClearQueuedJobs();
            pawn.jobs?.EndCurrentJob(JobCondition.InterruptForced);
            return new { pawnId = pawn.thingIDNumber, curJob = pawn.CurJobDef?.defName };
        }, PawnId, MapIndex);

        registry.Register("pawn.setWork", "Gives a pawn exactly the comma-separated workTypes (priority 1, all others off unless exclusive=false) and reports any its backstory disables.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            if (pawn.workSettings == null) throw new BridgeCommandException("NO_WORK", "Pawn has no work settings.");
            if (!pawn.workSettings.EverWork) pawn.workSettings.EnableAndInitialize();
            var wanted = ctx.GetStringList("workTypes")
                .Select(n => DefDatabase<WorkTypeDef>.GetNamedSilentFail(n)
                    ?? throw new BridgeCommandException("UNKNOWN_WORKTYPE", $"WorkTypeDef '{n}' not found."))
                .ToList();
            int priority = ctx.GetInt("priority", 1)!.Value;
            if (ctx.GetBool("exclusive", true))
                foreach (WorkTypeDef w in DefDatabase<WorkTypeDef>.AllDefs)
                    if (!pawn.WorkTypeIsDisabled(w) && !wanted.Contains(w)) pawn.workSettings.SetPriority(w, 0);
            var disabled = new List<string>();
            foreach (WorkTypeDef w in wanted)
            {
                if (pawn.WorkTypeIsDisabled(w)) { disabled.Add(w.defName); continue; }
                pawn.workSettings.SetPriority(w, priority);
            }
            return new { pawnId = pawn.thingIDNumber, disabled, ok = disabled.Count == 0 };
        }, PawnId, Any("workTypes", "Comma-separated string or array of WorkTypeDef names.", true),
           Bool("exclusive", "Turn every other work type off (default true)."), Int("priority", "Priority 1-4 (default 1)."), MapIndex);

        registry.Register("pawn.setArea", "Creates/updates an Area_Allowed from rects [{x1,z1,x2,z2}] and assigns it to a pawn (or clears when rects is empty).", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            if (pawn.playerSettings == null)
                throw new BridgeCommandException("NO_PLAYER_SETTINGS", $"Pawn #{pawn.thingIDNumber} has no playerSettings.");

            if (!ctx.TryGetProperty("rects", out var rectsEl) || rectsEl.ValueKind != JsonValueKind.Array || rectsEl.GetArrayLength() == 0)
            {
                pawn.playerSettings.AreaRestrictionInPawnCurrentMap = null;
                return new { pawnId = pawn.thingIDNumber, areaLabel = (string?)null, cellCount = 0 };
            }

            string label = ctx.GetString("label", $"TestArea_{pawn.thingIDNumber}")!;
            Area_Allowed? area = map.areaManager.AllAreas.OfType<Area_Allowed>().FirstOrDefault(a => a.Label == label);
            if (area == null)
            {
                if (!map.areaManager.TryMakeNewAllowed(out area))
                    throw new BridgeCommandException("AREA_CREATE_FAILED", "Could not create a new Area_Allowed on map.");
                area.SetLabel(label);
            }
            else
            {
                foreach (IntVec3 c in area.ActiveCells.ToList())
                    area[c] = false;
            }

            int added = 0;
            foreach (var r in rectsEl.EnumerateArray())
            {
                int x1 = r.GetProperty("x1").GetInt32();
                int z1 = r.GetProperty("z1").GetInt32();
                int x2 = r.GetProperty("x2").GetInt32();
                int z2 = r.GetProperty("z2").GetInt32();
                for (int x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++)
                {
                    for (int z = Math.Min(z1, z2); z <= Math.Max(z1, z2); z++)
                    {
                        var c = new IntVec3(x, 0, z);
                        if (c.InBounds(map) && !area[c])
                        {
                            area[c] = true;
                            added++;
                        }
                    }
                }
            }

            pawn.playerSettings.AreaRestrictionInPawnCurrentMap = area;
            return new { pawnId = pawn.thingIDNumber, areaLabel = area.Label, cellCount = added };
        }, PawnId, Arr("rects", "[{x1,z1,x2,z2}]; empty or absent clears the restriction."), Str("label", "Area label (default TestArea_<pawnId>)."), MapIndex);

        registry.Register("pawn.setNeed", "Sets a need's level (0-1 of max) on a pawn, e.g. Food, Rest, Joy, Mood.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            NeedDef def = ctx.RequireDef<NeedDef>("need");
            Need need = pawn.needs?.TryGetNeed(def) ?? throw new BridgeCommandException("NO_NEED", $"Pawn has no need {def.defName}.");
            float level = Mathf.Clamp01(ctx.GetFloat("level") ?? throw new BridgeCommandException("MISSING_PARAM", "level required"));
            need.CurLevelPercentage = level;
            return new { pawnId = pawn.thingIDNumber, need = def.defName, curLevel = need.CurLevel, curLevelPercentage = need.CurLevelPercentage };
        }, PawnId, Str("need", "NeedDef defName.", true), Num("level", "Fraction of max (0-1).", true), MapIndex);

        registry.Register("pawn.setSkill", "Sets a skill level (0-20) and optional passion.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            SkillDef def = ctx.RequireDef<SkillDef>("skill");
            SkillRecord rec = pawn.skills?.GetSkill(def) ?? throw new BridgeCommandException("NO_SKILLS", "Pawn has no skills.");
            rec.Level = Mathf.Clamp(ctx.RequireInt("level"), 0, 20);
            if (ctx.GetString("passion") is { } passion && Enum.TryParse(passion, true, out Passion pv)) rec.passion = pv;
            return new { pawnId = pawn.thingIDNumber, skill = def.defName, level = rec.Level, passion = rec.passion.ToString() };
        }, PawnId, Str("skill", "SkillDef defName.", true), Int("level", "0-20.", true), Str("passion", "None, Minor or Major."), MapIndex);

        registry.Register("pawn.addHediff", "Adds a hediff to a pawn (optionally on a body part by defName or label) with a severity.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            HediffDef def = ctx.RequireDef<HediffDef>("hediff");
            BodyPartRecord? part = null;
            if (ctx.GetString("part") is { Length: > 0 } partName)
            {
                part = pawn.RaceProps.body.AllParts.FirstOrDefault(p =>
                           string.Equals(p.def.defName, partName, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(p.Label, partName, StringComparison.OrdinalIgnoreCase))
                       ?? throw new BridgeCommandException("UNKNOWN_PART", $"Body part '{partName}' not found on {pawn.LabelShort}.");
            }
            Hediff h = HediffMaker.MakeHediff(def, pawn, part);
            if (ctx.GetFloat("severity") is float sev) h.Severity = sev;
            pawn.health.AddHediff(h, part);
            return new { pawnId = pawn.thingIDNumber, hediff = def.defName, severity = h.Severity, part = part?.Label, dead = pawn.Dead, downed = pawn.Downed };
        }, PawnId, Str("hediff", "HediffDef defName.", true), Str("part", "Body part defName or label."), Num("severity", "Initial severity."), MapIndex);

        registry.Register("pawn.removeHediff", "Removes all hediffs of a def from a pawn.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            HediffDef def = ctx.RequireDef<HediffDef>("hediff");
            var list = pawn.health.hediffSet.hediffs.Where(h => h.def == def).ToList();
            foreach (var h in list) pawn.health.RemoveHediff(h);
            return new { pawnId = pawn.thingIDNumber, removed = list.Count };
        }, PawnId, Str("hediff", "HediffDef defName.", true), MapIndex);

        registry.Register("pawn.heal", "Removes injuries and bad hediffs (or every hediff with all=true), restoring the pawn.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            bool all = ctx.GetBool("all", false);
            var list = pawn.health.hediffSet.hediffs.Where(h => all || h is Hediff_Injury || h is Hediff_MissingPart || h.def.isBad).ToList();
            foreach (var h in list) pawn.health.RemoveHediff(h);
            return new { pawnId = pawn.thingIDNumber, removed = list.Count, downed = pawn.Downed };
        }, PawnId, Bool("all", "Remove every hediff, not just injuries and bad ones."), MapIndex);

        registry.Register("pawn.teleport", "Moves a pawn instantly to cell (x, z), ending its current job.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            IntVec3 dest = ctx.RequireCellIn(map);
            pawn.jobs?.StopAll();
            pawn.pather?.StopDead();
            pawn.Position = dest;
            pawn.Notify_Teleported();
            return new { pawnId = pawn.thingIDNumber, position = RimWorldCommandContextExtensions.Cell(pawn.Position) };
        }, PawnId, Int("x", "Destination x.", true), Int("z", "Destination z.", true), MapIndex);

        registry.Register("pawn.mentalState", "Starts a mental state (state=MentalStateDef) or ends the current one (state omitted / \"none\").", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            string? state = ctx.GetString("state");
            bool started = false;
            if (string.IsNullOrWhiteSpace(state) || state.Equals("none", StringComparison.OrdinalIgnoreCase))
                pawn.MentalState?.RecoverFromState();
            else
                started = pawn.mindState.mentalStateHandler.TryStartMentalState(
                    DefDatabase<MentalStateDef>.GetNamedSilentFail(state) ?? throw new BridgeCommandException("UNKNOWN_DEF", $"MentalStateDef '{state}' not found."),
                    forced: true);
            return new { pawnId = pawn.thingIDNumber, started, mentalState = pawn.MentalStateDef?.defName };
        }, PawnId, Str("state", "MentalStateDef defName; omit or 'none' to end."), MapIndex);

        registry.Register("pawn.kill", "Kills a pawn outright.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn p = ctx.RequirePawn(map);
            p.Kill(null);
            return new { dead = p.Dead };
        }, PawnId, MapIndex);

        registry.Register("pawn.ingest", "Feeds a pawn a freshly made thingDef (count units) via Thing.Ingested and reports nutrition and hediffs.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            ThingDef foodDef = ctx.RequireDef<ThingDef>("thingDef");
            if (!foodDef.IsIngestible) throw new BridgeCommandException("NOT_INGESTIBLE", $"{foodDef.defName} is not ingestible.");
            var foodNeed = pawn.needs?.food;
            if (foodNeed != null && ctx.GetFloat("maxFoodBefore") is float cap && foodNeed.CurLevel > cap)
                foodNeed.CurLevel = cap;
            float before = foodNeed?.CurLevel ?? 0f;
            Thing food = ctx.MakeFood(foodDef);
            float ingested = food.Ingested(pawn, foodNeed?.NutritionWanted ?? 0.5f);
            if (foodNeed != null) foodNeed.CurLevel = Mathf.Min(foodNeed.MaxLevel, foodNeed.CurLevel + ingested);
            if (!food.Destroyed) food.Destroy(DestroyMode.Vanish);
            float after = foodNeed?.CurLevel ?? 0f;
            return new
            {
                pawnId = pawn.thingIDNumber,
                thingDef = foodDef.defName,
                ingestedNutrition = ingested,
                nutritionBefore = before,
                nutritionAfter = after,
                nutritionGained = after - before,
                hediffs = pawn.health?.hediffSet?.hediffs.Select(h => new { defName = h.def.defName, severity = h.Severity }).ToList()
            };
        }, PawnId, Str("thingDef", "Ingestible ThingDef.", true), Int("count", "Units (default 1)."),
           Str("ingredients", "Comma-separated ThingDefs the food was made from (meals with CompIngredients)."),
           Num("maxFoodBefore", "Lower the pawn's food need to at most this level (0-1) first, so it has room to eat."), MapIndex);

        registry.Register("pawn.workDiag", "For each free colonist (or pawnId), walks its work givers in priority order and counts candidate targets through vanilla's filters (forbidden, HasJob, reachable). Explains why a pawn idles.", ctx =>
        {
            Map map = ctx.RequireMap();
            int? pawnId = ctx.GetInt("pawnId");
            int maxTargets = ctx.GetInt("maxTargets", 400)!.Value;
            var pawns = map.mapPawns.FreeColonistsSpawned.Where(p => pawnId == null || p.thingIDNumber == pawnId).ToList();
            var result = new List<object>();
            foreach (Pawn pawn in pawns)
            {
                var givers = new List<object>();
                foreach (WorkGiver giver in pawn.workSettings.WorkGiversInOrderNormal)
                {
                    bool skip;
                    try { skip = giver.ShouldSkip(pawn); } catch (Exception e) { givers.Add(new { giver = giver.def.defName, error = "ShouldSkip: " + e.Message }); continue; }
                    if (skip) continue;
                    if (giver is not WorkGiver_Scanner scanner)
                    {
                        Job? nonScan = null;
                        try { nonScan = giver.NonScanJob(pawn); } catch { }
                        if (nonScan != null) givers.Add(new { giver = giver.def.defName, nonScanJob = nonScan.def.defName });
                        continue;
                    }

                    int things = 0, notForbidden = 0, hasJob = 0, reachable = 0, cells = 0, cellJobs = 0;
                    string? error = null;
                    try
                    {
                        IEnumerable<Thing> pool = scanner.PotentialWorkThingsGlobal(pawn)
                            ?? (scanner.PotentialWorkThingRequest.group != ThingRequestGroup.Undefined || scanner.PotentialWorkThingRequest.singleDef != null
                                ? map.listerThings.ThingsMatching(scanner.PotentialWorkThingRequest) : Enumerable.Empty<Thing>());
                        foreach (Thing t in pool.Take(maxTargets))
                        {
                            things++;
                            if (t.IsForbidden(pawn)) continue;
                            notForbidden++;
                            if (!scanner.HasJobOnThing(pawn, t)) continue;
                            hasJob++;
                            if (scanner.AllowUnreachable || pawn.CanReach(t, scanner.PathEndMode, scanner.MaxPathDanger(pawn))) reachable++;
                        }
                        IEnumerable<IntVec3>? cellPool = scanner.PotentialWorkCellsGlobal(pawn);
                        if (cellPool != null)
                            foreach (IntVec3 c in cellPool.Take(maxTargets))
                            {
                                cells++;
                                if (!c.IsForbidden(pawn) && scanner.HasJobOnCell(pawn, c)
                                    && pawn.CanReach(c, scanner.PathEndMode, scanner.MaxPathDanger(pawn))) cellJobs++;
                            }
                    }
                    catch (Exception e) { error = e.GetType().Name + ": " + e.Message; }
                    if (things > 0 || cells > 0 || error != null)
                        givers.Add(new { giver = giver.def.defName, workType = giver.def.workType?.defName, things, notForbidden, hasJob, reachable, cells, cellJobs, error });
                }
                result.Add(new
                {
                    pawnId = pawn.thingIDNumber,
                    name = pawn.LabelShort,
                    curJob = pawn.CurJobDef?.defName,
                    timetable = pawn.timetable?.CurrentAssignment?.defName,
                    joy = pawn.needs?.joy?.CurLevel,
                    rest = pawn.needs?.rest?.CurLevel,
                    food = pawn.needs?.food?.CurLevel,
                    allowedArea = pawn.playerSettings?.AreaRestrictionInPawnCurrentMap?.Label,
                    mentalState = pawn.MentalStateDef?.defName,
                    givers
                });
            }
            return new { hour = GenLocalDate.HourOfDay(map), pawns = result };
        }, Int("pawnId", "Only this colonist (default: all free colonists)."), Int("maxTargets", "Targets examined per work giver (default 400)."), MapIndex);

        registry.Register("pawn.wanderDiag", "For a pawn, finds its colony wander root and counts which of vanilla's wander-cell checks reject cells within the wander radius, then samples wander destinations. Explains odd idle wandering.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            float radius = ctx.GetFloat("radius", 7f)!.Value;
            IntVec3 root = WanderUtility.GetColonyWanderRoot(pawn);
            var canWander = typeof(RCellFinder).GetMethod("CanWanderToCell", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?? throw new BridgeCommandException("UNSUPPORTED", "RCellFinder.CanWanderToCell was not found in this RimWorld version.");
            Danger maxDanger = PawnUtility.ResolveMaxDanger(pawn, Danger.None);

            var reasons = new Dictionary<string, int>();
            void Count(string r) => reasons[r] = reasons.GetValueOrDefault(r) + 1;
            int inRadius = 0, accepted = 0;
            if (root.IsValid)
            {
                foreach (IntVec3 c in GenRadial.RadialCellsAround(root, radius, true))
                {
                    if (!c.InBounds(map)) continue;
                    inRadius++;
                    bool ok = (bool)canWander.Invoke(null, new object?[] { c, pawn, root, null, 0, maxDanger, false, false, false, false })!;
                    if (ok) { accepted++; continue; }
                    if (!c.Standable(map)) { Count("notStandable"); continue; }
                    if (c.IsForbidden(pawn)) { Count("forbidden"); continue; }
                    if (!pawn.CanReach(c, PathEndMode.OnCell, maxDanger)) { Count("unreachableAtMaxDanger"); continue; }
                    if ((Pawn_PathFollower.GetPawnCellBaseCostOverride(pawn, c) ?? map.pathing.For(pawn).pathGrid.Cost(c)) > 20) { Count("pathCost>20"); continue; }
                    if ((int)c.GetDangerFor(pawn, map) > 1) { Count("danger"); continue; }
                    if (c.GetTerrain(map).avoidWander) { Count("terrainAvoidWander"); continue; }
                    if (c.GetDoor(map) != null) { Count("door"); continue; }
                    if (!map.pawnDestinationReservationManager.CanReserve(c, pawn)) { Count("reserved"); continue; }
                    Count("other");
                }
            }

            int invalid = 0, self = 0;
            double distSum = 0; int n = 0;
            for (int i = 0; i < 40 && root.IsValid; i++)
            {
                IntVec3 d = RCellFinder.RandomWanderDestFor(pawn, root, radius, (Pawn _, IntVec3 _, IntVec3 _) => true, maxDanger);
                if (!d.IsValid) { invalid++; continue; }
                if (d == pawn.Position) self++;
                distSum += d.DistanceTo(pawn.Position); n++;
            }

            var regionDanger = new Dictionary<string, int>();
            if (root.IsValid && root.GetRegion(map) is Region rootRegion)
                RegionTraverser.BreadthFirstTraverse(rootRegion, (Region _, Region r) => r.extentsClose.ClosestDistSquaredTo(root) <= radius * radius * 4,
                    r => { string k = r.DangerFor(pawn).ToString(); regionDanger[k] = regionDanger.GetValueOrDefault(k) + 1; return false; }, 40);

            return new
            {
                pawn = pawn.LabelShort,
                pos = new { pawn.Position.x, pawn.Position.z },
                root = root.IsValid ? new { root.x, root.z } : null,
                rootDistance = root.IsValid ? root.DistanceTo(pawn.Position) : -1f,
                maxDanger = maxDanger.ToString(),
                inRadius,
                accepted,
                rejected = reasons,
                regionDangerNearRoot = regionDanger,
                samples = new { invalid, self, avgDistanceFromPawn = n > 0 ? distSum / n : 0 },
                pawnRoomCells = pawn.GetRoom()?.CellCount,
                pawnRoomTempC = pawn.GetRoom()?.Temperature
            };
        }, PawnId, Num("radius", "Wander radius (default 7)."), MapIndex);
    }

    private static bool StartNow(Pawn pawn, Job job)
    {
        pawn.jobs.StartJob(job, JobCondition.InterruptForced);
        return pawn.CurJob == job;
    }

    private static string? SafeReport(Pawn pawn)
    {
        try { return pawn.jobs?.curDriver?.GetReport(); } catch { return null; }
    }

    private static object? JobInfo(Job? job) => job == null ? null : new
    {
        def = job.def.defName,
        targetA = TargetInfo(job.targetA),
        targetB = TargetInfo(job.targetB),
        targetC = TargetInfo(job.targetC),
        count = job.count,
        playerForced = job.playerForced
    };

    private static object? TargetInfo(LocalTargetInfo t)
    {
        if (!t.IsValid) return null;
        if (t.HasThing) return new { thingId = t.Thing.thingIDNumber, def = t.Thing.def.defName, x = t.Cell.x, z = t.Cell.z };
        return new { x = t.Cell.x, z = t.Cell.z };
    }

    private static LocalTargetInfo Target(CommandContext ctx, Map map, string name)
    {
        if (ctx.TryGetProperty(name, out var el) && el.ValueKind != JsonValueKind.Null)
        {
            if (el.ValueKind == JsonValueKind.Number)
                return RimWorldCommandContextExtensions.FindThingById(map, el.GetInt32())
                       ?? throw new BridgeCommandException("THING_NOT_FOUND", $"{name}: thing #{el.GetInt32()} not found.");
            if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("x", out var x) && el.TryGetProperty("z", out var z))
                return new IntVec3(x.GetInt32(), 0, z.GetInt32());
            throw new BridgeCommandException("INVALID_PARAM", $"{name} must be a thing id or {{x,z}}.");
        }
        if (ctx.TryGetProperty(name + "Cell", out var cell) && cell.ValueKind == JsonValueKind.Object)
            return new IntVec3(cell.GetProperty("x").GetInt32(), 0, cell.GetProperty("z").GetInt32());
        return LocalTargetInfo.Invalid;
    }

    internal static object Describe(Pawn p, bool detailed, HashSet<string>? sections = null)
    {
        bool Want(string name) => sections == null || sections.Contains(name);

        if (!detailed && sections == null)
        {
            return new
            {
                pawnId = p.thingIDNumber,
                name = p.LabelShort,
                kind = p.kindDef?.defName,
                faction = p.Faction?.def?.defName,
                position = p.Spawned ? RimWorldCommandContextExtensions.Cell(p.Position) : null,
                drafted = p.Drafted ? true : (bool?)null,
                downed = p.Downed ? true : (bool?)null,
                dead = p.Dead ? true : (bool?)null,
                mentalState = p.MentalStateDef?.defName,
                curJob = p.CurJobDef?.defName,
                summaryHealth = p.health?.summaryHealth?.SummaryHealthPercent
            };
        }

        var hediffs = Want("hediffs") ? p.health?.hediffSet?.hediffs.Select(h => new { def = h.def.defName, label = h.LabelCap.ToString(), severity = h.Severity, part = h.Part?.Label, bad = h.def.isBad }).ToList() : null;
        var equipment = Want("equipment") ? p.equipment?.AllEquipmentListForReading.Select(e => new { thingId = e.thingIDNumber, def = e.def.defName }).ToList() : null;
        var apparel = Want("equipment") ? p.apparel?.WornApparel.Select(a => new { thingId = a.thingIDNumber, def = a.def.defName }).ToList() : null;
        var inventory = Want("equipment") ? p.inventory?.innerContainer.Select(t => new { thingId = t.thingIDNumber, def = t.def.defName, count = t.stackCount }).ToList() : null;

        return new
        {
            pawnId = p.thingIDNumber,
            name = p.LabelShort,
            kind = p.kindDef?.defName,
            race = p.def.defName,
            faction = p.Faction?.def?.defName,
            isColonist = p.IsColonist,
            position = p.Spawned ? RimWorldCommandContextExtensions.Cell(p.Position) : null,
            drafted = p.Drafted,
            downed = p.Downed,
            dead = p.Dead,
            mentalState = p.MentalStateDef?.defName,
            curJob = Want("job") ? JobInfo(p.CurJob) : null,
            jobReport = Want("job") ? SafeReport(p) : null,
            needs = Want("needs") ? p.needs?.AllNeeds.Select(n => new { def = n.def.defName, level = Math.Round(n.CurLevel, 3), percentage = Math.Round(n.CurLevelPercentage, 3) }).ToList() : null,
            mood = Want("needs") ? p.needs?.mood?.CurLevelPercentage : null,
            hediffs = hediffs is { Count: > 0 } ? hediffs : null,
            summaryHealth = p.health?.summaryHealth?.SummaryHealthPercent,
            capacities = Want("capacities") && p.health?.capacities != null ? DefDatabase<PawnCapacityDef>.AllDefsListForReading
                .Where(c => p.RaceProps.IsFlesh ? c.showOnHumanlikes || c.showOnAnimals : c.showOnMechanoids)
                .ToDictionary(c => c.defName, c => p.health.capacities.GetLevel(c)) : null,
            skills = Want("skills") ? p.skills?.skills.Select(s => new { def = s.def.defName, level = s.Level, passion = s.passion.ToString(), disabled = s.TotallyDisabled ? true : (bool?)null }).ToList() : null,
            traits = Want("traits") ? p.story?.traits?.allTraits.Select(t => t.Label).ToList() : null,
            work = Want("work") && p.workSettings != null && p.workSettings.EverWork
                ? DefDatabase<WorkTypeDef>.AllDefsListForReading.Where(w => !p.WorkTypeIsDisabled(w)).ToDictionary(w => w.defName, w => p.workSettings.GetPriority(w))
                : null,
            equipment = equipment is { Count: > 0 } ? equipment : null,
            apparel = apparel is { Count: > 0 } ? apparel : null,
            inventory = inventory is { Count: > 0 } ? inventory : null,
            carried = Want("equipment") && p.carryTracker?.CarriedThing is Thing c ? new { thingId = c.thingIDNumber, def = c.def.defName, count = c.stackCount } : null
        };
    }
}
