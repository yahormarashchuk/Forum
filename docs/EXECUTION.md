# Durable execution, verification and integration

## State and attempt lifecycle

The primary model proposes plans and dependencies. A persisted C# state machine owns dispatch. Task revision state describes readiness and integration. Attempt state separately records one worker invocation and its terminal outcome. Keep historical attempts immutable. Persist who caused each transition, its reason, base hash and evidence. The UI can reconstruct state without an LLM.

~~~mermaid
stateDiagram-v2
 [*] --> Draft
 Draft --> NeedsDecision
 NeedsDecision --> Draft
 Draft --> AwaitingApproval
 AwaitingApproval --> Queued
 Queued --> Running: dependencies and lease acquired
 Running --> NeedsDecision: missing context
 Running --> Stopped: refused / cancelled / failed / interrupted
 Running --> Verifying: complete candidate received
 Verifying --> Stopped: failure or unknown evidence
 Verifying --> AwaitingIntegration: required checks pass
 AwaitingIntegration --> NeedsDecision: base or grant changed
 AwaitingIntegration --> Integrated: authorized ref transaction
 Integrated --> [*]
 Stopped --> Draft: explicit successor revision
~~~

Queued and validating revisions may also be cancelled, superseded or invalidated. Record CancelRequested before signalling a worker. Cancellation wins before the integration commit point; after a ref update report Integrated and let the user choose a separate revert. A rejection or failed build is a visible terminal attempt. A bounded retry creates a new attempt on the same approved task only if its authority still holds.

## Scheduler and crash windows

1. After approval, verify the DAG is acyclic and prerequisites are integrated at the expected contract revisions. Optionally a producer of a read-only artifact can satisfy an explicit artifact-ready edge after independent validation. Never release a consumer based on agent prose.
2. In one transaction claim a queued revision with an expected state/version, assign attempt ID, monotonically increasing fence, durable start intent and reservations. Acquire global/provider/host memory slots and normalized output-path and public-contract reservations in stable order. Serialize an ancestor and descendant path, case aliases and producers of the same interface. Start at one worker; allow parallel disjoint tasks only after tests pass.
3. Commit start intent before the Worker call. A bounded Channel wakes the dispatcher and a startup scan recovers missed wakeups. Use an idempotency key and fenced lease per attempt. Record Worker PID **and creation time**, protected attempt nonce, job ownership and workspace ID. A lost acknowledgement triggers reconciliation.
4. App/Worker heartbeats maintain the lease. Lose the lease, stop accepting results. Query the verified owner or wait for confirmed process-tree exit before reclaiming reservations. Never terminate or adopt an unrelated reused PID. Persist evidence before releasing a slot. Keep refused and interrupted attempts visible, and suppress duplicate paid or quota-consuming requests after uncertain delivery.
5. The supervisor owns a non-inheritable kill-on-close Job handle and places the Worker, CLI and descendants under supervision before they run. Prefer assignment at creation or suspended-create/assign/resume. Test nested jobs and deliberately detached helpers. A profile with untracked task-executing descendants is unavailable. On close persist CancelRequested, stop intake and signal cancellation, drain output up to a deadline, terminate the job, verify process exit, seal evidence and clean only the owned directory. Last-handle closure handles app crashes. Restart reconciles the journal, leases, artifacts and ref before any retry.

## Failure policy

| Event | Persist and show | Recovery |
|---|---|---|
| Inference unavailable, 429 or lost stream | Provider error, Retry-After if present, consumed request and partial answer | Backoff and jitter on safe reads; user chooses regeneration for uncertain paid turns |
| Agent crash/nonzero or killed | Exit status, last safe event and quarantine manifest | Inspect evidence, no automatic integration. A prelaunch transient may retry at most twice with bounded exponential delay |
| User closes app or cancels | CancelRequested → Cancelled/Interrupted with confirmed worker status | Stop token and child tree, fence the lease, drain pipes and confirm cleanup. Resume review on reopen |
| Timeout, quota or idle stream | Phase-specific reason and configured limit | Graceful stop then terminate the attempt Job. Incomplete bytes remain quarantined |
| Build/static/unit/integration check fails | Distinct failing check and evidence with a bounded excerpt | Return summary for review; a remediation spec links to this attempt and the actual failure |
| Overlap, changed base or dependency | Conflict/Stale including changed paths/contracts | Hold reservations; rebase/rebuild in a fresh candidate and reapprove. No overwrite of dirty files |
| Additional context requested | NeedContext with rationale and criterion | Stop, resolve least grant/contract revision and start new approved attempt |
| Refusal or policy denial | Preserve sanitized reason and terminal classification | User can close or materially revise scope. No automatic provider swapping or paraphrasing |
| Exit zero but missing report/artifacts/evidence | Incomplete or unverifiable | Require missing artifacts or controlled re-run. Never substitute self-reported pass |
| DB full, busy or corrupt | Stop launching, distinguish temporary busy from integrity fault | Retry only safe transactions; offer space cleanup/backup restore. Reconcile all external effects before reopening dispatch |

## Verification in layers

**Receipt:** check producer lease, exit, terminal record, expected artifacts, sizes, digests and complete transfer. Diff regular-file snapshots against the sealed base. Include additions, deletions, renames, file mode and binary changes. Reject forbidden path, link, oversized file and unexpected build/dependency/harness edits. Handle case-only collisions on Windows. The host can compute content and structural diffs using inert bytes.

**Build:** use a separately restricted native offline verifier with an independently authorized complete integration snapshot and approved dependency cache. It may read more project files than the coding process, and has no access to the coding provider. Use pinned SDK/lockfile and fixed recipe, clean output directories, deterministic restore source, bounded resources. Execute generated MSBuild targets, analyzers, tests and source generators only there. If full inputs are unavailable, label the fixture build as such and block full integration.

**Tests and acceptance:** immutable externally owned contract/consumer tests supplement submitted tests. Record discovered/executed/skipped counts and expected test IDs, not just exit status. Check artifacts, annotations, static checks where appropriate, migration compatibility and performance for affected criteria. Treat an absent check as unknown. Manual UX or design acceptance records reviewer and evidence. Primary model can explain evidence and suggest corrections but cannot certify its own output.

**Integration:** construct a clean candidate commit on a temporary Forum-owned ref against the approved base, without checkout hooks, user filters, LFS downloads or repository-controlled tools. Validate the exact candidate tree, pin its object ID and present full diff, check results, recipe and open issues. Approve an explicit destination. Default to an independent local review branch and compare-and-swap ref update. A branch checked out in any worktree requires a separate coordinated checkout-aware integration operation; v1 limits publishing to an unoccupied review ref. Do not alter the user's checked-out files. Publish candidate, refuse target movement, preserve undo reference and record receipt. Landing into the user's main branch is an explicit subsequent action. Distinguish “integrated to review branch” from “landed on main”.

Record integration intent before the atomic Git ref operation. After a crash, compare the actual ref with expected old and new IDs. At new, finalize the receipt idempotently; at old, require valid authorization and resume safely; at a third value stop for reconciliation. Never replay a patch blindly. Approved dependent tasks use the designated integrated lineage, not an arbitrary current checkout. [Git update-ref](https://git-scm.com/docs/git-update-ref)

**Result display:** Agent reported → Artifacts verified → Compiled → Tests passed → Criteria accepted → Integrated to named ref. Each has pass, fail, unknown or justified not-applicable status, evidence ID and timestamp. Emit a bounded summary to the primary chat only after destination checks.

**Verifier integrity.** Host-owned manifests define expected check IDs, input hashes, test counts and allowed recipes. Mount the independent harness read-only and keep orchestration and evidence collection outside the candidate's account. A test log or result XML written by the candidate is an untrusted artifact. For critical public interfaces, run a separately compiled external consumer with fixed input/output assertions in a separately restricted fresh process and observe its behavior from the trusted harness. Bind these observations to the digest of the candidate. A hostile component can still recognize fixtures or behave differently in production. Pair dynamic evidence with source review and report any criterion that lacks a trusted observation.

**Parallel release requirement.** Support configurable global, provider and workspace concurrency. Serial mode is available on small machines. Prove two independently owned workers can progress together without cross-reading. Reserve paths and contract versions transactionally in stable order, re-evaluate prerequisites after every commit, serialize the target ref update, and revalidate a candidate if the integration base changes. F23 is a required release gate. Keep provider account limit/backoff and fair queue ordering independent of host CPU/IO limits.
