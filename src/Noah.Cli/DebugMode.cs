using Noah.Core.Engine;
using Noah.Core.Sessions;
using Noah.Sdk.Json;

namespace Noah.Cli;

/// <summary>
/// Replays one prompt through the normal agent loop while retaining the JSONL
/// event stream and provider diagnostics needed to compare repeated runs.
/// Runs share the selected workspace but branch from the same conversation
/// baseline, making the mode useful for checking that an end-to-end task is
/// safe to repeat without a prior answer influencing the next attempt.
/// </summary>
public static class DebugMode
{
    public static async Task<int> RunAsync(
        Agent agent,
        string prompt,
        int runs,
        TextWriter output,
        SessionFileStore? store = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Debug mode requires a non-empty prompt.", nameof(prompt));
        if (runs < 1)
            throw new ArgumentOutOfRangeException(nameof(runs), "Debug runs must be positive.");

        var baseline = agent.Tree.CurrentId;
        for (var run = 1; run <= runs; run++)
        {
            agent.Tree.Branch(baseline);
            await WriteBoundaryAsync(output, "debugrunstart", run, runs, ct).ConfigureAwait(false);
            var exitCode = await JsonMode.RunAsync(agent, prompt, output, store, ct).ConfigureAwait(false);
            await WriteBoundaryAsync(output, "debugrunend", run, runs, ct).ConfigureAwait(false);
            if (exitCode != 0) return exitCode;
        }

        return 0;
    }

    private static async Task WriteBoundaryAsync(
        TextWriter output,
        string kind,
        int run,
        int totalRuns,
        CancellationToken ct)
    {
        await output.WriteLineAsync(NoahJson.Serialize(new
        {
            ts = DateTimeOffset.UtcNow,
            kind,
            run,
            totalRuns,
        })).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }
}
