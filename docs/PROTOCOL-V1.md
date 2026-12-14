# Public protocol v1 | SealedPacket

The closed public assignment a Worker receives. Authority for field ownership is the [Task Compiler](TASK-COMPILER.md) "Public fields and authority" table; this page binds it to the implemented contract. Schema: [`src/Protocol/sealed-packet.v1.schema.json`](../src/Protocol/sealed-packet.v1.schema.json). Source: [`src/Protocol/`](../src/Protocol/), compiled into both Forum.Core and Forum.Worker (ADR 001; no fifth project). Private records live only in `Forum.Core.Ledger` and `Forum.Core.Approval`.

## Fields and owners

| Field | Owner | Checks beyond the schema |
|---|---|---|
| `schemaVersion`, `taskId`, `revision`, `expiresAt`, `budgets`, `destination` | Host only | Exactly `1.0`; local ID pattern; revision 1..1,000,000; UTC `yyyy-MM-ddTHH:mm:ssZ`; result ≤ 32 MiB / 256 files / 24 h |
| `category`, `objective`, `authorizedPurpose`, `constraints` | Primary model or user, user-approved | Non-blank. Rejects text a reviewer cannot see or that reorders it: Unicode categories Cc, Cf (bidi controls, zero-width, word joiner, soft hyphen, tag characters), Co, Cs, Cn, Zl, Zp, variation selectors and other default-ignorables, and unpaired surrogates |
| `requirements` | Model with private ledger citations; citations stay private | Unique task-local IDs. Ledger IDs, source spans and messages have no field |
| `interfaces`, `dependencyInputs` | Model proposes; host resolves to approved versions/digests | Interface `source` bytes must be among `inputFiles` (`CONTRACT_MISSING`); digests are `sha256:` + 64 lowercase hex |
| `inputFiles`, `permittedChanges`, `buildRecipeId` | Host derives from independent grants | Safe relative paths: ASCII `[A-Za-z0-9._ -]` segments, none starting with `-` or space or ending with `.` or space, no Windows device names (including `COM0`, `LPT0` and `NUL .ext`). Ordinal-sorted and case-insensitively unique. No path is both a file and a directory. `modify`/`delete` need a preimage input with identical case; `create` must not match an input in any case. Interface sources match inputs exactly |
| `criteria`, `expectedArtifacts`, `completion` | Model drafts, user reviews; host assigns IDs | Unique criterion IDs; distinct evidence and artifact kinds; the verifier owns verdicts |

Attempt identity, CLI version, effective native profile, tool grants, usage mode and verifier recipe are **not** packet fields. They form the host-side `ApprovalBinding` together with the packet digest, destination and expiry.

## Encoding and identity

- Canonical bytes are compact JSON in declaration order. Strings escape only `"`, `\` and U+0000–U+001F; every other character, including non-BMP, is raw UTF-8. This matches `JSON.stringify`, so digests can be checked independently (`tests/Forum.Core.Tests/Fixtures/protocol-v1/generate-vectors.mjs`).
- Packet identity is `sha256:` + hex SHA-256 of the canonical bytes. Decoding rejects anything that does not re-encode to the identical bytes (`NON_CANONICAL`), so a packet round-trips exactly.
- An approval is valid only for the same digest, destination, CLI version, native profile digest, tool-grants digest, usage mode and verifier recipe. It holds from approval until packet expiry, which may be at most 7 days after approval. At dispatch the gate re-checks the ledger, so a traced requirement that has been superseded or reopened since approval invalidates it. Any single-byte change invalidates it.

## Bounds

1 MiB per packet, nesting depth 4, per-field lengths in Unicode scalar values and per-array counts in `ProtocolLimits`. Regular expressions live in `ProtocolPatterns` and end in `\z`; .NET `# Public protocol v1 | SealedPacket

The closed public assignment a Worker receives. Authority for field ownership is the [Task Compiler](TASK-COMPILER.md) "Public fields and authority" table; this page binds it to the implemented contract. Schema: [`src/Protocol/sealed-packet.v1.schema.json`](../src/Protocol/sealed-packet.v1.schema.json). Source: [`src/Protocol/`](../src/Protocol/), compiled into both Forum.Core and Forum.Worker (ADR 001; no fifth project). Private records live only in `Forum.Core.Ledger` and `Forum.Core.Approval`.

## Fields and owners

| Field | Owner | Checks beyond the schema |
|---|---|---|
| `schemaVersion`, `taskId`, `revision`, `expiresAt`, `budgets`, `destination` | Host only | Exactly `1.0`; local ID pattern; revision 1..1,000,000; UTC `yyyy-MM-ddTHH:mm:ssZ`; result ≤ 32 MiB / 256 files / 24 h |
| `category`, `objective`, `authorizedPurpose`, `constraints` | Primary model or user, user-approved | Non-blank. Rejects text a reviewer cannot see or that reorders it: Unicode categories Cc, Cf (bidi controls, zero-width, word joiner, soft hyphen, tag characters), Co, Cs, Cn, Zl, Zp, variation selectors and other default-ignorables, and unpaired surrogates |
| `requirements` | Model with private ledger citations; citations stay private | Unique task-local IDs. Ledger IDs, source spans and messages have no field |
| `interfaces`, `dependencyInputs` | Model proposes; host resolves to approved versions/digests | Interface `source` bytes must be among `inputFiles` (`CONTRACT_MISSING`); digests are `sha256:` + 64 lowercase hex |
| `inputFiles`, `permittedChanges`, `buildRecipeId` | Host derives from independent grants | Safe relative paths: ASCII `[A-Za-z0-9._ -]` segments, none starting with `-` or space or ending with `.` or space, no Windows device names (including `COM0`, `LPT0` and `NUL .ext`). Ordinal-sorted and case-insensitively unique. No path is both a file and a directory. `modify`/`delete` need a preimage input with identical case; `create` must not match an input in any case. Interface sources match inputs exactly |
| `criteria`, `expectedArtifacts`, `completion` | Model drafts, user reviews; host assigns IDs | Unique criterion IDs; distinct evidence and artifact kinds; the verifier owns verdicts |

Attempt identity, CLI version, effective native profile, tool grants, usage mode and verifier recipe are **not** packet fields. They form the host-side `ApprovalBinding` together with the packet digest, destination and expiry.

## Encoding and identity

- Canonical bytes are compact JSON in declaration order. Strings escape only `"`, `\` and U+0000–U+001F; every other character, including non-BMP, is raw UTF-8. This matches `JSON.stringify`, so digests can be checked independently (`tests/Forum.Core.Tests/Fixtures/protocol-v1/generate-vectors.mjs`).
- Packet identity is `sha256:` + hex SHA-256 of the canonical bytes. Decoding rejects anything that does not re-encode to the identical bytes (`NON_CANONICAL`), so a packet round-trips exactly.
- An approval is valid only for the same digest, destination, CLI version, native profile digest, tool-grants digest, usage mode and verifier recipe. It holds from approval until packet expiry, which may be at most 7 days after approval. At dispatch the gate re-checks the ledger, so a traced requirement that has been superseded or reopened since approval invalidates it. Any single-byte change invalidates it.

## Bounds

 would also match before a trailing newline. The schema mirrors lengths, counts, patterns (ECMA-262 form) and integer bounds, and `SchemaParityTests` keeps them equal. The schema is the structural contract and accepts a superset: it allows `2.0` as an integer and checks paths only coarsely. The C# decoder is authoritative for canonical form, path segments, text safety and cross-references. At most 32 diagnostics per result; input-derived tokens in messages are quoted, ASCII-only and truncated to 64 characters.

## Diagnostic codes

Decoding: `PACKET_TOO_LARGE`, `MALFORMED_JSON`, `DEPTH_EXCEEDED`, `UNKNOWN_FIELD`, `PRIVATE_FIELD`, `DUPLICATE_FIELD`, `MISSING_FIELD`, `INVALID_TYPE`, `INVALID_VALUE`, `TOO_LONG`, `TOO_MANY_ITEMS`, `EMPTY_COLLECTION`, `UNSUPPORTED_VERSION`, `UNSAFE_TEXT`, `INVALID_PATH`, `DUPLICATE_ENTRY`, `MANIFEST_ORDER`, `CONTRACT_MISSING`, `CHANGE_CONFLICT`, `BUDGET_EXCEEDED`, `NON_CANONICAL`, `TOO_MANY_DIAGNOSTICS`.

Approval gate: `REQUIREMENT_UNRESOLVED` (a traced critical requirement is not Accepted), `DEPENDENCY_STALE` (traced revision superseded), `REQUIREMENT_UNKNOWN`, `TRACE_CRITERION_MISSING`, `PACKET_EXPIRED`, `APPROVAL_LIFETIME_EXCEEDED` (errors); `UNTRACED_CRITERION` (warning). These are `LedgerDiagnostic`s, a host-only type that names private requirement IDs. They are never protocol `Diagnostic`s and are never relayed to a Worker. The gate is only as complete as the trace links it receives; F04 makes the compiler their owner.

`PRIVATE_FIELD` recognizes common private names (conversation, messages, reasoning, memory, ledger, source spans, Skills, drafts, approvals, credentials). Every other unknown name is `UNKNOWN_FIELD`; both block approval. Neither a closed schema nor a name list can prove that prose is free of paraphrased private facts. Review and the compiler's export checks (F04) remain responsible for that.

## Changing the protocol

Change the C# records, `ProtocolLimits`, the schema and the vector generator together. Regenerate vectors with `node generate-vectors.mjs` in the fixture directory and review the byte diff. A breaking change needs a new major `schemaVersion`; v1 decoders reject it.
