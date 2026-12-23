using SolarWeb.RimTestBridge.Core;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary><c>record.*</c>: capture a session's commands for <c>rimbridge replay</c>.</summary>
internal static class RecordCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("record.start", "Starts recording every command any client runs (with params and results) to a JSONL file, for rimbridge replay. includeReads=false skips read-only queries.", ctx =>
        {
            // A replay must start from the same state, so by default the game is snapshotted first and the
            // snapshot is named in the recording's header (rimbridge replay restores it).
            string? snapshot = null;
            if (ctx.GetBool("snapshot", true) && Verse.Current.ProgramState == Verse.ProgramState.Playing)
            {
                snapshot = "recording_" + System.DateTime.Now.ToString("yyyyMMdd_HHmmss");
                System.IO.Directory.CreateDirectory(GameStateCommands.SnapshotFolder);
                GameStateCommands.SaveTo(System.IO.Path.Combine(GameStateCommands.SnapshotFolder, snapshot + ".rws"));
            }
            string path = BridgeRecorder.Start(ctx.GetString("path"), ctx.GetBool("includeReads", true), snapshot);
            return new { recording = true, path, snapshot };
        }, Str("path", "File to write (default SaveData/RimTestBridge/Recordings/session_<time>.jsonl)."), Bool("includeReads", "Record read-only queries too (default true)."),
           Bool("snapshot", "Snapshot the game first so a replay can start from the same state (default true)."));

        registry.Register("record.stop", "Stops recording and returns the file and how many commands it holds.", _ =>
        {
            var (path, count) = BridgeRecorder.Stop();
            return new { recording = false, path, count };
        });

        registry.Register("record.status", "Whether a recording is running, its file and command count.", _ =>
            new { recording = BridgeRecorder.IsRecording, path = BridgeRecorder.Path, count = BridgeRecorder.Count });
    }
}
