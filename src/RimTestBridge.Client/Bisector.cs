using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>Result of a bisect: the smallest set of candidates that still reproduces the failure.</summary>
public sealed record BisectResult(IReadOnlyList<string> Culprits, int Probes, bool ReproducesWithBaseOnly, IReadOnlyList<string> Log);

/// <summary>
/// Delta debugging (ddmin) over a list of candidates, e.g. mods. <c>probe(subset)</c> returns true when
/// the failure reproduces with that subset (plus whatever fixed set the probe always adds). Probes are
/// memoised, and order is preserved, so the result is 1-minimal: removing any one culprit makes the
/// failure go away.
/// </summary>
public sealed class Bisector
{
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<bool>> probe;
    private readonly Dictionary<string, bool> memo = new();
    private readonly List<string> log = new();
    private readonly Action<string>? progress;
    public int Probes { get; private set; }

    public Bisector(Func<IReadOnlyList<string>, CancellationToken, Task<bool>> probe, Action<string>? progress = null)
    {
        this.probe = probe;
        this.progress = progress;
    }

    public async Task<BisectResult> RunAsync(IReadOnlyList<string> candidates, CancellationToken ct = default)
    {
        if (!await Test(candidates, "all candidates", ct).ConfigureAwait(false))
            throw new InvalidOperationException("The failure does not reproduce with the full candidate list, so there is nothing to bisect.");
        if (await Test(Array.Empty<string>(), "base set only", ct).ConfigureAwait(false))
            return new BisectResult(Array.Empty<string>(), Probes, true, log);

        var current = candidates.ToList();
        int n = 2;
        while (current.Count >= 2)
        {
            var chunks = Split(current, n);
            bool reduced = false;
            foreach (var chunk in chunks)
            {
                if (await Test(chunk, $"subset of {chunk.Count}", ct).ConfigureAwait(false))
                {
                    current = chunk;
                    n = 2;
                    reduced = true;
                    break;
                }
            }
            if (!reduced && n > 2)
            {
                foreach (var chunk in chunks)
                {
                    var complement = current.Where(c => !chunk.Contains(c)).ToList();
                    if (await Test(complement, $"complement of {complement.Count}", ct).ConfigureAwait(false))
                    {
                        current = complement;
                        n = Math.Max(n - 1, 2);
                        reduced = true;
                        break;
                    }
                }
            }
            if (!reduced)
            {
                if (n >= current.Count) break;
                n = Math.Min(current.Count, n * 2);
            }
        }
        return new BisectResult(current, Probes, false, log);
    }

    private async Task<bool> Test(IReadOnlyList<string> subset, string label, CancellationToken ct)
    {
        string key = string.Join("\n", subset);
        if (memo.TryGetValue(key, out bool cached)) return cached;
        Probes++;
        string line = $"probe {Probes}: {label} [{string.Join(", ", subset.Take(8))}{(subset.Count > 8 ? ", …" : "")}]";
        progress?.Invoke(line + " ...");
        bool reproduces = await probe(subset, ct).ConfigureAwait(false);
        memo[key] = reproduces;
        log.Add($"{line} -> {(reproduces ? "FAILS" : "ok")}");
        progress?.Invoke($"  -> {(reproduces ? "reproduces" : "does not reproduce")}");
        return reproduces;
    }

    private static List<List<string>> Split(List<string> items, int n)
    {
        var chunks = new List<List<string>>();
        int start = 0;
        for (int i = 0; i < n; i++)
        {
            int size = (items.Count - start) / (n - i);
            if (size == 0) continue;
            chunks.Add(items.GetRange(start, size));
            start += size;
        }
        return chunks;
    }
}
