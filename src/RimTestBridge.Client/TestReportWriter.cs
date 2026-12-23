using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>One test (or check) for a CI report.</summary>
public sealed record ReportCase(
    string Suite,
    string Name,
    string Outcome,
    double DurationMs = 0,
    string? Message = null,
    string? Details = null,
    string? Output = null,
    IReadOnlyList<string>? Attachments = null)
{
    public bool Failed => Outcome is "Failed" or "Error";
    public bool Skipped => Outcome is "Skipped" or "Ignored" or "Inconclusive";
}

/// <summary>
/// Writes JUnit XML (read by GitHub Actions, GitLab, Jenkins, Azure) and TRX (Visual Studio, Azure
/// DevOps) reports for in-game tests, load checks, save checks and the like.
/// </summary>
public static class TestReportWriter
{
    public static ReportCase FromInGame(InGameTestResult r) => new(
        r.Category ?? "InGame", r.Name, r.Outcome, r.DurationMs, r.Message,
        r.StackTrace ?? (r.Errors is { Count: > 0 } ? string.Join("\n", r.Errors) : null),
        r.Log is { Count: > 0 } ? string.Join("\n", r.Log) : null,
        r.Screenshot != null ? new[] { r.Screenshot } : null);

    public static void Write(string path, IEnumerable<ReportCase> cases, string reportName = "RimTestBridge")
    {
        var list = cases.ToList();
        if (path.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)) WriteTrx(path, list, reportName);
        else WriteJUnit(path, list, reportName);
    }

    public static void WriteJUnit(string path, IReadOnlyList<ReportCase> cases, string reportName = "RimTestBridge")
    {
        string S(double ms) => (ms / 1000.0).ToString("F3", CultureInfo.InvariantCulture);
        var suites = new XElement("testsuites",
            new XAttribute("name", reportName),
            new XAttribute("tests", cases.Count),
            new XAttribute("failures", cases.Count(c => c.Outcome == "Failed")),
            new XAttribute("errors", cases.Count(c => c.Outcome == "Error")),
            new XAttribute("skipped", cases.Count(c => c.Skipped)),
            new XAttribute("time", S(cases.Sum(c => c.DurationMs))));
        foreach (var group in cases.GroupBy(c => c.Suite))
        {
            var suite = new XElement("testsuite",
                new XAttribute("name", group.Key),
                new XAttribute("tests", group.Count()),
                new XAttribute("failures", group.Count(c => c.Outcome == "Failed")),
                new XAttribute("errors", group.Count(c => c.Outcome == "Error")),
                new XAttribute("skipped", group.Count(c => c.Skipped)),
                new XAttribute("time", S(group.Sum(c => c.DurationMs))),
                new XAttribute("timestamp", DateTime.UtcNow.ToString("s", CultureInfo.InvariantCulture)));
            foreach (var c in group)
            {
                var tc = new XElement("testcase", new XAttribute("classname", c.Suite), new XAttribute("name", c.Name), new XAttribute("time", S(c.DurationMs)));
                if (c.Outcome == "Failed") tc.Add(new XElement("failure", new XAttribute("message", Clean(c.Message) ?? "failed"), Clean(c.Details) ?? ""));
                else if (c.Outcome == "Error") tc.Add(new XElement("error", new XAttribute("message", Clean(c.Message) ?? "error"), Clean(c.Details) ?? ""));
                else if (c.Skipped) tc.Add(new XElement("skipped", new XAttribute("message", Clean(c.Message) ?? "")));
                string? output = c.Output;
                if (c.Attachments is { Count: > 0 })
                    output = (output == null ? "" : output + "\n") + string.Join("\n", c.Attachments.Select(a => $"[[ATTACHMENT|{a}]]"));
                if (output != null) tc.Add(new XElement("system-out", Clean(output)));
                suite.Add(tc);
            }
            suites.Add(suite);
        }
        Save(path, new XDocument(new XDeclaration("1.0", "utf-8", null), suites));
    }

    public static void WriteTrx(string path, IReadOnlyList<ReportCase> cases, string reportName = "RimTestBridge")
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var listId = Guid.NewGuid().ToString();
        var now = DateTime.UtcNow;
        var results = new XElement(ns + "Results");
        var definitions = new XElement(ns + "TestDefinitions");
        var entries = new XElement(ns + "TestEntries");
        foreach (var c in cases)
        {
            string testId = DeterministicGuid(c.Suite + "." + c.Name).ToString();
            string execId = Guid.NewGuid().ToString();
            string outcome = c.Outcome switch { "Passed" => "Passed", "Failed" => "Failed", "Error" => "Error", _ => "NotExecuted" };
            var output = new XElement(ns + "Output");
            if (c.Output != null) output.Add(new XElement(ns + "StdOut", Clean(c.Output)));
            if (c.Failed) output.Add(new XElement(ns + "ErrorInfo", new XElement(ns + "Message", Clean(c.Message) ?? ""), new XElement(ns + "StackTrace", Clean(c.Details) ?? "")));
            var result = new XElement(ns + "UnitTestResult",
                new XAttribute("executionId", execId), new XAttribute("testId", testId), new XAttribute("testName", c.Name),
                new XAttribute("computerName", Environment.MachineName),
                new XAttribute("duration", TimeSpan.FromMilliseconds(c.DurationMs).ToString("c", CultureInfo.InvariantCulture)),
                new XAttribute("startTime", now.ToString("o")), new XAttribute("endTime", now.ToString("o")),
                new XAttribute("testType", "13cdc9d9-ddb5-4fa4-a97d-d965ccfc6d4b"), new XAttribute("outcome", outcome),
                new XAttribute("testListId", listId), output);
            if (c.Attachments is { Count: > 0 })
                result.Add(new XElement(ns + "ResultFiles", c.Attachments.Select(a => new XElement(ns + "ResultFile", new XAttribute("path", a)))));
            results.Add(result);
            definitions.Add(new XElement(ns + "UnitTest", new XAttribute("name", c.Name), new XAttribute("id", testId),
                new XElement(ns + "Execution", new XAttribute("id", execId)),
                new XElement(ns + "TestMethod", new XAttribute("codeBase", reportName), new XAttribute("adapterTypeName", "executor://rimtestbridge"),
                    new XAttribute("className", c.Suite), new XAttribute("name", c.Name))));
            entries.Add(new XElement(ns + "TestEntry", new XAttribute("testId", testId), new XAttribute("executionId", execId), new XAttribute("testListId", listId)));
        }
        int passed = cases.Count(c => c.Outcome == "Passed"), failed = cases.Count(c => c.Failed);
        var run = new XElement(ns + "TestRun",
            new XAttribute("id", Guid.NewGuid().ToString()), new XAttribute("name", reportName),
            new XElement(ns + "Times", new XAttribute("creation", now.ToString("o")), new XAttribute("start", now.ToString("o")), new XAttribute("finish", now.ToString("o"))),
            results, definitions,
            new XElement(ns + "TestLists", new XElement(ns + "TestList", new XAttribute("name", reportName), new XAttribute("id", listId))),
            entries,
            new XElement(ns + "ResultSummary", new XAttribute("outcome", failed > 0 ? "Failed" : "Completed"),
                new XElement(ns + "Counters", new XAttribute("total", cases.Count), new XAttribute("executed", cases.Count(c => !c.Skipped)),
                    new XAttribute("passed", passed), new XAttribute("failed", cases.Count(c => c.Outcome == "Failed")),
                    new XAttribute("error", cases.Count(c => c.Outcome == "Error")), new XAttribute("notExecuted", cases.Count(c => c.Skipped)))));
        Save(path, new XDocument(new XDeclaration("1.0", "utf-8", null), run));
    }

    private static void Save(string path, XDocument doc)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (dir != null) Directory.CreateDirectory(dir);
        doc.Save(path);
    }

    /// <summary>Strips characters XML 1.0 cannot hold (control characters from game logs).</summary>
    private static string? Clean(string? s) =>
        s == null ? null : new string(s.Where(ch => ch is '\t' or '\n' or '\r' || (ch >= 0x20 && ch != 0xFFFE && ch != 0xFFFF)).ToArray());

    private static Guid DeterministicGuid(string text)
    {
        byte[] hash = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        return new Guid(hash);
    }
}
