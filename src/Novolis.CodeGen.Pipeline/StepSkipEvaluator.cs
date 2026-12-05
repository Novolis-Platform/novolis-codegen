namespace Novolis.CodeGen.Pipeline;

/// <summary>Determines whether a pipeline step can be skipped based on prior results and fingerprints.</summary>
public static class StepSkipEvaluator
{
    /// <summary>
    /// Returns whether <paramref name="step"/> can be skipped because inputs and outputs are unchanged since the last successful run.
    /// </summary>
    /// <param name="step">Pipeline step.</param>
    /// <param name="context">Pipeline context.</param>
    /// <param name="previous">Previous <c>result.json</c>, if any.</param>
    /// <param name="reason">Skip reason when returning <see langword="true"/>.</param>
    /// <returns><see langword="true"/> when the step should be skipped.</returns>
    public static bool ShouldSkip(
        IPipelineStep step,
        PipelineContext context,
        StepResultDocument? previous,
        out string? reason)
    {
        reason = null;
        if (context.Force)
            return false;

        if (previous is null ||
            previous.Status is not (StepStatus.Succeeded or StepStatus.Skipped))
        {
            return false;
        }

        var currentInputs = StepFileFingerprint.HashFiles(step.InputPaths(context), context.RepoRoot);
        if (!InputsMatch(previous.Inputs, currentInputs))
            return false;

        if (!AllExpectedOutputsExist(step, context))
            return false;
        if (!PreviousOutputsMatch(context, step.Id, previous))
            return false;

        reason = "outputs up to date";
        return true;
    }

    private static bool AllExpectedOutputsExist(IPipelineStep step, PipelineContext context)
    {
        foreach (var output in step.ExpectedOutputPaths(context))
        {
            var full = Path.IsPathRooted(output) ? output : Path.Combine(context.RepoRoot, output);
            if (!File.Exists(full))
                return false;
        }

        return true;
    }

    private static bool PreviousOutputsMatch(PipelineContext context, string stepId, StepResultDocument previous)
    {
        if (previous.Outputs.Count == 0)
            return true;

        foreach (var expected in previous.Outputs)
        {
            var full = ResolveOutputPath(context, stepId, expected.Path);
            if (!File.Exists(full))
                return false;
            if (string.IsNullOrEmpty(expected.Sha256))
                continue;

            var actual = StepFileFingerprint.Sha256Hex(full);
            if (!string.Equals(actual, expected.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static bool InputsMatch(IReadOnlyDictionary<string, string> previous, Dictionary<string, string> current)
    {
        var previousFiltered = FilterIntermediates(previous);
        var currentFiltered = FilterIntermediates(current);
        if (previousFiltered.Count != currentFiltered.Count)
            return false;

        foreach (var (key, value) in currentFiltered)
        {
            if (!previousFiltered.TryGetValue(key, out var prev) ||
                !string.Equals(prev, value, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static Dictionary<string, string> FilterIntermediates(IReadOnlyDictionary<string, string> map)
    {
        var filtered = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in map)
        {
            if (StepFileFingerprint.IsBuildIntermediate(key))
                continue;
            filtered[key] = value;
        }

        return filtered;
    }

    private static string ResolveOutputPath(PipelineContext context, string stepId, string recordedPath)
    {
        if (recordedPath.StartsWith("artifacts/", StringComparison.Ordinal))
            return Path.Combine(context.StepDir(stepId), recordedPath.Replace('/', Path.DirectorySeparatorChar));

        return Path.Combine(context.RepoRoot, recordedPath.Replace('/', Path.DirectorySeparatorChar));
    }
}
