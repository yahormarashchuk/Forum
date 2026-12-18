# Forum engineering handoff

Forum is a Windows-first desktop workspace for planning software with a primary language model and delegating independently verifiable engineering assignments to Claude Code or Codex. The architecture and starting backlog are approved. This repository contains the engineering handoff. F01 creates the buildable solution.

**Start Claude Code in this directory and give it the [master implementation prompt](MASTER-IMPLEMENTATION-PROMPT.md) once.** [CLAUDE.md](CLAUDE.md) is the lead engineer’s operating guide. GitHub tracks delivery once the handoff is installed in its designated repository.

## Documentation index

| Question | Authority |
|---|---|
| What must Forum deliver? | [Product](docs/PRODUCT.md) and [approved decision register](docs/adr/DECISIONS.md) |
| What runs in which process or project? | [Architecture and interfaces](docs/ARCHITECTURE.md) and [technology evidence](docs/TECHNOLOGY.md) |
| How does private intent become an independent assignment? | [Task Compiler](docs/TASK-COMPILER.md) and [delegation protocol with worked exchange](docs/DELEGATION-PROTOCOL.md) |
| Which data and operations can cross the boundary? | [Context isolation and native profile admission](docs/CONTEXT-ISOLATION.md), [threat model](docs/SECURITY.md) and [public protocol v1](docs/PROTOCOL-V1.md) |
| How do models, Skills and local source retrieval work? | [Primary inference](docs/LLM-INTEGRATION.md), [workspace and Skills](docs/WORKSPACE.md) and [coding-agent adapters](docs/CODING-AGENTS.md) |
| What survives a restart and how are changes verified? | [Data model](docs/DATA-MODEL.md) and [durable execution and integration](docs/EXECUTION.md) |
| Which interface is approved? | [Forma v0.2 translation and visual verification](docs/DESIGN.md) and [pending assets](design/README.md) |
| How are engineering quality and performance judged? | [Test lanes](docs/TESTING.md), [compiler evaluation](docs/EVALUATION.md) and [performance measurement](docs/PERFORMANCE.md) |
| Which claims have evidence today? | [Observed baseline](docs/READINESS.md), [open qualification gates](planning/QUALIFICATION.md), [native Windows and CLI sign-in qualification](docs/qualification/F03-NATIVE-WINDOWS.md), [compile-and-approve slice](docs/qualification/F04-COMPILE-APPROVE.md), [native attempt and offline verifier](docs/qualification/F05-NATIVE-ATTEMPT.md), [chat persistence](docs/qualification/F10-CHAT-PERSISTENCE.md), [primary inference endpoints](docs/qualification/F11-PRIMARY-ENDPOINTS.md) and [desktop shell and navigation](docs/qualification/F08-DESKTOP-SHELL.md) |
| What should be built first? | [Roadmap and first-tranche experiment](planning/ROADMAP.md), [backlog index and dependency graph](planning/BACKLOG.md) and [issue specifications](planning/issues.json) |
| How is the solution built, checked and kept consistent? | [Engineering conventions](docs/CONVENTIONS.md) and [third-party notices](THIRD-PARTY-NOTICES.md) |
| How does the lead publish, select work, review and resume? | [GitHub initialization](planning/GITHUB-INITIALIZATION.md), [implementation loop and recovery](planning/IMPLEMENTATION.md), [development workflow](docs/DEVELOPMENT-WORKFLOW.md) and [definition of done](planning/DEFINITION-OF-DONE.md) |

The four project directories under `src/` and the test directory reserve the approved layout. The scripts under `tools/` maintain the planning backlog. Node and GitHub CLI are developer-side publication tools. Forum itself targets .NET 10 LTS.

## Handoff verification

From this repository root, run `node tools/backlog.mjs check` and `node --test tools/backlog.test.mjs`. These checks work offline with Node 22 or later. They validate the manifest and exercise repeat publication, interrupted writes and identity collisions against a fixture. The approved baseline contains 8 milestones, 29 issues, 27 labels and 65 directed dependencies. GitHub publication and live provider qualification take place during implementation.
