using System.IO.Compression;
using System.Text.Json;
using CSweet.Agent.SDK;
using CSweet.WorkManagement.Contracts;
using TestHost = CSweet.Agent.Testing.AgentTestHost;

namespace CSweet.Agents.SoftwareQA.Tests;

public sealed class SoftwareQaVmTests : IDisposable
{
    private readonly Dictionary<string, string?> originalLimits = new();

    public SoftwareQaVmTests()
    {
        foreach (var (name, value) in new Dictionary<string, string>
        {
            ["CSWEET_WORKSPACE_MAXIMUM_ARCHIVE_BYTES"] = "1048576",
            ["CSWEET_WORKSPACE_MAXIMUM_EXPANDED_BYTES"] = "2097152",
            ["CSWEET_WORKSPACE_MAXIMUM_FILE_COUNT"] = "100"
        })
        {
            originalLimits[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    public void Dispose()
    {
        foreach (var (name, value) in originalLimits) Environment.SetEnvironmentVariable(name, value);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Source = "broker-pinned source";
    private const string Criterion = "The assigned source can be tested.";
    private static readonly string Commit = new('a', 40);

    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Quality_callback_materializes_the_exact_candidate_in_the_agent_vm(bool mutateSource, bool missingEvidence)
    {
        var fixture = new Fixture();
        var assignment = fixture.Assignment();
        fixture.MissingEvidence = missingEvidence;
        var runtime = fixture.Runtime(mutateSource)
            .RegisterCapability<CleanupGitWorkspaceRequest, GitWorkspaceCleanupResult>(GitWorkspaceCapabilities.Cleanup, (request, _) =>
            {
                Assert.Equal(fixture.WorkspaceId, request.WorkspaceId);
                fixture.Cleanups++;
                return Task.FromResult(new GitWorkspaceCleanupResult(request.WorkspaceId, true, null));
            });
        try
        {
            var host = await HostAsync(runtime, fixture.Installation);
            var result = await host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment);
            Assert.True(result.Succeeded, result.Error);
            var outcome = result.Value!.Value.Deserialize<WorkExecutionOutcomeV1>(Json)!;
            if (missingEvidence)
            {
                Assert.Equal("blocked", outcome.OutcomeCode);
                Assert.Contains("Missing QA evidence", outcome.Summary);
                Assert.Equal(2, fixture.Audits);
            }
            else if (mutateSource)
            {
                Assert.Equal("blocked", outcome.OutcomeCode);
                Assert.Contains("changed original source", outcome.Summary);
                Assert.Empty(outcome.Evidence);
            }
            else
            {
                Assert.True(outcome.OutcomeCode == "passed", outcome.Summary);
                Assert.Equal(Commit, Assert.Single(outcome.Evidence).Value);
            }
            Assert.True(fixture.Pulls > 0);
            Assert.Equal(missingEvidence ? 3 : 2, fixture.ModelCalls);
            Assert.Equal(mutateSource || missingEvidence ? 0 : 1, fixture.Cleanups);
        }
        finally { fixture.RemoveWorkspace(); }
    }

    [Theory, Trait("Category", "AgentHarness")]
    [InlineData("QA verification requires separate compute.")]
    [InlineData("Browser verification requires separate compute.")]
    public async Task Quality_callback_blocks_explicit_separate_runner_requirements_before_running_local_tests(string requirement)
    {
        var fixture = new Fixture();
        var assignment = fixture.Assignment();
        // Workspace, model and compute callbacks are deliberately absent.
        var runtime = new AgentTestRuntime().RegisterCapability<WorkItemReference, WorkItem>(WorkItemCapabilities.Read,
            (_, _) => Task.FromResult(fixture.Item with { Planning = new(["Validate"], [Criterion], [requirement]) }));
        var host = new TestHost(new SoftwareQaAgent(), runtime, installationId: fixture.Installation.ToString());
        var result = await host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment);
        Assert.True(result.Succeeded, result.Error);
        var outcome = result.Value!.Value.Deserialize<WorkExecutionOutcomeV1>(Json)!;
        Assert.Equal("blocked", outcome.OutcomeCode);
        Assert.Contains("delivery owner", outcome.Summary);
        Assert.Contains("approved separate test runner", outcome.Summary);
        Assert.Empty(outcome.Evidence);
    }

    [Fact, Trait("Category", "AgentHarness")]
    public async Task Task_review_reports_the_local_verdict_and_redelivery_does_not_upload_or_retest()
    {
        var fixture = new Fixture();
        var review = new TaskReviewResult(Guid.NewGuid(), fixture.Item.Id, Guid.NewGuid(), fixture.RepositoryId,
            "QA task", "Validate the candidate", [Criterion], Commit, "Testing", "Pending", null, fixture.Installation, 1, 1);
        var reports = new List<ReportTaskQualityRequest>();
        var runtime = fixture.Runtime()
            .RegisterCapability<ReadTaskReviewRequest, TaskReviewResult>(TaskDeliveryCapabilities.Read, (_, _) => Task.FromResult(review))
            .RegisterCapability<ReportTaskQualityRequest, TaskReviewResult>(TaskDeliveryCapabilities.Quality, (request, _) =>
            {
                reports.Add(request);
                review = review with { Status = "Merged", QualityStatus = "Passed" };
                return Task.FromResult(review);
            });
        try
        {
            var host = await HostAsync(runtime, fixture.Installation);
            var eventId = Guid.NewGuid();
            var hint = new TaskReviewChanged(review.TaskItemId, review.RootItemId, review.Revision);
            var first = await host.DeliverEventAsync(TaskDeliveryCapabilities.ReviewRequested, hint, eventId);
            Assert.True(first.Succeeded, first.Error);
            var second = await new TestHost(new SoftwareQaAgent(), runtime, installationId: fixture.Installation.ToString())
                .DeliverEventAsync(TaskDeliveryCapabilities.ReviewRequested, hint, eventId);
            Assert.True(second.Succeeded, second.Error);
            var report = Assert.Single(reports);
            Assert.True(report.Verdict == "Passed", report.Summary);
            Assert.Equal(Commit, report.CommitSha);
            Assert.True(Assert.Single(report.Validations).Succeeded);
            Assert.Equal(2, fixture.ModelCalls);
        }
        finally { fixture.RemoveWorkspace(); }
    }

    [Theory, Trait("Category", "AgentHarness")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reserved_site_is_tested_without_git_and_corrupt_bytes_are_refused(bool corrupt)
    {
        var f = new Fixture();
        var assignment = f.Assignment();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("index.html").Open())) writer.Write(Source);
        var bytes = buffer.ToArray();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        var qa = new QaDeployment(Guid.NewGuid(), assignment.StageExecutionId, Commit,
            new(f.RepositoryId, Guid.NewGuid(), Commit, hash, 5, "/pinned"), bytes.Length);
        if (corrupt) bytes[^1] ^= 1;
        var runtime = f.Runtime(deployed: true).RegisterCapability<ReadQaArtifact, QaArtifactPage>(
            ProjectPipelineCapabilities.QaArtifact, (r, _) =>
            {
                Assert.Equal(new ReadQaArtifact(qa.ReservationId, assignment.AttemptId, 5, 0), r);
                return Task.FromResult(new QaArtifactPage(0, bytes));
            });
        var host = await HostAsync(runtime, f.Installation);
        var result = await host.ExecuteCapabilityAsync(WorkManagementCapabilityNames.ExecutionRun, assignment with { QualityDeployment = qa });
        Assert.True(result.Succeeded, result.Error);
        var outcome = result.Value!.Value.Deserialize<WorkExecutionOutcomeV1>(Json)!;
        Assert.True(outcome.OutcomeCode == (corrupt ? "blocked" : "passed"), outcome.Summary);
        Assert.Equal(corrupt ? 0 : 2, f.ModelCalls);
        Assert.Equal(0, f.Pulls);
    }

    private static async Task<TestHost> HostAsync(AgentTestRuntime runtime, Guid installation)
    {
        var host = new TestHost(new SoftwareQaAgent(), runtime, installationId: installation.ToString());
        var settings = new Dictionary<string, JsonElement>
        {
            ["llmProviderId"] = JsonSerializer.SerializeToElement(Guid.NewGuid()),
            ["llmModel"] = JsonSerializer.SerializeToElement("fixture")
        };
        var result = await host.ApplyConfigurationAsync(new(installation, "1", settings, [.. settings.Keys], 1, new('a', 64)));
        Assert.True(result.Succeeded, result.Error);
        return host;
    }

    private sealed class Fixture
    {
        internal Guid Installation { get; } = Guid.NewGuid();
        internal Guid WorkspaceId { get; } = Guid.NewGuid();
        internal Guid RepositoryId { get; } = Guid.NewGuid();
        private string Path => PlatformGitWorkspaceClient.LocalWorkspacePath(WorkspaceId);
        internal bool MissingEvidence { get; set; }
        internal int Audits { get; private set; }
        internal int ModelCalls { get; private set; }
        internal int Pulls { get; private set; }
        internal int Cleanups { get; set; }
        internal WorkItem Item { get; }

        internal Fixture()
        {
            var item = JsonSerializer.Deserialize<WorkItem>("{}")!;
            Item = item with
            {
                Id = Guid.NewGuid(), Title = "Local test",
                Delivery = new(RepositoryId, ["Validate the exact revision."], [Criterion]),
                // A reference in the description is not an approved separate-runner constraint.
                Description = "Discussion mentions QA verification requires separate compute. The approved plan is local."
            };
        }

        internal WorkExecutionAssignment Assignment()
        {
            var development = new WorkExecutionOutcomeV1(Guid.NewGuid(), Guid.NewGuid(), WorkExecutionDispositions.Completed, "completed", "Built",
                JsonSerializer.SerializeToElement(new { repositoryId = RepositoryId, commitSha = Commit, provider = "InternalGit", deliveryKind = "BranchOnly" }), [], []);
            return JsonSerializer.Deserialize<WorkExecutionAssignment>("{}")! with
            {
                AgentInstallationId = Installation, ItemId = Item.Id, BoardId = Guid.NewGuid(), Scope = "Task", StageKey = "quality",
                SprintId = Guid.NewGuid(), SprintExecutionId = Guid.NewGuid(), PolicyRevisionId = Guid.NewGuid(),
                AssignmentRevision = 1, StageExecutionId = Guid.NewGuid(), AttemptId = Guid.NewGuid(), Deadline = DateTimeOffset.UtcNow.AddMinutes(5),
                Item = JsonSerializer.SerializeToElement(new { id = Item.Id }), Input = JsonSerializer.SerializeToElement(new { }),
                PriorOutcomes = [development], Evidence = []
            };
        }

        internal AgentTestRuntime Runtime(bool mutateSource = false, bool deployed = false) => new AgentTestRuntime()
            .RegisterCapability<WorkItemReference, WorkItem>(WorkItemCapabilities.Read, (_, _) => Task.FromResult(Item))
            .RegisterCapability<PrepareGitWorkspaceRequest, GitWorkspaceResult>(GitWorkspaceCapabilities.Prepare, (request, _) =>
            {
                Assert.Equal(Item.Id, request.WorkItemId);
                return Task.FromResult(new GitWorkspaceResult(WorkspaceId, Item.Id, "/broker-only/source", RepositoryId,
                    "InternalGit", "BranchOnly", Commit, "Ready", false));
            })
            .RegisterCapability<GitWorkspaceSyncRequest, GitWorkspaceSyncResult>(PlatformGitWorkspaceClient.SyncCapability, (request, _) =>
            {
                Assert.Equal("pull", request.Direction);
                Assert.Equal(WorkspaceId, request.WorkspaceId);
                Pulls++;
                using var bytes = new MemoryStream();
                using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
                using (var writer = new StreamWriter(zip.CreateEntry("source.txt").Open()))
                    writer.Write(Source);
                return Task.FromResult(new GitWorkspaceSyncResult(bytes.ToArray()));
            })
            .RegisterCapability<InspectGitWorkspaceRequest, GitWorkspaceInspection>(GitWorkspaceCapabilities.Inspect, (request, _) =>
            {
                Assert.Equal(WorkspaceId, request.WorkspaceId);
                return Task.FromResult(new GitWorkspaceInspection(WorkspaceId, "Ready", false, [], []));
            })
            .RegisterCapability<JsonElement, JsonElement>(PlatformCapabilities.LlmChatStream, (request, _) =>
            {
                if (request.GetRawText().Contains("Audit the proposed QA pass"))
                {
                    Audits++;
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { text = JsonSerializer.Serialize(new {
                        assessments = new[] { new { supported = !MissingEvidence, requiresJourney = false,
                            reason = MissingEvidence ? "Existing consumers have not been checked." : "Observed source content." } }
                    }) }));
                }
                ModelCalls++;
                Assert.Contains("assigned QA VM", request.GetRawText());
                Assert.Contains("git_blame", request.GetRawText());
                Assert.Contains("git_show", request.GetRawText());
                if (!deployed) Assert.Equal(Source, File.ReadAllText(System.IO.Path.Combine(Path, "source.txt")));
                else Assert.Contains("verified QA deployment", request.GetRawText());
                var command = OperatingSystem.IsWindows() ? "Get-Content -LiteralPath source.txt" : "cat source.txt";
                if (deployed) command = command.Replace("source.txt", "site/index.html");
                if (ModelCalls == 1)
                    return Task.FromResult(JsonSerializer.SerializeToElement(new
                    {
                        role = "assistant", contents = new[] { new { kind = "function_call", callId = "local-hash",
                            name = "execute_validation_command", arguments = new { command } } }
                    }, Json));
                var toolResult = Assert.Single(request.GetProperty("messages").EnumerateArray(), message =>
                    message.TryGetProperty("role", out var role) && role.GetString() == "tool");
                Assert.Contains(Source, toolResult.GetRawText());
                Assert.Contains("exit_code: 0", toolResult.GetRawText());
                if (mutateSource) File.WriteAllText(System.IO.Path.Combine(Path, "source.txt"), "changed");
                var report = new SoftwareQaOutcome("Passed", "Observed local validation", [new(Criterion, "Passed", "fixture")],
                    [new(command, "Passed", 0, Source)], [], []);
                var workspace = deployed ? Directory.EnumerateDirectories(System.IO.Path.GetTempPath(), "csweet-qa-*")
                    .Select(root => System.IO.Path.Combine(root, "repositories", RepositoryId.ToString("N"))).Single(Directory.Exists) : Path;
                var reportRoot = System.IO.Path.Combine(workspace, ".csweet");
                Directory.CreateDirectory(reportRoot);
                File.WriteAllText(System.IO.Path.Combine(reportRoot, "qa-outcome.json"), JsonSerializer.Serialize(report, Json));
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    role = "assistant", contents = new[] { new { kind = "text", text = "QA report saved." } }
                }, Json));
            });

        internal void RemoveWorkspace()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }
}
