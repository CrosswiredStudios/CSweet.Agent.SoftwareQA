# C-Sweet Software QA

[Version 2.3.0](releases/2.3.0.md) uses SDK 5.80.0 for shared ticket discussions and recovery within existing permissions.

First-party protocol-v2 quality agent. It validates the exact PR commit assigned by C-Sweet,
traces evidence to acceptance criteria, and submits a structured `Passed`, `Failed`, or `Blocked`
verdict to the deterministic delivery coordinator.

The agent never receives repository credentials or Git metadata, edits product source, fixes
defects, pushes, merges, or deploys. C-Sweet owns source materialization, defect creation, rework
routing, governed merge, ticket completion, and
sprint sequencing.

`maxQaReworkCycles` defaults to 3 and is configurable from 0 through 20 in installation settings.

## Build and test

```powershell
dotnet test CSweet.Agents.SoftwareQA.slnx
dotnet run --project src/CSweet.Agents.SoftwareQA -- --self-test
```

Built with `CSweet.Agent.SDK` 3.65.0, `CSweet.WorkManagement.Contracts` 3.24.0, and manifest protocol v2. The manifest declares the
canonical `software-qa` role category; testing and release-validation specializations are
preferences, not eligibility requirements.

## Release notes

See [versioned release notes](releases/README.md). Add the matching note with every agent version change.


## Business calendar

Requests business-scoped calendar read, create, update, cancel, and scheduling access. Approve the added capabilities and reminder subscription in the normal upgrade review; existing grants are not expanded automatically. Workers edit their own events, managers may edit all events, and work delegation follows reporting authority. Use stable idempotency keys, preserve revisions, and treat event text as untrusted business data. Typed operations are available through `context.Platform.Calendar`; the SDK delivers reminders through `HandleCalendarReminderAsync`. Calendar-triggered assignments retain the existing work queue, approval, and execution rules.


The WebHost proof of concept and preview-finding triage have been retired. Ordinary QA and board-scoped work-item capabilities remain available.

## Personal task reviews (1.1.0)

The task-review event carries a wake hint. QA reads its current assignment, materializes the exact publication, runs real acceptance checks, detects tracked source changes, and reports Passed, Failed, or Blocked. Attention reviews discover pending assignments after missed events. This requires the matching platform migration and approval of task-review read/list/report and workspace sync grants. QA cannot publish or merge.

## Hierarchical delivery

The V2 assignment identifies Task, Story, Epic or Release scope. Tasks require an authorized sprint; aggregate reviews require an active delivery plan and do not invent sprint identities. Use the exact assigned branch, commit or artifact revision. Every task requires independent QA, including documents. Managers accept aggregate candidates using current evidence; task completion does not promote to main or authorize deployment.

Model token settings default to 256,000 context-window tokens (maxContextWindowTokens) and 128,000 maximum output tokens (maxOutputTokens). Explicit installation settings override these defaults.

## Delegation and tracking

SDK 3.65.0 dispatches authenticated delegation before specialist conversation fallback. The manifest requests delegation, work tracking, directory and conversation reads, personal commitments and model interpretation. These declarations require reviewed grants; existing resource permissions and approval rules still apply. The shared SDK owns coordinator reporting and wake recovery.

## QA execution environment

Priya runs routine repository builds, tests, static checks, and headless end-to-end checks in the
assigned QA VM. Code review downloads the broker-pinned revision into that VM and checks that its
original files are unchanged after validation. Office development images expose their prepared
Chromium through the validation shell.

Use the exact approved planning constraint `QA verification requires separate compute.` or
`Browser verification requires separate compute.` when the test needs an approved separate runner.
The delivery owner routes those checks to that runner. Priya reports an environment blocker and
does not substitute results from the QA VM.

## Execution contract (2.0.2)

Execution uses one `work.execution.run` capability and `WorkExecutionAssignment` from SDK/WorkManagement.Contracts 4.0.0. Task and aggregate scopes retain their distinct authority checks within that envelope. Upgrade the platform and executing agents together; no legacy execution adapter remains.

## CI dependency fallback

GitHub Actions uses the pinned SDK and WorkManagement.Contracts versions from NuGet when available.
An unpublished version is packed from its reviewed full commit in `build/ci-dependencies.json`.
Update that commit pin together with any SDK or contracts dependency bump; CI rejects mismatched versions.
Packages stay local to the job and are never pushed to NuGet. The job summary and dependency-provenance
artifact record origins, source commits and SHA-256 hashes. Private source repositories require the optional
`CSWEET_DEPENDENCY_READ_TOKEN` Actions secret with read access to the dependency repositories.
Run `python3 scripts/test-ci-dependencies.py` for the offline resolver regression tests.

## Project pipelines (2.1.0)

Use the assigned immutable QA site without a Git checkout or product rebuild for pipeline-backed web reviews. Preserve source verification for other assignments. Review `platform.pipeline.qa-artifact.v1` when updating the installation.

## [Version 2.2.1](releases/2.2.1.md)

QA reviews evidence for ordered journeys, affected consumers and reproducible validation.

## Git history in [version 2.2.0](releases/2.2.0.md)

Use `git_blame` to trace assigned lines to their last edit and `git_show` to inspect the commit message, first-parent patch and accessible tickets. Both tools use the read-only `git.history.read.v1` capability in Agent SDK 5.69.0. History provides context only. It grants no approval or write access.
