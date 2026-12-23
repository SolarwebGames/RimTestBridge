using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Reads LongEventHandler's private state, so a game stuck with AnyEventNowOrWaiting can say what it
/// is waiting on without the reflect.* commands being enabled.
/// </summary>
internal static class LongEventDiagnostics
{
    private static readonly Type Handler = typeof(LongEventHandler);

    private static object? Field(string name) => AccessTools.Field(Handler, name)?.GetValue(null);

    private static string? Describe(Delegate? d) =>
        d == null ? null : $"{d.Method.DeclaringType?.FullName}.{d.Method.Name}";

    private static object? Event(object? e)
    {
        if (e == null) return null;
        var t = Traverse.Create(e);
        var enumerator = t.Field("eventActionEnumerator").GetValue<IEnumerator>();
        return new
        {
            eventText = t.Field("eventText").GetValue<string>(),
            eventTextKey = t.Field("eventTextKey").GetValue<string>(),
            action = Describe(t.Field("eventAction").GetValue<Action>()),
            enumerator = enumerator?.GetType().FullName,
            callback = Describe(t.Field("callback").GetValue<Action>()),
            levelToLoad = t.Field("levelToLoad").GetValue<string>(),
            doAsynchronously = t.Field("doAsynchronously").GetValue<bool>(),
            alreadyDisplayed = t.Field("alreadyDisplayed").GetValue<bool>(),
        };
    }

    public static object Snapshot()
    {
        var queue = Field("eventQueue") as IEnumerable;
        var finished = Field("toExecuteWhenFinished") as List<Action>;
        var thread = Field("eventThread") as Thread;
        var levelLoad = Field("levelLoadOp");
        return new
        {
            anyEventNowOrWaiting = LongEventHandler.AnyEventNowOrWaiting,
            programState = Current.ProgramState.ToString(),
            current = Event(Field("currentEvent")),
            queued = queue?.Cast<object>().Select(Event).ToList(),
            eventThread = thread == null ? null : new { alive = thread.IsAlive, state = thread.ThreadState.ToString(), name = thread.Name },
            levelLoadPending = levelLoad != null,
            toExecuteWhenFinished = finished?.Select(Describe).ToList(),
            executingToExecuteWhenFinished = Field("executingToExecuteWhenFinished") as bool?,
        };
    }
}
