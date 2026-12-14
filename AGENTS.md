# Engineering agents working on Forum

The lead engineer coordinates delivery from [CLAUDE.md](CLAUDE.md). Use this file when implementing, reviewing or investigating an assignment inside the Forum development repository.

1. Establish the F-ID, approved scope, branch, expected outcome and authority for edits. Use [the backlog index](planning/BACKLOG.md) and the issue’s specification path to load only the contracts and source needed.
2. Follow the [architecture](docs/ARCHITECTURE.md) and [accepted ADRs](docs/adr/DECISIONS.md). Preserve unrelated changes and data. For boundary work consult the Task Compiler, Delegation Protocol and Context Isolation documents listed in [the index](README.md).
3. Return a bounded diff or review with exact SHA, file locations, reproducible tests, observed behavior and uncertainties. For independent review, concentrate on contract drift, authority, persistence, concurrency, error paths and regression coverage. Identify blocking findings explicitly.
4. The lead owns scheduling, status and integration. Avoid duplicating an active assignment. Additional delegation is appropriate only where the bounded work and its ownership are clear. Keep outputs short and durable. Review other agents’ code as untrusted until verified.
5. Protect private context, credentials and provider sessions. Test with synthetic fixtures. A limitation in one provider or Windows profile must remain visible in qualification evidence. The [definition of done](planning/DEFINITION-OF-DONE.md) applies to all implementations.

These repository instructions apply to engineers building Forum. Do not copy them or broad repository context automatically into tasks executed by Forum.
