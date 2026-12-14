# Recommended architecture

## Deployment and trust boundaries

Forum is a Windows-first C# 14/.NET 10 LTS desktop modular monolith with four production projects. The primary endpoint may be local or self-hosted remotely. Its authentication setting may be empty. Local coding clients use their own supported sign-in directly with the corresponding provider. Each has a separate capability and disclosure boundary. Local code execution is conditional on the native profile's evidence.

~~~mermaid
flowchart LR
 U[User] --> D[Forum.Desktop]
 D --> C[Forum.Core private planning]
 C <--> P[Approved primary LLM endpoint]
 C --> T[PlanDraft then TaskDraft]
 T --> G[Allowlisted export and approval]
 G --> S[SealedPacket]
 S --> W[Forum.Worker per attempt]
 W --> A[Installed signed-in CLI]
 A <--> E[Coding provider]
 A --> Q[Quarantined proposed changes]
 Q --> V[Restricted native verifier process]
 V --> H[Host evidence and review]
 H -->|Approved local ref update| R[Review branch]
 H -->|Scoped summary| C
~~~

**Forum.Desktop** owns Avalonia views, MVVM composition and interactive decisions. **Forum.Core** owns ledger, independent task compiler, planner, durable state rules, scheduler decisions, evidence and ports. **Forum.Platform** implements SQLite, primary HTTP transport, indexing, per-user storage, Git and the worker client. **Forum.Worker** is a user-mode executable with fixed operations to launch and observe the local CLI or a verifier under an explicitly qualified native profile. It does not host chat, expose a network service or receive a database handle. Share the public protocol schema/source without a fifth production project. OS restrictions target the actual untrusted process or model-callable surface. A separate .NET assembly is an engineering boundary.

~~~mermaid
graph TD
 Desktop --> Platform
 Desktop --> Core
 Platform --> Core
 Platform -. authenticated local IPC .-> Worker
 Worker --> Coder[Provider-owned client and qualified tools]
 Worker --> Verifier[Restricted build and test]
~~~

The desktop owns the durable journal. Create IPC with an explicit access policy, verified peer process identity and attempt nonce, and use only specified inherited pipe handles. Same-user named-pipe ACLs alone cannot identify the intended child. A trusted Worker never accepts an arbitrary executable/command or host path from the model. The verifier has no provider sign-in. See [native isolation](CONTEXT-ISOLATION.md) for what the trusted CLI itself may still read and how that affects admission.

## Chosen seams

| Proposed seam | Decision and contract |
|---|---|
| ILlmProvider | Reuse IChatClient behind a profile registry. Add a Forum capability descriptor and an endpoint-specific context authorization check. Supply adapters for missing wire behavior |
| IContextBuilder | Use a concrete primary builder and a separate export projector with distinct input types. Avoid a mode flag that can accidentally serialize a primary conversation |
| ITaskCompiler | Concrete staged compiler with injected chat client, ledger reader and context catalog. Expose one draft/diagnostics result suitable for UI and evals |
| IDelegationGateway | One audited application entry point consumes an approved immutable revision. It resolves policy and returns a durable attempt ID |
| ICodingAgent | Adapter inside the execution facility describes capabilities, creates an argument vector and parses events. The native supervisor owns lifecycle and quotas |
| IExecutionWorkspace | A narrow worker boundary allocates a task directory, stages approved bytes and disposes an attempt. A separate verifier profile receives a different manifest |
| ITaskScheduler | Concrete transactional scheduler plus clock and store seams for deterministic tests. Channels wake a worker after DB commit |
| IResultValidator | An ordered set of checks with evidence records and explicit unknown outcomes. Validate in private on reviewed candidates |
| ISkillProvider | A local catalog with a metadata query and a scoped read. One implementation is sufficient until another store exists |

Illustrative host-side signatures. Each operation has an explicit data owner and cancellation lifetime.

~~~csharp
public sealed record CompileResult(TaskDraft? Draft, IReadOnlyList<Diagnostic> Diagnostics);
public interface IDelegationGateway
{
    Task<AttemptId> DispatchAsync(ApprovedRevision revision, CancellationToken cancellation);
}
public interface IWorkerClient
{
    Task<WorkerLease> StartAsync(SealedPacket packet, ApprovedNativeProfile profile,
        AttemptId attempt, CancellationToken cancellation);
    IAsyncEnumerable<WorkerEvent> ObserveAsync(WorkerLease lease, long afterSequence,
        CancellationToken cancellation);
    Task StopAsync(WorkerLease lease, CancellationToken cancellation);
}
~~~

Do not send provider transcripts through these interfaces. Keep revision, attempt and worker lease distinct. Restarting observation can replay records after a cursor without starting another agent. A disconnected UI reads committed state after reconnecting.

## Production gate

A normal same-user shell with working-directory conventions cannot enforce a private read boundary. The first experiment compares a tool-disabled reviewed CLI with an OS-confined tool profile and independent restricted verifier. No local inference intermediary is part of the system. Preserve synchronous user review of exports and Git integration while disjoint tasks run in parallel. [Approved ADRs](adr/DECISIONS.md) · [Qualification slice](../planning/ROADMAP.md)
