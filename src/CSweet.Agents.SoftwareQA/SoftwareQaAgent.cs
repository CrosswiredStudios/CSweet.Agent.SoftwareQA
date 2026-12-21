using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CSweet.Agents.SoftwareQA;

public sealed partial class SoftwareQaAgent : CSweetAgentBase
{
    private readonly IAgentLlmClientFactory? _llmFactory;
    private readonly ILogger<SoftwareQaAgent> _logger;

    public SoftwareQaAgent() => _logger = NullLogger<SoftwareQaAgent>.Instance;
    public SoftwareQaAgent(ILogger<SoftwareQaAgent> logger) => _logger = logger;
    public SoftwareQaAgent(
        IAgentLlmClientFactory llmFactory, ILogger<SoftwareQaAgent>? logger = null)
    {
        _llmFactory = llmFactory;
        _logger = logger ?? NullLogger<SoftwareQaAgent>.Instance;
    }

    public override string AgentId => SoftwareQaProfile.AgentId;
    public override string Version => SoftwareQaProfile.Version;

    public override Task<PersonalTodoResult> HandlePersonalTodoAsync(
        PersonalTodoItem item, AgentRuntimeContext context, CancellationToken cancellationToken) =>
        Task.FromResult(PersonalTodoResult.Blocked(
            "Software QA requires an immutable revision and approved quality brief; free-form personal queue requests are unsupported."));

    protected override AgentConfigurationBuilder Configure(AgentConfigurationBuilder builder) =>
        builder
            .LlmProvider("llmProviderId", "LLM provider", required: true,
                description: "Approved provider used for software quality analysis.")
            .LlmModel("llmModel", "Model", "llmProviderId", required: true,
                description: "Quality-capable model from the approved provider.")
            .Number("maxContextWindowTokens", "Maximum context-window tokens", true,
                minimum: 16_000, step: 1_000,
                defaultValue: SoftwareQaHarness.MaxContextWindowTokens)
            .Number("maxOutputTokens", "Maximum output tokens", true,
                minimum: 1_000, step: 1_000,
                defaultValue: SoftwareQaHarness.MaxOutputTokens)
            .Number("maxQaReworkCycles", "Maximum QA rework cycles", true,
                description: "Pauses autonomous delivery after this many failed QA cycles.",
                minimum: 0, maximum: 20, step: 1, defaultValue: 3)
            .TextArea("customInstructions", "Custom instructions",
                description: "Optional QA conventions that cannot expand authority.");

    protected override async Task<AgentWorkResult> ExecuteCapabilityCoreAsync(
        AgentCapabilityRequest request, AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        if (request.Capability == WorkManagementCapabilityNames.ExecutionRun)
            return await ExecuteOrchestratedWorkAsync(request, context, cancellationToken);
        if (request.Capability != SoftwareQaProfile.PrimaryCapability)
            return AgentWorkResult.Failure($"Capability '{request.Capability}' is not supported.");
        SoftwareQaRequest? input;
        try { input = DeserializePayload<SoftwareQaRequest>(request.Arguments); }
        catch (JsonException) { return AgentWorkResult.Failure("The request payload is invalid."); }
        if (input is null || string.IsNullOrWhiteSpace(input.Objective) ||
            input.Requirements is not { Count: > 0 } ||
            input.AcceptanceCriteria is not { Count: > 0 })
            return AgentWorkResult.Failure(
                "objective, requirements, and acceptanceCriteria are required.");
        if (SoftwareQaEnvironment.RequiresSeparateCompute(input.AcceptanceCriteria))
            return AgentWorkResult.Failure(SoftwareQaEnvironment.ExternalRunnerRequired);
        var path = Path.GetFullPath("/workspace");
        if (!Directory.Exists(path))
            return AgentWorkResult.Failure("The validation workspace does not exist.");
        try
        {
            var response = await RunHarnessAsync(
                path, JsonSerializer.Serialize(input), context, cancellationToken, structured: false);
            return AgentWorkResult.Success(new SoftwareQaResponse(
                request.WorkId, "Reported", response.Text, DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Direct QA validation failed.");
            return AgentWorkResult.Failure("Software QA could not complete validation.");
        }
    }

    private async Task<AgentWorkResult> ExecuteOrchestratedWorkAsync(
        AgentCapabilityRequest request, AgentRuntimeContext context,
        CancellationToken cancellationToken)
    {
        WorkExecutionAssignment? assignment;
        try { assignment = DeserializePayload<WorkExecutionAssignment>(request.Arguments); }
        catch (JsonException) { return AgentWorkResult.Failure("The orchestration assignment is invalid JSON."); }
        if (assignment is null) return AgentWorkResult.Failure("The orchestration assignment is empty.");
        try
        {
            var item = await context.Platform.Work.ReadItemAsync(
                new WorkItemReference(assignment.BoardId, assignment.TaskItemId), cancellationToken);
            SoftwareQaEnvironment.RequireLocalVerification(item.Planning is { } planning
                ? planning.Constraints : item.Delivery?.Constraints);
            if (ArtifactDeliveryReview.Supports(assignment))
            {
                var selection = new AgentLlmSelection(Settings.GetGuid("llmProviderId") ??
                    throw new InvalidOperationException("Configure an approved QA provider."), Settings.GetString("llmModel"));
                var client = _llmFactory is null ? context.CreateChatClient(selection) : await _llmFactory.CreateChatClientAsync(selection, cancellationToken);
                return await ArtifactDeliveryReview.ExecuteAsync(assignment, context, client, cancellationToken);
            }
            var development = assignment.PriorOutcomes.LastOrDefault(x =>
                x.Disposition == WorkExecutionDispositions.Completed &&
                x.Output.ValueKind == JsonValueKind.Object &&
                x.Output.TryGetProperty("commitSha", out _))
                ?? throw new InvalidOperationException("QA requires a completed development outcome.");
            var delivery = item.Delivery
                ?? throw new InvalidOperationException("QA requires the ticket delivery specification.");
            var output = development.Output;
            var quality = new SoftwareQualityBrief(
                output.GetProperty("repositoryId").GetGuid(),
                output.GetProperty("commitSha").GetString()!,
                output.GetProperty("provider").GetString()!,
                output.GetProperty("deliveryKind").GetString()!,
                output.TryGetProperty("pullRequestUrl", out var pullRequestUrl) &&
                pullRequestUrl.ValueKind == JsonValueKind.String
                    ? new Uri(pullRequestUrl.GetString()!)
                    : null,
                delivery.Requirements, delivery.AcceptanceCriteria,
                assignment.Traversal + 1, 10, delivery.Constraints);
            if (delivery.DeliveryPlanId.HasValue)
            {
                var integration = assignment.PriorOutcomes.LastOrDefault(x => x.Disposition == WorkExecutionDispositions.Completed &&
                    x.Output.ValueKind == JsonValueKind.Object && x.Output.TryGetProperty("mergeCommitSha", out _))
                    ?? throw new InvalidOperationException("QA requires the trusted task integration receipt.");
                quality = quality with { SourceCommitSha = integration.Output.GetProperty("mergeCommitSha").GetString()! };
            }
            var qa = await ExecuteAssignmentAsync(
                assignment.AttemptId, assignment.AssignmentRevision,
                item, quality, context, cancellationToken, assignment);
            var disposition = qa.Verdict == QualityVerdicts.Blocked
                ? WorkExecutionDispositions.Blocked : WorkExecutionDispositions.Completed;
            var outcomeCode = qa.Verdict == QualityVerdicts.Passed ? "passed" :
                qa.Verdict == QualityVerdicts.Failed ? "changes_requested" : "blocked";
            return AgentWorkResult.Success(new WorkExecutionOutcomeV1(
                assignment.StageExecutionId, assignment.AttemptId,
                disposition, outcomeCode, qa.Summary,
                delivery.DeliveryPlanId.HasValue ? JsonSerializer.SerializeToElement(new WorkDeliveryReviewResult(quality.SourceCommitSha,
                    qa.Verdict == QualityVerdicts.Passed, qa.Summary,
                    qa.Criteria.Select(x => new WorkDeliveryCriterionResult(x.Criterion, x.Status == QualityResultStatuses.Passed, x.Evidence)).ToArray(),
                    qa.Findings.Count > 0 ? qa.Findings.Select(x => x.Title + ": " + x.Description).ToArray()
                        : qa.Verdict == QualityVerdicts.Passed ? [] : [qa.Summary])
                    { Validations = qa.Validations.Select(x => new WorkDeliveryValidationEvidence(delivery.RepositoryId, quality.SourceCommitSha,
                        x.Command, x.ExitCode, x.Status == QualityResultStatuses.Passed, x.DiagnosticExcerpt ?? "")).ToArray() }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                    : JsonSerializer.SerializeToElement(qa),
                [new WorkExecutionEvidence("commit", "Validated commit", quality.SourceCommitSha)],
                qa.RemainingRisks));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "Orchestrated QA stage {StageExecutionId} is blocked.", assignment.StageExecutionId);
            return AgentWorkResult.Success(new WorkExecutionOutcomeV1(
                assignment.StageExecutionId, assignment.AttemptId,
                WorkExecutionDispositions.Blocked, "blocked", exception.Message,
                JsonSerializer.SerializeToElement(new { }), [], [exception.Message]));
        }
    }

    private async Task<SoftwareQaOutcome> ExecuteAssignmentAsync(
        Guid operationId, long assignmentRevision,
        WorkItem item, SoftwareQualityBrief quality,
        AgentRuntimeContext context, CancellationToken cancellationToken, WorkExecutionAssignment? assignment = null)
    {
        if (assignment?.QualityDeployment is { } qa)
        {
            if (qa.Deployment.CommitSha != quality.SourceCommitSha || qa.Deployment.RepositoryId != quality.RepositoryId)
                throw new InvalidOperationException("The reserved site does not match the approved integration.");
            await using var deployed = await DeliveryCandidateWorkspace.OpenDeploymentAsync(assignment, context, cancellationToken);
            var root = Path.Combine(deployed.Path, "repositories", quality.RepositoryId.ToString("N"));
            var result = await RunHarnessAsync(root, DeliveryInstructions.Review + "\n" + BuildPrompt(operationId, item, quality)
                .Replace("Run real repository checks", "Run real functional checks on site"), context, cancellationToken,
                context.Platform.Git.History(new GitHistoryAssignment(item.Id, assignmentRevision, quality.SourceCommitSha)));
            var report = result.Report!;
            ValidateOutcome(report, quality);
            await deployed.VerifySourceUnchangedAsync(cancellationToken);
            return report;
        }
        await context.ReportProgressAsync(
            new { stage = "preparing", itemId = item.Id, quality.SourceCommitSha },
            cancellationToken);
        var exact = await SoftwareQaWorkspace.PrepareAsync(item.Id, quality.RepositoryId, quality.SourceCommitSha,
            assignmentRevision, Key(operationId, "prepare"), context, cancellationToken);
        var workspace = exact.Workspace;
        var path = workspace.Path;
        ResetOutcome(path);
        var prompt = BuildPrompt(operationId, item, quality);
        var run = await RunHarnessAsync(path, prompt, context, cancellationToken, context.Platform.Git.History(workspace, assignmentRevision));
        var outcome = run.Report!;
        ValidateOutcome(outcome, quality);
        await exact.VerifySourceUnchangedAsync(cancellationToken);
        var inspection = await context.Platform.Git.InspectAsync(
            new InspectGitWorkspaceRequest(workspace.WorkspaceId, assignmentRevision),
            cancellationToken);
        if (inspection.HasTrackedChanges)
            throw new InvalidOperationException("QA modified tracked source files.");

        await context.Platform.Git.CleanupAsync(
            new CleanupGitWorkspaceRequest(
                workspace.WorkspaceId, assignmentRevision, RetainOnFailure: false),
            cancellationToken);
        await context.ReportProgressAsync(
            new { stage = "completed", outcome.Verdict, quality.SourceCommitSha },
            cancellationToken);
        return outcome;
    }

    private async Task<(string Text, SoftwareQaOutcome? Report)> RunHarnessAsync(
        string path, string prompt, AgentRuntimeContext context,
        CancellationToken cancellationToken, GitHistoryTools? history = null, bool structured = true)
    {
        var provider = Settings.GetGuid("llmProviderId")
            ?? throw new InvalidOperationException("Configure an approved LLM provider.");
        var model = Settings.GetString("llmModel");
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("Configure an approved QA model.");
        var contextTokens = Settings.GetInt32(
            "maxContextWindowTokens", SoftwareQaHarness.MaxContextWindowTokens);
        var outputTokens = Settings.GetInt32(
            "maxOutputTokens", SoftwareQaHarness.MaxOutputTokens);
        if (outputTokens >= contextTokens)
            throw new InvalidOperationException("maxOutputTokens must be less than context tokens.");
        var selection = new AgentLlmSelection(provider, model);
        var chat = _llmFactory is null
            ? context.CreateChatClient(selection)
            : await _llmFactory.CreateChatClientAsync(selection, cancellationToken);
        await using var shell = SoftwareQaHarness.CreateShell(path);
        var options = await CalendarHarness.ConfigureAsync(context, SoftwareQaHarness.CreateOptions(
            context.Identity?.DisplayName ?? SoftwareQaProfile.DisplayName,
            path, shell, Settings.GetString("customInstructions"), contextTokens, outputTokens), cancellationToken);
        history?.Attach(options.ChatOptions!);
        AIAgent harness = chat.AsHarnessAgent(options);
        var session = await harness.CreateSessionAsync(cancellationToken);
        var response = await harness.RunAsync(QualityEvidenceReview.Guidance + prompt, session, null, cancellationToken);
        if (!structured) return (response.Text ?? throw new InvalidOperationException("QA harness returned no report."), null);
        var observations = new List<string>();
        for (var attempt = 0; ; attempt++)
        {
            var report = await ReadOutcomeAsync(path, cancellationToken);
            if (report.Verdict != QualityVerdicts.Passed) return (response.Text ?? "", report);
            foreach (var result in response.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>())
            {
                var text = result.Result?.ToString() ?? "";
                observations.Add(text.Length <= 3000 ? text : text[..1500] + " [excerpt] " + text[^1500..]);
            }
            var gaps = await QualityEvidenceReview.GapsAsync(chat, report.Criteria.Select(c => c.Criterion).ToArray(),
                report, new { assignment = prompt, results = observations.TakeLast(16) }, cancellationToken);
            if (gaps.Count == 0) return (response.Text ?? "", report);
            var feedback = "Missing QA evidence. " + string.Join(" ", gaps);
            if (attempt == 1) throw new InvalidOperationException(feedback);
            response = await harness.RunAsync(feedback +
                " Collect the missing observations or report the blocker. Write the complete .csweet/qa-outcome.json again.",
                session, null, cancellationToken);
        }
    }

    private static string BuildPrompt(Guid eventId, WorkItem item, SoftwareQualityBrief quality) =>
        $$"""
Validate the exact assigned revision. Run real repository checks and do not modify product source.
Before finishing, write `.csweet/qa-outcome.json` with:
{"verdict":"Passed|Failed|Blocked","summary":"...","criteria":[{"criterion":"...","status":"Passed|Failed|Blocked|NotRun","evidence":"..."}],"validations":[{"command":"...","status":"Passed|Failed|Flaky|Blocked","exitCode":0,"diagnosticExcerpt":null}],"findings":[{"title":"...","severity":"Low|Medium|High|Critical","description":"...","reproductionSteps":["..."],"expectedBehavior":"...","actualBehavior":"...","evidence":"..."}],"remainingRisks":[]}
Every entry must be bounded and supported by observed evidence.
<qa_assignment>
{{JsonSerializer.Serialize(new {
    eventId, workItemId = item.Id, item.Title, item.Description,
    quality.SourceCommitSha, quality.Provider, quality.DeliveryKind, quality.PullRequestUrl,
    quality.Requirements, quality.AcceptanceCriteria, quality.Constraints,
    maximumFailureReruns = 1
}, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true })}}
</qa_assignment>
""";

    private static void ResetOutcome(string workspace)
    {
        var path = Path.Combine(workspace, ".csweet", "qa-outcome.json");
        if (File.Exists(path)) File.Delete(path);
    }

    private static async Task<SoftwareQaOutcome> ReadOutcomeAsync(
        string workspace, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(Path.Combine(workspace, ".csweet", "qa-outcome.json"));
        if (!path.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !File.Exists(path))
            throw new InvalidOperationException("QA harness did not produce its structured outcome.");
        SoftwareQaOutcome outcome;
        await using (var stream = File.OpenRead(path))
            outcome = await JsonSerializer.DeserializeAsync<SoftwareQaOutcome>(
                stream, new JsonSerializerOptions(JsonSerializerDefaults.Web), cancellationToken)
                ?? throw new InvalidOperationException("QA outcome is empty.");
        File.Delete(path);
        return outcome;
    }

    internal static void ValidateOutcome(
        SoftwareQaOutcome outcome, SoftwareQualityBrief brief)
    {
        if (outcome.Verdict is not (QualityVerdicts.Passed or QualityVerdicts.Failed or
            QualityVerdicts.Blocked) || string.IsNullOrWhiteSpace(outcome.Summary))
            throw new InvalidOperationException("QA outcome has an invalid verdict or summary.");
        if (outcome.Criteria.Count != brief.AcceptanceCriteria.Count ||
            outcome.Validations.Count == 0)
            throw new InvalidOperationException("QA outcome does not cover every criterion.");
        if (outcome.Verdict == QualityVerdicts.Passed &&
            (outcome.Criteria.Any(x => x.Status != QualityResultStatuses.Passed) ||
             outcome.Validations.Any(x => x.Status != QualityResultStatuses.Passed ||
                                           x.ExitCode != 0) ||
             outcome.Findings.Count != 0))
            throw new InvalidOperationException("A passing QA outcome contains failed evidence.");
        if (outcome.Verdict == QualityVerdicts.Failed && outcome.Findings.Count == 0)
            throw new InvalidOperationException("A failed QA outcome requires a confirmed finding.");
    }

    private static string Key(Guid eventId, string operation) => $"{eventId:N}:{operation}";
}
