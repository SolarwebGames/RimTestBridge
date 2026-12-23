using System;
using System.Collections.Generic;
using UnityEngine;

namespace SolarWeb.RimTestBridge.Core;

public sealed class LogCaptureBuffer
{
    private readonly object gate = new();
    private readonly Queue<CapturedLogEntry> entries = new();
    private readonly int capacity;
    private long nextSeq;
    private bool subscribed;
    private bool startupComplete;
    private readonly List<CapturedLogEntry> startupProblems = new();
    private const int MaxStartupProblems = 10_000;

    /// <summary>
    /// Called once the game has finished loading (main menu up, no long event). Entries recorded
    /// before then are tagged <c>startup</c>, and their warnings and errors are kept for audit.load
    /// even after the ring buffer rolls over.
    /// </summary>
    public void MarkStartupComplete()
    {
        lock (gate) startupComplete = true;
    }

    public bool StartupComplete
    {
        get { lock (gate) return startupComplete; }
    }

    /// <summary>Warnings and errors logged while the game was loading.</summary>
    public List<CapturedLogEntry> StartupProblems
    {
        get { lock (gate) return new List<CapturedLogEntry>(startupProblems); }
    }

    public LogCaptureBuffer(int capacity = 2000)
    {
        this.capacity = capacity;
    }

    /// <summary>
    /// When set, every Error/Exception is also appended here with its stack trace as it happens, so
    /// errors survive a crash and the ring buffer rolling over, and can be read outside a test.
    /// </summary>
    public string? ErrorLogPath { get; private set; }

    public void SetErrorLogPath(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            // Keep the previous session's log: a new session (the next test launching the game) used
            // to overwrite the errors of the one that just failed.
            if (System.IO.File.Exists(path))
                System.IO.File.Copy(path, System.IO.Path.ChangeExtension(path, ".previous.log"), overwrite: true);
            System.IO.File.WriteAllText(path, $"RimTestBridge error log, session started {DateTimeOffset.Now:o}\n\n");
            lock (gate)
            {
                ErrorLogPath = path;
                // Errors captured before the file existed (def loading runs before the bridge starts).
                foreach (var e in entries)
                    if (e.Level == "Error") AppendToErrorFile(e);
            }
        }
        catch (Exception) { ErrorLogPath = null; }
    }

    private void AppendToErrorFile(CapturedLogEntry entry)
    {
        if (ErrorLogPath == null) return;
        try
        {
            System.IO.File.AppendAllText(ErrorLogPath,
                $"[{entry.Timestamp:o}] #{entry.Seq} {entry.Message}\n{(entry.StackTrace != null ? entry.StackTrace + "\n" : "")}\n");
        }
        catch (Exception) { }
    }

    /// <summary>Raised after every recorded entry (any thread, outside the lock). Feeds the <c>logs</c> topic.</summary>
    public event Action<CapturedLogEntry>? EntryRecorded;

    public long LatestSeq
    {
        get
        {
            lock (gate) return nextSeq;
        }
    }

    public void Subscribe()
    {
        lock (gate)
        {
            if (subscribed) return;
            Application.logMessageReceivedThreaded += OnLogMessage;
            subscribed = true;
        }
    }

    public void Unsubscribe()
    {
        lock (gate)
        {
            if (!subscribed) return;
            Application.logMessageReceivedThreaded -= OnLogMessage;
            subscribed = false;
        }
    }

    private void OnLogMessage(string condition, string stackTrace, LogType type)
    {
        string level = type switch
        {
            LogType.Error or LogType.Exception or LogType.Assert => "Error",
            LogType.Warning => "Warning",
            _ => "Message"
        };

        Record(level, condition ?? "", string.IsNullOrWhiteSpace(stackTrace) ? null : stackTrace);
    }

    public void Record(string level, string message, string? stackTrace = null)
    {
        CapturedLogEntry entry;
        lock (gate)
        {
            nextSeq++;
            entry = new CapturedLogEntry
            {
                Seq = nextSeq,
                Timestamp = DateTimeOffset.UtcNow,
                Level = level,
                Message = message,
                StackTrace = stackTrace,
                Phase = startupComplete ? "play" : "startup"
            };
            entries.Enqueue(entry);
            if (!startupComplete && level != "Message" && startupProblems.Count < MaxStartupProblems)
                startupProblems.Add(entry);

            while (entries.Count > capacity)
            {
                entries.Dequeue();
            }

            if (level == "Error") AppendToErrorFile(entry);
        }

        try { EntryRecorded?.Invoke(entry); } catch { }
    }

    public List<CapturedLogEntry> GetSince(long afterSeq, string? levelFilter = null, int? limit = null)
    {
        lock (gate)
        {
            var result = new List<CapturedLogEntry>();
            foreach (var entry in entries)
            {
                if (entry.Seq <= afterSeq) continue;
                if (!string.IsNullOrEmpty(levelFilter) && !string.Equals(entry.Level, levelFilter, StringComparison.OrdinalIgnoreCase))
                    continue;
                result.Add(entry);
                if (limit.HasValue && result.Count >= limit.Value) break;
            }
            return result;
        }
    }

    public (int total, int messages, int warnings, int errors, long latestSeq) GetCounts(long afterSeq = 0)
    {
        lock (gate)
        {
            int total = 0, messages = 0, warnings = 0, errors = 0;
            foreach (var entry in entries)
            {
                if (entry.Seq <= afterSeq) continue;
                total++;
                switch (entry.Level)
                {
                    case "Error": errors++; break;
                    case "Warning": warnings++; break;
                    default: messages++; break;
                }
            }
            return (total, messages, warnings, errors, nextSeq);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            entries.Clear();
        }
    }
}
