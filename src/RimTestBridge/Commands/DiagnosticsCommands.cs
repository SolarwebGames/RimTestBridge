using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using SolarWeb.RimTestBridge.Core;
using Verse;
using Verse.AI;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary><c>pawn.thinkTrace</c>: why a pawn picks its job.</summary>
internal static class DiagnosticsCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("pawn.thinkTrace", "Runs a pawn's think trees once, as the job tracker does when choosing its next job, and returns every node tried: class, subtree, priority, and the job it issued (or none). The job is not started. The first call patches every ThinkNode.TryIssueJobPackage override (takes a second or two); the patches stay installed but do nothing while not tracing.", ctx =>
        {
            Map map = ctx.RequireMap();
            Pawn pawn = ctx.RequirePawn(map);
            if (pawn.thinker == null) throw new BridgeCommandException("NO_THINKER", $"{pawn.LabelShort} has no thinker.");
            int maxDepth = ctx.GetInt("maxDepth", 40)!.Value;
            bool pruneEmpty = ctx.GetBool("pruneEmpty", true);

            ThinkTraceRecorder.EnsurePatched();
            object? constant = null;
            ThinkResult constantResult = ThinkResult.NoJob;
            if (ctx.GetBool("includeConstant", true) && pawn.thinker.ConstantThinkTree != null)
            {
                var (node, res) = ThinkTraceRecorder.Trace(pawn, () => pawn.thinker.ConstantThinkNodeRoot.TryIssueJobPackage(pawn, default));
                constantResult = res;
                constant = node?.ToJson(pawn, maxDepth, pruneEmpty);
            }
            var (mainNode, mainResult) = ThinkTraceRecorder.Trace(pawn, () => pawn.thinker.MainThinkNodeRoot.TryIssueJobPackage(pawn, default));
            ThinkResult chosen = constantResult.IsValid ? constantResult : mainResult;

            object? Describe(ThinkResult r) => r.Job == null ? null : new
            {
                job = r.Job.def.defName,
                targetA = DescribeTarget(r.Job.targetA),
                targetB = DescribeTarget(r.Job.targetB),
                sourceNode = r.SourceNode?.GetType().Name,
                tag = r.Tag?.ToString()
            };

            var result = new
            {
                pawnId = pawn.thingIDNumber,
                pawn = pawn.LabelShort,
                mainTree = pawn.thinker.MainThinkTree?.defName,
                constantTree = pawn.thinker.ConstantThinkTree?.defName,
                currentJob = pawn.CurJob == null ? null : new
                {
                    job = pawn.CurJobDef?.defName,
                    jobGiver = pawn.CurJob.jobGiver?.GetType().Name,
                    thinkTree = pawn.CurJob.jobGiverThinkTree?.defName,
                    targetA = DescribeTarget(pawn.CurJob.targetA)
                },
                wouldChoose = Describe(chosen),
                constant,
                main = mainNode?.ToJson(pawn, maxDepth, pruneEmpty),
                patchedOverrides = ThinkTraceRecorder.PatchedCount,
                patchFailures = ThinkTraceRecorder.FailedCount
            };
            DiscardJob(constantResult.Job, pawn);
            DiscardJob(mainResult.Job, pawn);
            return result;
        }, Int("pawnId", "The pawn.", true), Bool("includeConstant", "Also trace the constant think tree (default true)."),
           Int("maxDepth", "Deepest level to return (default 40)."), Bool("pruneEmpty", "Drop branches that issued no job and tried nothing below (default true)."), MapIndex);
    }

    private static string? DescribeTarget(LocalTargetInfo t)
    {
        if (!t.IsValid) return null;
        if (t.HasThing) return $"{t.Thing.def.defName}#{t.Thing.thingIDNumber}";
        return $"({t.Cell.x},{t.Cell.z})";
    }

    private static void DiscardJob(Job? job, Pawn pawn)
    {
        if (job == null || job == pawn.CurJob || (pawn.jobs?.jobQueue?.Contains(job) ?? false)) return;
        try { JobMaker.ReturnToPool(job); } catch { }
    }

    /// <summary>Records the think nodes visited while a pawn's think tree is evaluated.</summary>
    private static class ThinkTraceRecorder
    {
        public sealed class Node
        {
            public ThinkNode? Instance;
            public Node? AliasOf;
            public readonly List<Node> Children = new();
            public Job? Job;
            public string? Error;

            public object? ToJson(Pawn pawn, int maxDepth, bool pruneEmpty, int depth = 0, bool parentIsSorter = false)
            {
                var kids = depth >= maxDepth ? new List<object>() : Children
                    .Select(c => c.ToJson(pawn, maxDepth, pruneEmpty, depth + 1, Instance is ThinkNode_PrioritySorter))
                    .Where(c => c != null).Cast<object>().ToList();
                if (pruneEmpty && Job == null && Error == null && kids.Count == 0 && depth > 0) return null;
                float? priority = null;
                if (parentIsSorter && Instance != null)
                {
                    try { priority = Instance.GetPriority(pawn); } catch { }
                }
                return new
                {
                    node = Instance?.GetType().Name,
                    tree = (Instance as ThinkNode_Subtree) is { } st ? TreeDefField?.GetValue(st) is ThinkTreeDef d ? d.defName : null : null,
                    priority,
                    job = Job?.def.defName,
                    target = Job == null ? null : DescribeTarget(Job.targetA),
                    error = Error,
                    children = kids.Count > 0 ? kids : null,
                    childrenTruncated = depth >= maxDepth && Children.Count > 0 ? Children.Count : (int?)null
                };
            }
        }

        private static readonly FieldInfo? TreeDefField = AccessTools.Field(typeof(ThinkNode_Subtree), "treeDef");
        private static readonly Harmony harmony = new("com.solarweb.rimtestbridge.thinktrace");
        private static bool patched;
        private static Pawn? target;
        private static Stack<Node>? stack;
        private static Node? root;

        public static int PatchedCount { get; private set; }
        public static int FailedCount { get; private set; }

        public static void EnsurePatched()
        {
            if (patched) return;
            patched = true;
            var prefix = new HarmonyMethod(typeof(ThinkTraceRecorder), nameof(Prefix)) { priority = Priority.First };
            var finalizer = new HarmonyMethod(typeof(ThinkTraceRecorder), nameof(Finalizer)) { priority = Priority.Last };
            var argTypes = new[] { typeof(Pawn), typeof(JobIssueParams) };
            foreach (Type type in GenTypes.AllTypes)
            {
                if (!typeof(ThinkNode).IsAssignableFrom(type)) continue;
                MethodInfo? m;
                try { m = AccessTools.DeclaredMethod(type, nameof(ThinkNode.TryIssueJobPackage), argTypes); } catch { continue; }
                if (m == null || m.IsAbstract) continue;
                try { harmony.Patch(m, prefix: prefix, finalizer: finalizer); PatchedCount++; }
                catch { FailedCount++; }
            }
        }

        public static (Node? root, ThinkResult result) Trace(Pawn pawn, Func<ThinkResult> run)
        {
            target = pawn;
            stack = new Stack<Node>();
            root = null;
            try
            {
                var result = run();
                return (root, result);
            }
            finally
            {
                target = null;
                stack = null;
            }
        }

        private static void Prefix(ThinkNode __instance, object[] __args)
        {
            if (target == null || stack == null || __args.Length == 0 || __args[0] != target) return;
            // A subclass calling base.TryIssueJobPackage re-enters with the same instance: one node.
            if (stack.Count > 0 && stack.Peek().Instance == __instance)
            {
                stack.Push(new Node { Instance = __instance, AliasOf = stack.Peek() });
                return;
            }
            var node = new Node { Instance = __instance };
            if (stack.Count > 0) stack.Peek().Children.Add(node);
            else root ??= node;
            stack.Push(node);
        }

        private static void Finalizer(ThinkNode __instance, object[] __args, ThinkResult __result, Exception? __exception)
        {
            if (target == null || stack == null || stack.Count == 0 || __args.Length == 0 || __args[0] != target) return;
            var node = stack.Pop();
            if (node.AliasOf != null) return;
            node.Job = __result.Job;
            if (__exception != null) node.Error = __exception.GetType().Name + ": " + __exception.Message;
        }
    }
}
