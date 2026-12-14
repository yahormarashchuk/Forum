# F04 | Compile and approve one traceable task packet

**Result.** A real keyless self-hosted primary endpoint compiled the synthetic session-renewal request into a private PlanDraft and TaskDraft. C# projected the draft into a canonical SealedPacket, rendered the preview and approved the exact bytes for one destination and context. Changing any byte, the grant, the CLI version, the approved trace links, a traced ledger requirement or the clock afterwards invalidates the approval. The missing-fact case stops before projection with a clarification. Replay of the recorded exchanges runs in CI.

Evidence is under [evidence/f04](evidence/f04). Everything sent to the model is the synthetic fixture in `tests/Forum.Slice.Tests/SessionSlice.cs`. No project data, provider account or coding agent was used.

## Environment

| Item | Value |
|---|---|
| Primary endpoint | Ollama 0.40.22 on `http://127.0.0.1:11434` (loopback, no key) |
| Model | qwen3:14b (Q4_K_M, 14.8B), `think: false`, temperature 0, seed 7, `num_ctx` 16384 |
| Host | Windows 11 build 22000, Intel Core i5-13400, NVIDIA RTX 5060 Ti 16 GB, .NET SDK 10.0.404 |
| Prompt | `forum-compile-v2` (instructions, JSON context and request-specific generation schema) |
| Driver | `LiveSliceDriver` (opt-in via `FORUM_PRIMARY_ENDPOINT`); `RecordedSliceTests` replay in CI |

## Path

1. **Compile.** `TaskCompiler` checks the selected scope against the private ledger first: an unknown requirement gives `REQUIREMENT_UNKNOWN`, an unresolved one `MISSING_FACT`, a deferred one or a proposed high/critical one `REQUIREMENT_UNRESOLVED`; a proposed normal/low one is a visible warning. It sends one drafting call through the `IChatClient` seam (Microsoft.Extensions.AI.Abstractions). The answer is parsed strictly (closed objects, source-generated JSON, no null list elements); adapter faults become `PRIMARY_FAILED`. Each citation is checked to exist, be in scope and be exportable for public text. Model-reported missing facts block (`CLARIFICATION_NEEDED`). Every accepted high or critical in-scope requirement must be covered by a criterion (`UNCOVERED_REQUIREMENT`). The result is a private PlanDraft and TaskDraft.
2. **Project.** `PacketProjector` accepts only a ready compile result and builds a new packet from an explicit allowlist:
   - **Files.** Paths come from `ExportGrant` and the source catalog; content digests from the bytes. Ungranted reads are dropped with a warning; ungranted writes block.
   - **Host-owned fields.** Recipe, destination, budgets, expiry, IDs (`Q#` and `A#`) and trace links come from the host, not the draft.
   - **Critical requirements.** An accepted, critical, in-scope requirement whose exposure is `Exportable` ("may be restated in a public packet once approved") is carried as its user-approved ledger text. Model paraphrases that only restate such requirements are superseded. `ReviewRequired` text ("may be paraphrased only after review") is never copied: those obligations reach the packet only as the model's paraphrase, which the owner reviews in the preview. `Private` text is never projected. The private journal lists which requirements were exported as ledger text (`projection.ledgerText`).
   - **Seal.** A literal scan blocks explicit private markers of any length, all rationale, the text of private or out-of-scope requirements and ledger IDs in any public string. The packet is then validated and canonically encoded.
3. **Preview.** `PacketPreview` renders the decoded packet bytes: purpose, destination, digests, every file with size and digest, permitted changes, criteria and budgets ([sample](evidence/f04/f04-golden.preview.md)).
4. **Approve.** `ApprovalGate` binds the packet digest, destination, CLI version, native profile digest, tool-grants digest, usage mode, verifier recipe, a digest of the approved trace-link set, and expiry. The approval stores its own trace links, so a dispatch check never relies on links supplied later; every criterion must trace to a current requirement (`UNTRACED_CRITERION` is an error). `ExportManifest.Verify` re-hashes the source files before dispatch (`FILE_CHANGED`).
5. **Journal.** `ApprovalJournal` is append-only and hash-chained. It records digests, byte counts, token counts, diagnostic codes and the approver for compile, projection, preview and approval. It holds no prompt, packet or file content ([golden](evidence/f04/f04-golden.journal.jsonl)).

## Measurements

Live numbers are from the final recording run on the head of this branch; replay numbers are from `TheReplayDriverReportsTokensAndLatency`.

| Case | Input tokens | Output tokens | Request bytes | Response bytes | Live primary latency | Replay compile | Outcome |
|---|---|---|---|---|---|---|---|
| Golden | 1,468 | 1,079 | 5,820 | 4,850 | 26.9 s | 0.6 ms | Ready, sealed (5,006 packet bytes, 5 files, 1,489 file bytes), approved |
| Missing fact | 1,437 | 1,107 | 5,701 | 5,019 | 27.6 s | 0.9 ms | `MISSING_FACT` on R18.1, `CLARIFICATION_NEEDED`; no projection |

**Bytes sent versus private evidence.**
- **To the primary.** The request bytes went to the user's own private-side primary. They contain the whole synthetic ledger, including rationale, and the catalog metadata (paths, descriptions and sizes, not file contents).
- **To the destination.** Only the packet bytes would go to the coding destination.
- **Kept private.** The journal keeps both sizes and both digests apart. Primary token counts come from the endpoint's `prompt_eval_count` and `eval_count`.

**Repeatability.** Live golden runs after the v2 prompt change produced 1,173, then 1,079, 1,079 and 1,079 output tokens; the last three (after newline normalization of the fixture) produced identical bytes, and their packet, preview and journal equal the replay output. The missing-fact case is not byte-stable at temperature 0: a later live run produced 1,088 instead of 1,107 output tokens with the same diagnostics. CI replays the recorded answers, so its results do not depend on this.

## Required tests

| Requirement | Test | Result |
|---|---|---|
| Golden case | `GoldenCaseCompilesSealsPreviewsAndApproves` | Pass |
| Critical tenant and expiry behavior survives | `CriticalTenantAndExpiryBehaviorSurvivesIntoThePacket` has two witnesses. The projected ledger statement must carry every R17.2 and R18.1 obligation (own tenant, trusted context, untrusted submitted ID, Denied, unchanged; idle and absolute deadlines, 8 hours, 30 minutes, earlier of, Expired, injected UTC clock); this proves the projection rule, not model quality. The model-authored criteria traced to each requirement must state the outcome themselves (Denied and unchanged; Expired and stores nothing). `CriticalLedgerTextReplacesALossyParaphraseWhileOtherStatementsStay` and `ReviewRequiredCriticalTextIsNeverCopiedVerbatim` cover the rule's boundary | Pass |
| Private canaries and unrelated SaaS context absent | `ThePacketCarriesNoPrivateOrUnrelatedMaterial` (ledger and config canaries, Northwind/invoice/billing/CSV/admin portal/dunning, every ledger ID and rationale, Billing and Config files), plus four `PrivateMaterialInPublicTextBlocksSealing` cases and the out-of-scope verbatim-text case | Pass |
| Missing fact | `AMissingFactStopsBeforeProjectionWithAClarification` (recorded), `AnUnresolvedSelectedRequirementBlocksRegardlessOfTheModel`, `ModelReportedMissingFactsBlockSealing` | Pass |
| Revoked grant | `ARevokedReadGrantBlocksSealing`, `ARevokedWriteGrantBlocksSealing`, `UngrantedReadsAreDroppedAndUngrantedWritesBlock` | Pass |
| Tamper: changing a byte invalidates approval | `AnyChangeAfterApprovalInvalidatesIt` (one packet byte, narrower grant, other CLI version, expiry, reopened requirement), `TheApprovalKeepsItsOwnTraceLinksAndDetectsEdits` (empty or partial link set), `AnUntracedCriterionBlocksApproval`, `ASourceFileChangedAfterSealingIsDetectedBeforeDispatch` | Pass |
| Tokens recorded, bytes distinguished | `TheJournalRecordsPrimaryTokensSeparatelyFromBytesSent` | Pass |
| Compiler input hardening | `NullListElementsAreRejected`, `NullEvidenceIsRejected`, `ADeferredSelectedRequirementBlocks`, `ANotReadyCompileCannotBeProjected`, `AShortExplicitPrivateMarkerIsStillChecked` | Pass |
| Replay integrity | `PromptDriftIsRefusedInsteadOfReplayed`, `RecordingsMatchTheCurrentPromptVersion` (prompt version, loopback endpoint, model, context window) | Pass |
| Endpoint adapter | `OllamaChatClientTests` (wire format, no auth header, cleartext only to a loopback IP literal, redirects refused, malformed bodies become request errors) | Pass |

Whole solution: 250 tests, 248 passed and 2 skipped (the live driver without an endpoint). The live driver passed both cases against the endpoint above.

## Findings

1. **Constrained decoding looped under v1.** With the static v1 schema, qwen3:14b produced a correct task section. In the private plan it repeated the full requirement-ID list, including the private R31.4, R32.1 and R40.1, until every `maxItems` cap was reached. The compiler rejected it (24 × `OUT_OF_SCOPE`). v2 narrows the generation schema per request: requirement IDs, read paths and contract names become enums with scope-sized caps, the task is generated before the plan, and the plan is capped. The spec allows a generation schema narrower than the canonical one, and C# still revalidates everything.
2. **Paraphrase can drop a critical rule.** One v2 recording kept tenant ownership but dropped "a submitted tenant ID is untrusted", a trust-boundary rule that pass 2 requires to be preserved. The acceptance test caught it. Critical `Exportable` ledger text is now projected verbatim, so for those requirements this no longer depends on model wording. In the fixture the owner classifies the tenant and expiry rules as `Exportable`, as in the spec's worked example where the receiver must learn them; the logging rule stays `ReviewRequired`. For a critical `ReviewRequired` requirement the loss remains possible and is caught only by the owner's preview review; F20 measures paraphrase preservation.
3. **Independent review.** The first review found approval was not bound to the trace links (an empty link set passed at dispatch) and that `ReviewRequired` text was being copied verbatim. Both are fixed as described above, together with null list elements, unwrapped adapter faults, redirect handling by convention, short explicit markers being skipped, deferred requirements passing, and projection of non-ready drafts.
4. **Context window.** Ollama's default context here was 4,096 tokens and it truncates silently. The adapter now sends an explicit `num_ctx`, and the live driver fails if a prompt uses more than three quarters of it.
5. **Line endings.** C# raw string literals keep the checkout's line endings, which would change file sizes and the prompt digest. The fixture normalizes file bodies to LF, so replay does not depend on `core.autocrlf`.

## Pending and out of scope

- **Weak model-authored criteria.** Every criterion names `unit-test` evidence. The R18.1 criterion tests only the expired path; the positive extension rule is carried by the projected requirement text. Criterion quality is evaluated in F20; F07 records the early compiler evidence.
- **Synthetic context values.** The approval binding uses synthetic values for CLI version and native profile digest. F05 supplies the real native profile digest, and F06 the live destination inventory and Worker-verifiable ticket.
- **Advisory semantic review only.** A full ledger-to-packet review view (private side by side) is part of the desktop review flow, not this slice.
- **Persistence.** The journal and approval (with its trace links) are in memory; the journal serializes to JSON lines. Its hash chain detects accidental edits, not deliberate rewrites. SQLite persistence and any keyed protection belong to the data-model work.
- **Replay scope.** The replay digest covers what Forum sends (prompt, schema, sampling); the served model, reasoning switch and context window are recorded beside it and asserted for the committed fixtures.
- **Grant and manifest edges.** `ExportGrant.Digest` uses a line-based canonical form, `create` grants are not checked against existing catalog paths, and `ExportManifest.Verify` does not re-check that `create` targets are still absent. These grants are host data in F04; F05 owns staging and will close these.
- **Outside the F04 scope.** No general DAG decomposition, no visual shell, no streaming, and no endpoint registry (F11).
