# Delegation and clarification protocol

## Immutable messages

Use bounded UTF-8 headers and length-prefixed files. Identify the task revision, attempt, sequence, operation and deadline. Authenticate the expected Worker process through explicit local pipe handles, peer identity and an attempt nonce. Bind admission to packet digest, resolved CLI/native profile and account mode. Workers address catalog IDs and relative staged paths. Only the trusted host may resolve private source locations.

| Message | Producer → recipient | Required content and decision |
|---|---|---|
| Submit | Host gateway → native Worker | Approved canonical bytes digest; task contract, exact file digest/size manifest, permitted relative outputs, recipe, provider and policy profile, budgets and expiry. Worker checks the ticket and host-issued attempt identity |
| Started / Progress | Worker → host | Lease ID, monotonic sequence, normalized phase and safe counts. Persist state changes, coalesce token/UI updates |
| NeedContext | Agent result → gateway inbox | Criterion, missing fact or contract ID, why it affects implementation, smallest requested excerpt/type and optional alternatives. No callable source browser |
| Answer or Decline | Host → new revision | Export-approved bounded answer or stable denial and reason. Stop current process; recompile, show delta, reapprove and use a new isolated attempt |
| Report | Worker → quarantine | Reported outcome including refused/blocked, claimed criterion IDs, bounded summary, file manifest, exit/timeout/cancel status and sanitized diagnostics. Agent claims remain untrusted |
| Verification | Verifier → host | Base tree, candidate tree, verifier recipe/toolchain hashes, evidence IDs, individual check outcomes, changed paths and limitations |
| Integrate | Authorized host action | User choice bound to candidate, target ref and expected old object ID. Store intent and resulting ref. Host-only operation |

Packet identity is a hash over a versioned, deterministic byte encoding, including every manifest entry in normalized path order, byte hash and relevant profile fingerprints. Retain those exact bytes host-side. Compare bytes by digest on dispatch; avoid reserializing user-visible JSON with a different default serializer. Cover private approvals with a separate host record. Never include chat IDs, absolute user paths, private ledger rows or credentials in the packet.

~~~mermaid
sequenceDiagram
 actor U as User
 participant P as Primary and compiler
 participant G as Gateway
 participant W as Installed local CLI
 participant V as Verifier
 U->>P: Request and scoped inputs
 P->>G: Draft and proposed manifest
 G->>U: Purpose, byte preview, files, rights, destination
 U->>G: Approve revision digest
 G->>W: Sealed task and copies
 alt Missing technical fact
 W-->>G: NeedContext with criterion
 G-->>P: Scoped question as untrusted data
 P-->>U: Proposed answer and export delta
 U->>G: Approve replacement revision
 G->>W: Fresh attempt with revised packet
 end
 W-->>G: Claimed outcome and artifact bytes
 G->>V: Approved base and quarantined changes
 V-->>G: Independent evidence
 G-->>P: Redacted result summary
 G-->>U: Candidate diff and check results
 U->>G: Integrate exact candidate
~~~

## Flow control and ambiguity

A clarification is a structured terminal outcome of an attempt. For simple CLIs without a typed clarification API, use a small schema-validated final response specifying complete, need_context, declined or incomplete. Treat malformed text as incomplete; display a sanitized excerpt for review. A user answer enters the same export pipeline and may include a fresh minimal interface fixture. No live round trip grants unrestricted access. Escalate after the configured round or cost budget. A provider refusal is terminal for that intent unless the user initiates a material change to the work.

Duplicate submit with the same attempt and digest returns existing state. Same ID with different bytes is a protocol failure. Late events for superseded leases can be recorded as stale; they cannot change the active revision. Missing sequence numbers trigger replay from the host attempt journal or an evidence-gap status. Unknown informational events can be counted. Unknown terminal states, missing terminal records or truncated manifests fail closed. Bound a frame to 1 MiB and an initial result bundle to 32 MiB/256 files; larger legitimate work requires a separately approved budget.

A structured primary-model result contains public task ID/revision, disposition, evidence IDs, normalized diagnostics, changed relative paths and unresolved criteria. It omits raw streams, source dumps, secrets and reasoning. Gate even this summary for the chosen primary endpoint. Render agent-supplied prose as quoted data. Only the scheduler and user-approved transitions can initiate further execution.

## Worked wire exchange

The following abbreviated JSON illustrates the public semantics of a task with one criterion. Hash values in angle brackets stand for digests computed from the actual fixture. The approved transfer also includes exact file lengths, full contract bytes, technical requirements, resolved limits and Worker ticket. IDs visible to the agent are local to the assignment.

~~~json
{
  "schemaVersion": "1.0",
  "taskId": "t-74",
  "revision": 2,
  "category": "component-change",
  "objective": "Reject session renewal at the absolute deadline.",
  "authorizedPurpose": "Maintain the tenant-scoped session component in the approved fixture.",
  "constraints": [
    "Use the caller's trusted tenant context and injected UTC clock.",
    "Preserve the existing public result type and persistence schema."
  ],
  "interfaces": [
    {"name": "ISessionStore", "version": "1", "source": "Contracts/ISessionStore.cs"},
    {"name": "RenewResult", "version": "1", "source": "Contracts/RenewResult.cs"}
  ],
  "dependencyInputs": [{"name": "session-contract", "digest": "<approved-contract-digest>"}],
  "inputManifestDigest": "<approved-regular-file-manifest-digest>",
  "permittedChanges": [
    {"path": "Sessions/Renewal.cs", "operation": "modify"},
    {"path": "Tests/ExpiryTests.cs", "operation": "create"}
  ],
  "criteria": [{
    "id": "A1",
    "given": "A session belonging to the caller's tenant and a clock at its absolute deadline",
    "when": "Renewal is requested",
    "then": "Return Expired and perform zero store updates.",
    "evidence": ["boundary-unit-test", "independent-consumer-test"]
  }],
  "expectedArtifacts": ["scoped-file-delta", "criterion-report"],
  "buildRecipeId": "session-fixture-net10-v1",
  "completion": "Return a candidate and report against A1 for independent verification."
}
~~~

If the approved result type is listed but its bytes are missing, the gateway should normally catch this at preflight. If only a *semantic* detail is missing, such as ownership of the absolute deadline during a schema transition, the receiving agent can return this terminal result.

~~~json
{
  "kind": "need_context",
  "taskId": "t-74",
  "revision": 2,
  "criterionId": "A1",
  "missingFact": "Which persisted field is authoritative for sessions created before the deadline migration?",
  "minimumAnswer": "The migration compatibility rule and one legacy fixture.",
  "impact": "The older row has no deadline value, so the boundary test is underdetermined."
}
~~~

The host can ask the owner, decline the request or compile revision 3 with a reviewed answer and legacy fixture. The primary endpoint may learn that A1 remains unresolved. It never needs the external agent's full conversation to explain that state.

**Native protocol detail.** The public task and attachments are separate from host-only approval and worker lifecycle records. For packet-only returns require declared file operation, preimage digest, bounded UTF-8 content or reviewed binary policy, and a final manifest. Reject partial application. For file-capable profiles seal the staged tree after process cleanup. Requalify profile and billing mode on clarification. A refusal terminates the task. Response text cannot authorize more access.
