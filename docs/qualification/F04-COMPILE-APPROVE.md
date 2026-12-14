# F04 | Compile and approve one traceable task packet

**Result.** A real keyless self-hosted primary endpoint compiled the synthetic session-renewal request into a private PlanDraft and TaskDraft. C# projected the draft into a canonical SealedPacket, rendered the preview and approved the exact bytes for one destination and context. Changing any byte, the grant, the CLI version, the ledger or the clock afterwards invalidates the approval. The missing-fact case stops before projection with a clarification. Replay of the recorded exchanges runs in CI.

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

1. **Compile.** `TaskCompiler` checks the selected scope against the private ledger first: unknown, unresolved or merely proposed critical/high requirements block (`MISSING_FACT`). It sends one drafting call through the `IChatClient` seam (Microsoft.Extensions.AI.Abstractions). The answer is parsed strictly (closed objects, source-generated JSON). Each citation is checked to exist, be in scope and be exportable for public text. Model-reported missing facts block (`CLARIFICATION_NEEDED`). Every accepted high or critical in-scope requirement must be covered by a criterion (`UNCOVERED_REQUIREMENT`). The result is a private PlanDraft and TaskDraft.
2. **Project.** `PacketProjector` builds a new packet from an explicit allowlist:
   - **Files.** Paths come from `ExportGrant` and the source catalog; content digests from the bytes. Ungranted reads are dropped with a warning; ungranted writes block.
   - **Host-owned fields.** Recipe, destination, budgets, expiry, IDs (`Q#` and `A#`) and trace links come from the host, not the draft.
   - **Critical requirements.** An accepted, exportable, critical in-scope requirement is carried as its user-approved ledger text. Model paraphrases that only restate such requirements are superseded. All other statements, constraints and criteria come from the draft.
   - **Seal.** A literal scan blocks canaries, all rationale, the text of private or out-of-scope requirements and ledger IDs in any public string. The packet is then validated and canonically encoded.
3. **Preview.** `PacketPreview` renders the decoded packet bytes: purpose, destination, digests, every file with size and digest, permitted changes, criteria and budgets ([sample](evidence/f04/f04-golden.preview.md)).
4. **Approve.** `ApprovalGate` binds the packet digest, destination, CLI version, native profile digest, tool-grants digest, usage mode, verifier recipe and expiry. `ExportManifest.Verify` re-hashes the source files before dispatch (`FILE_CHANGED`).
5. **Journal.** `ApprovalJournal` is append-only and hash-chained. It records digests, byte counts, token counts and diagnostic codes for compile, projection, preview and approval. It holds no prompt, packet or file content ([golden](evidence/f04/f04-golden.journal.jsonl)).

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

**Repeatability.** Three live golden runs after the v2 prompt change produced 1,173, 1,079 and 1,079 output tokens. The last two (after newline normalization of the fixture) produced identical bytes. Live and replay produce identical packet bytes and journals.

## Required tests

| Requirement | Test | Result |
|---|---|---|
| Golden case | `GoldenCaseCompilesSealsPreviewsAndApproves` | Pass |
| Critical tenant and expiry behavior survives | `CriticalTenantAndExpiryBehaviorSurvivesIntoThePacket` checks every R17.2 and R18.1 obligation (own tenant, trusted context, untrusted submitted ID, Denied, unchanged; idle and absolute deadlines, 8 hours, 30 minutes, earlier of, Expired, injected UTC clock). `CriticalLedgerTextReplacesALossyParaphraseWhileOtherStatementsStay` covers the projection rule | Pass |
| Private canaries and unrelated SaaS context absent | `ThePacketCarriesNoPrivateOrUnrelatedMaterial` (ledger and config canaries, Northwind/invoice/billing/CSV/admin portal/dunning, every ledger ID and rationale, Billing and Config files), plus four `PrivateMaterialInPublicTextBlocksSealing` cases and the out-of-scope verbatim-text case | Pass |
| Missing fact | `AMissingFactStopsBeforeProjectionWithAClarification` (recorded), `AnUnresolvedSelectedRequirementBlocksRegardlessOfTheModel`, `ModelReportedMissingFactsBlockSealing` | Pass |
| Revoked grant | `ARevokedReadGrantBlocksSealing`, `ARevokedWriteGrantBlocksSealing`, `UngrantedReadsAreDroppedAndUngrantedWritesBlock` | Pass |
| Tamper: changing a byte invalidates approval | `AnyChangeAfterApprovalInvalidatesIt` (one packet byte, narrower grant, other CLI version, expiry, reopened requirement), `ASourceFileChangedAfterSealingIsDetectedBeforeDispatch` | Pass |
| Tokens recorded, bytes distinguished | `TheJournalRecordsPrimaryTokensSeparatelyFromBytesSent` | Pass |
| Replay integrity | `PromptDriftIsRefusedInsteadOfReplayed`, `RecordingsMatchTheCurrentPromptVersion` | Pass |
| Endpoint adapter | `OllamaChatClientTests` (wire format, no auth header, loopback-only cleartext, failure handling) | Pass |

Whole solution: 233 tests, 231 passed and 2 skipped (the live driver without an endpoint). The live driver passed both cases against the endpoint above.

## Findings

1. **Constrained decoding looped under v1.** With the static v1 schema, qwen3:14b produced a correct task section. In the private plan it repeated the full requirement-ID list, including the private R31.4, R32.1 and R40.1, until every `maxItems` cap was reached. The compiler rejected it (24 × `OUT_OF_SCOPE`). v2 narrows the generation schema per request: requirement IDs, read paths and contract names become enums with scope-sized caps, the task is generated before the plan, and the plan is capped. The spec allows a generation schema narrower than the canonical one, and C# still revalidates everything.
2. **Paraphrase can drop a critical rule.** One v2 recording kept tenant ownership but dropped "a submitted tenant ID is untrusted", a trust-boundary rule that pass 2 requires to be preserved. The acceptance test caught it. Critical, exportable ledger text is now projected verbatim, so this no longer depends on model wording. Non-critical paraphrase quality remains model-dependent and belongs to F20's paired evaluation.
3. **Context window.** Ollama's default context here was 4,096 tokens and it truncates silently. The adapter now sends an explicit `num_ctx`, and the live driver fails if a prompt uses more than three quarters of it.
4. **Line endings.** C# raw string literals keep the checkout's line endings, which would change file sizes and the prompt digest. The fixture normalizes file bodies to LF, so replay does not depend on `core.autocrlf`.

## Pending and out of scope

- **Weak model-authored criteria.** Every criterion names `unit-test` evidence. The R18.1 criterion tests only the expired path; the positive extension rule is carried by the projected requirement text. Criterion quality is evaluated in F20; F07 records the early compiler evidence.
- **Synthetic context values.** The approval binding uses synthetic values for CLI version and native profile digest. F05 supplies the real native profile digest, and F06 the live destination inventory and Worker-verifiable ticket.
- **Advisory semantic review only.** A full ledger-to-packet review view (private side by side) is part of the desktop review flow, not this slice.
- **Persistence.** The journal is in memory and serializes to JSON lines. SQLite persistence belongs to the data-model work.
- **Outside the F04 scope.** No general DAG decomposition, no visual shell, no streaming, and no endpoint registry (F11).
