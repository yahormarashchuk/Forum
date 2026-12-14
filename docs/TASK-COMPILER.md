# Task Compiler specification

## What the compiler accepts and emits

The private input is a user-approved requirement ledger, current plan, selected primary Skills, source catalog and contract inventory. A ledger entry has an immutable ID, normalized normative sentence, original message revision and source span, stakeholder, priority, rationale if supplied, status, exposure class and verification method. Store explicit decisions and uncertainties. Internal model reasoning is unnecessary. Edits supersede ledger entries and invalidate dependent proposals.

The output has three distinct representations. **PlanDraft** contains proposed tasks, constraints, DAG edges and private source links. **TaskDraft** contains typed engineering semantics and *requested* resources. **SealedPacket v1** contains a projection of approved semantics, files and grants for one named destination. Never serialize or redact a PlanDraft into a packet. Construct a new public DTO using an allowlist. Keep **TraceLink(requirementRevision, taskRevision, criterionId, evidenceId)** in the private store. Many tasks may cover one cross-cutting requirement. Multiple ledger entries can support one criterion. Coverage is audited at plan level before declaring the user objective complete.

## Passes and failure behavior

| Pass | Inputs → outputs | Enforced checkpoint |
|---|---|---|
| 1. Extract | Conversation revision and selected evidence → candidate atomic obligations, constraints and open terms | Store source span for each assertion. Mark inferred assumptions and ask the user about consequential choices |
| 2. Normalize | Candidates → ledger with units, actors, trigger, expected result and failure behavior | Detect duplicates and incompatible values for the same scope. Preserve exceptions, negation, trust boundary and purpose. A conflict stays unresolved until its owner chooses |
| 3. Inventory | File metadata, existing service/symbol catalog, decision and dependency records → reusable contracts | Verify proposed symbols exist at the selected snapshot. Request a new contract owner if functionality is absent |
| 4. Decompose | Ledger and inventory → independently reviewable vertical changes | One observable outcome per task. Split contract definition from consumers when they can drift. Avoid parallel writers to one shared interface |
| 5. Analyze edges | Task proposals → typed edges for contract availability, data migration, build order and integration | Detect cycle by topological sort. Report an actual cycle path. For a cycle, co-design one seam, merge inseparable tasks or ask for a decision |
| 6. Draft | Scoped obligations and interface versions → typed spec, failure cases and acceptance matrix | Every criterion names an observable result and a test or review owner. Include data owner, concurrency, migration and compatibility when applicable |
| 7. Select evidence | Contract imports, build recipe, schema and symbol references → ranked candidates | Resolve references deterministically to snapshots. Prefer signature/schema or excerpt over whole file if sufficient. Include consumer fixtures and previous approved corrections |
| 8. Minimize | Candidates and destination grants → provisional export manifest | Classify each item as required, beneficial or irrelevant with a private reason. Grant membership precedes ranking. No secret-bearing file inherits export rights from its parent folder |
| 9. Check sufficiency | Draft with private inputs hidden → independent reader checklist and cold-build fixture | Can a reviewer reconstruct types, errors, lifecycle, authorization, inputs, outputs, tests and integration? Mark unresolved items as blocking, optional or explicitly delegated design freedom |
| 10. Validate | Draft + ledger + policy → machine and semantic diagnostics | Parse strictly, check invariant coverage, dependency versions and file hashes, then compare scope and objective back to the source. Automated semantic judgments are advisory |
| 11. Seal | Explicit review of purpose, destination, policy and actual bytes → immutable revision | Host assigns IDs, canonical byte stream, manifest hashes and budget. User sees the same representation that is serialized. No concatenated history or original request field |
| 12. Verify and reconcile | Independent evidence → per-criterion verdict and ledger coverage | Failed integration reopens affected criteria. A revision or clarification creates new lineage. Retain the superseded evidence for explaining decisions |

Keep inexpensive passes together. Start with one extraction/decomposition call and one contract drafting call per component. Reuse unchanged approved ledger entries and contract snapshots keyed by content hash, model profile, schema and prompt version. Deterministic passes can run after a hand-authored draft. Trigger a separate reviewer only for unresolved semantics, sampled evaluation or explicitly critical changes. Recommended initial limits are one schema repair per stage, two clarification rounds per revision family, a visible total token cap and one active dispatch per revision. Exceeding any cap returns a reviewable diagnostic.

## Public fields and authority

| Field family | Proposed by | Source of authority and checks |
|---|---|---|
| Objective, category, purpose and authorized use | Primary model or user | User-approved scope; preserve material security assumptions and intended operation. Reviewer flags euphemisms or missing actors |
| Functional and non-functional requirements | Model with ledger citations, citations private | Typed items with local IDs; units, limits, failure conditions, compatibility and privacy classifications. Host checks internal trace coverage |
| Input/output types, interfaces, error contracts and dependencies | Model proposes references | Resolve to immutable public contracts with versions/digests, signed-off prerequisites and owner. No private workspace IDs in public DTO |
| Read request, writable targets, requested tools and test recipe | Model requests catalog IDs | Host derives exact allowlisted normalized paths, content hashes, IO direction and fixed recipe IDs from independent grants. Wildcard or open-ended commands never become authority |
| Artifacts, acceptance criteria, tests, integration and completion conditions | Model drafts, user reviews | Host assigns criterion IDs and evidence types. The verifier owns pass/fail. Performance criteria include hardware/workload and tolerance |
| Task ID, revision, schema, attempt, profile, expiry, effective native capability and CLI versions, usage/size bounds | Host only | Monotonic revision, random opaque IDs, immutable approval digest. Attempt is a transport envelope field, allocated at dispatch |
| Original spans, other tasks' history, private reasoning, private Skill text, full conversation | Private side only | Omit by construction. Treat short prose fields as possible disclosure channels too. Never depend on a secret scanner to prove semantic privacy |

Use a versioned JSON Schema with required fields, closed objects, bounded lengths/counts and enum values. Express optional data explicitly; reject duplicate keys, unknown fields, excessive nesting and unsupported major versions. A model's structured-output dialect may implement a subset. Its generation schema can be narrower than the canonical schema; C# always revalidates the canonical form. System.Text.Json parses DTOs. Implement the small closed contract's checks explicitly or select a reviewed schema validator after licensing and dialect tests. Golden valid/invalid vectors prevent divergence between published schema and implementation. [JSON Schema 2020-12](https://json-schema.org/draft/2020-12)

## Worked compilation | Session renewal

Suppose a private project includes subscriptions, an admin portal and customers. The relevant approved requirement says an authenticated account can renew a session for its own tenant, up to an absolute deadline. An existing identity component already handles credentials. The compiler discovers the existing verifier and proposes only session renewal. If the owner has not chosen an absolute deadline, the draft asks who owns that value and whether idle expiry may extend it. For this worked example assume the owner chooses a 30-minute idle period, eight-hour absolute maximum and UTC server time. These values illustrate a resolved contract, not defaults for Forum.

| Private ledger evidence | Public task obligation | Acceptance witness |
|---|---|---|
| R17.2, actor and tenant ownership | Require the trusted caller's tenant context, treat submitted tenant IDs as untrusted. Deny a mismatch without changing the session | A1. Cross-tenant renewal returns the established denial type; stored expiry and version stay unchanged |
| R18.1, exact expiry | At or beyond either deadline return Expired. Otherwise persist min(now + 30 minutes, created + 8 hours) | A2. Frozen clock at both boundaries plus one tick on each side |
| R20.1, concurrent requests | Take expected store version, permit one compare-and-swap winner and return the existing conflict type to the loser | A3. Two simultaneous renewals produce one update |
| R22.3, operational confidentiality | Emit event IDs and opaque correlation ID only. Suppress token and personal fields | A4. Capture logs on success and each error with seeded values |

**What the receiving agent gets.** Objective and authorized context above; exact versioned definitions for ISessionStore, SessionKey, TenantContext, RenewResult and TimeProvider; host-controlled source snapshots for the relevant module and consumer example; two allowed source/test target directories narrowed to named files on approval; compilation target and existing convention; A1–A4 with fixtures; required source, test and integration-note artifacts. Explicitly document cancellation before commit, established conflict type, source of caller identity and migration constraints. The verifier supplies independent boundary tests. It exercises the unchanged consumer. An editor can add data contracts before dispatch when a referenced type is missing.

**What stays private.** The trace rows' R identifiers and source spans, the other portal features, the original discussion, model deliberation and Skill definitions. The receiver still learns tenant ownership and authorization because these determine correct behavior. If exporting a required type is forbidden, propose a user-approved sanitized interface fixture, a smaller task with a stable seam, or leave it blocked.

## Diagnostics and revisions

Use stable codes with affected local field, severity, owner and suggested resolution. Examples include CONTRACT_MISSING, CONTRADICTORY_DEADLINE, CYCLE, UNOWNED_CRITERION, UNCOVERED_REQUIREMENT, EXPORT_DENIED, BUDGET_INSUFFICIENT and DEPENDENCY_STALE. A model may revise a diagnostic field. It cannot grant an exception. Edits to critical requirements, approved files, selected provider, output scope, tool rights or integration base invalidate approval. Compare old/new obligations and byte manifests side by side. Re-run affected downstream passes and mark dependent queued tasks stale. Stop or quarantine active results if their authority is revoked.

**Completion invariant.** Each mandatory source requirement is accepted, explicitly deferred by the user, or visibly unresolved. A linked criterion with no evidence remains unresolved. A passing fixture does not establish an omitted requirement. Independent evaluation of source preservation and measurement against the broad-context baseline are defined in [Evaluation](EVALUATION.md).

## Native dispatch binding

Build the public DTO from reviewed catalog fields. Apply length limits, provenance checks, prohibited-marker/secret scanning and semantic review to prose, attachment contents and proposed clarification answers. Neither valid JSON nor a clean literal scan proves that paraphrased private facts are absent. Review what the CLI actually receives, including inline file bytes in packet-only mode. Preserve safety-relevant purpose, actor, authorization and trust boundaries in every revision. A required fact that cannot be disclosed leaves the task blocked.

Bind public payload digest plus destination, tool grants, CLI version, effective native profile, usage mode and verifier recipe to the private approval. Keep authentication credentials and private ledger IDs outside the packet. Rerun admission if the account, runtime, settings or supported profile changes. A reviewed text-only candidate may emit explicit path/preimage/operation/content records. The deterministic importer materializes only accepted regular files in quarantine. The primary model receives a compact evidence summary after verification.
