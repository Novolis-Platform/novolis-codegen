using System.Diagnostics;

namespace Novolis.CodeGen.Pipeline;

/// <summary>Runs pipeline steps sequentially with logging, skip detection, and result persistence.</summary>
public sealed class PipelineRunner
{
    private readonly IReadOnlyList<IPipelineStep> _steps;
    private readonly IPipelineLayout _layout;

    /// <summary>Creates a runner for the given steps and repository layout.</summary>
    /// <param name="steps">Ordered step implementations.</param>
    /// <param name="layout">Repository layout.</param>
    public PipelineRunner(IEnumerable<IPipelineStep> steps, IPipelineLayout layout)
    {
        _steps = steps.ToList();
        _layout = layout;
    }

    /// <summary>Runs the steps identified by <paramref name="stepIds"/> in order.</summary>
    /// <param name="stepIds">Step identifiers to run.</param>
    /// <param name="force">When <see langword="true"/>, disables skip detection.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Process exit code (0 on success).</returns>
    /// <exception cref="InvalidOperationException">When a step id is unknown.</exception>
    public async Task<int> RunProfileAsync(
        IReadOnlyList<string> stepIds,
        bool force,
        CancellationToken cancellationToken = default)
    {
        var selected = new List<IPipelineStep>();
        foreach (var id in stepIds)
        {
            var step = _steps.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal))
                       ?? throw new InvalidOperationException($"Unknown step '{id}'.");
            selected.Add(step);
        }

        return await RunStepsAsync(selected, force, cancellationToken);
    }

    /// <summary>Runs a single step by identifier.</summary>
    /// <param name="stepId">Step identifier.</param>
    /// <param name="force">When <see langword="true"/>, disables skip detection.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Process exit code (0 on success).</returns>
    /// <exception cref="InvalidOperationException">When the step id is unknown.</exception>
    public async Task<int> RunStepAsync(string stepId, bool force, CancellationToken cancellationToken = default)
    {
        var step = _steps.FirstOrDefault(s => string.Equals(s.Id, stepId, StringComparison.Ordinal))
                   ?? throw new InvalidOperationException($"Unknown step '{stepId}'.");
        return await RunStepsAsync([step], force, cancellationToken);
    }

    private async Task<int> RunStepsAsync(IReadOnlyList<IPipelineStep> steps, bool force, CancellationToken cancellationToken)
    {
        foreach (var step in steps)
        {
            var exit = await RunSingleStepAsync(step, force, cancellationToken);
            if (exit != 0)
                return exit;
        }

        return 0;
    }

    private async Task<int> RunSingleStepAsync(IPipelineStep step, bool force, CancellationToken cancellationToken)
    {
        var stepDir = _layout.StepDir(step.Id);
        if (ShouldSkipStep(step, force, stepDir, out var skipReason))
        {
            Console.WriteLine($"{step.Id}: skipped ({skipReason})");
            return 0;
        }

        Directory.CreateDirectory(stepDir);
        var logPath = Path.Combine(stepDir, "step.log");
        await using var logStream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        await using var logWriter = new StreamWriter(logStream, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
        var started = DateTimeOffset.UtcNow;
        await WriteStepLogHeader(logWriter, step.Id, force, started);
        var context = CreateStepContext(logWriter, force);
        return await ExecuteStepAsync(step, stepDir, logPath, logWriter, context, started, cancellationToken);
    }

    private bool ShouldSkipStep(IPipelineStep step, bool force, string stepDir, out string? skipReason)
    {
        var previous = StepResultWriter.TryRead(stepDir);
        var skipContext = new PipelineContext { Layout = _layout, Log = TextWriter.Null, Force = force };
        return StepSkipEvaluator.ShouldSkip(step, skipContext, previous, out skipReason);
    }

    private PipelineContext CreateStepContext(TextWriter logWriter, bool force) =>
        new() { Layout = _layout, Log = logWriter, Force = force };

    private static async Task WriteStepLogHeader(TextWriter logWriter, string stepId, bool force, DateTimeOffset started)
    {
        await logWriter.WriteLineAsync($"# {stepId} — {started:O}");
        await logWriter.WriteLineAsync($"# force={force}");
        await logWriter.WriteLineAsync();
    }

    private async Task<int> ExecuteStepAsync(
        IPipelineStep step,
        string stepDir,
        string logPath,
        TextWriter logWriter,
        PipelineContext context,
        DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await step.ExecuteAsync(context, cancellationToken);
            sw.Stop();
            WriteStepResult(step, stepDir, context, started, sw.ElapsedMilliseconds, result);
            return await ReportStepOutcomeAsync(step.Id, logPath, logWriter, result, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            WriteStepException(step, stepDir, context, started, sw.ElapsedMilliseconds, ex);
            await logWriter.WriteLineAsync($"EXCEPTION: {ex}");
            Console.Error.WriteLine($"{step.Id}: exception — see {logPath}");
            return 1;
        }
    }

    private static void WriteStepResult(
        IPipelineStep step,
        string stepDir,
        PipelineContext context,
        DateTimeOffset started,
        long durationMs,
        StepExecutionResult result)
    {
        var doc = new StepResultDocument
        {
            StepId = step.Id,
            Status = result.Status,
            StartedUtc = started,
            DurationMs = durationMs,
            Inputs = result.Inputs.Count > 0
                ? new Dictionary<string, string>(result.Inputs, StringComparer.Ordinal)
                : StepFileFingerprint.HashFiles(step.InputPaths(context), context.RepoRoot),
            Outputs = result.Outputs.ToList(),
            SkipReason = result.SkipReason,
            Error = result.Error,
        };
        StepResultWriter.Write(stepDir, doc);
    }

    private static void WriteStepException(
        IPipelineStep step,
        string stepDir,
        PipelineContext context,
        DateTimeOffset started,
        long durationMs,
        Exception ex)
    {
        var doc = new StepResultDocument
        {
            StepId = step.Id,
            Status = StepStatus.Failed,
            StartedUtc = started,
            DurationMs = durationMs,
            Inputs = StepFileFingerprint.HashFiles(step.InputPaths(context), context.RepoRoot),
            Error = new StepErrorRecord { Message = ex.Message, Type = ex.GetType().FullName },
        };
        StepResultWriter.Write(stepDir, doc);
    }

    private static async Task<int> ReportStepOutcomeAsync(
        string stepId,
        string logPath,
        TextWriter logWriter,
        StepExecutionResult result,
        long durationMs)
    {
        if (result.Status == StepStatus.Failed)
        {
            await logWriter.WriteLineAsync($"FAILED: {result.Error?.Message}");
            Console.Error.WriteLine($"{stepId}: failed — see {logPath}");
            return 1;
        }

        Console.WriteLine($"{stepId}: {result.Status.ToString().ToLowerInvariant()} ({durationMs}ms)");
        return 0;
    }
}
