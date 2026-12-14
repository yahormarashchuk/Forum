# Product assessment

## The user journey that determines viability

A developer opens a project chat, chooses a local or remote primary model, attaches an approved folder, and asks for a change. The primary model proposes requirements and a plan. The user can correct a requirement, inspect the exact technical packet and its destination, and delegate one issue. Forum shows progress and separate evidence for artifact receipt, build, tests, acceptance and integration. The developer can keep working in a different chat while the agent runs. A failed or declined assignment remains inspectable.

Three sources of truth have different owners. The user owns intent, destination permissions and integration approval. The primary model proposes semantic decisions and explains outcomes. The application owns the ledger, filesystem grants, revision numbers, task state and evidence. A model change does not change any grant. Provider independence means common outcomes with visible capability differences. A weak model can be a good chat endpoint and an unsuitable unattended compiler.

## First supported product

| Surface | Release commitment | Later or conditional |
|---|---|---|
| Desktop | Windows x64, single interactive user, light/dark shell, keyboard navigation, paged local chat, streaming, edit/regenerate as branches, task and Settings views | macOS/Linux packaging after separate isolation backends pass |
| Primary | Configurable OpenAI-compatible Chat Completions and native Ollama, local or HTTPS self-hosted, manual editing of proposals | Training, provider-specific reasoning UI, model marketplace |
| Knowledge | Selected chat Skills, user-picked source roots/files, lexical and path search, cited excerpts, pinned requirements and decisions | Embeddings or Roslyn semantic graph after retrieval misses are measured |
| Delegation | Both named adapters qualified independently, bounded parallel workers, exact packet preview, explicit grants, narrow clarification and reviewed result | Additional profiles after separate qualification |
| Integration | First supported reference workflow is a local clean Git repository with a reproducible .NET build/test recipe. Allow discussion and read-only planning of other workspaces | Additional toolchains and existing dirty checkout integration after equivalent evidence |
| Distribution | Desktop remains usable offline with a local primary endpoint. External agent operation depends on supported worker, authentication and provider connectivity | Cloud sync, enterprise multi-user administration, model behavior management, distributed scheduling |

A release candidate may qualify chat and planning separately from delegated execution. Count the complete Forum 1.0 objective as met only after both coding adapters and approved integration pass on the supported host profile.

## Architectural review and triage

| Risk or assumption | Consequence | Action, timing and falsification test |
|---|---|---|
| A task can be compiled by removing all business language | Tenant ownership or retention rules disappear from an otherwise valid contract | Solve now. Require security/purpose fields, private requirement links and acceptance witnesses. Omit tenant scope in a seeded test and block dispatch |
| Independent tasks imply independent files | Public API changes break consumers without any path overlap | Solve now. Assign contract owner, version and consumer edges. Run consumer fixtures against the integrated base |
| Primary model can grade its own work | Persuasive output masks an untested requirement | Solve now. Deterministic evidence gates, held-out tests and independent human review of semantic claims |
| New CLI process or worktree hides other files | Same-user reads, inherited hooks, Git objects and auth stores leak context | Prototype first. Verify actual model-callable file reads, OS token rights, network restrictions and native child cleanup |
| Existing CLI login implies safe automated execution | Product terms, native restrictions and included usage vary by provider and account | Qualify both independently. Expose automatic, explicitly reviewed or unavailable modes |
| Same-user execution hides private state | A normal account may read both DB and staging even in different directories | Restrict untrusted processes and verify every model-callable tool. Document trusted CLI residual access |
| A small model reliably handles a large plan | Contradictions, excessive splits, invented symbols, invalid JSON and stalled repair loops | Prototype first. Keep edited drafts, finite repair limits, model-by-model evals, and manual task completion |
| More agents improve throughput | GPU contention, provider rate limits, file conflicts, larger review backlog | Implement serial scheduling first and then qualify two independent native processes with distinct rights, path and contract reservations |
| SQLite async APIs protect UI responsiveness | Synchronous IO, writer stalls or long readers grow the WAL | Solve now. Database worker, page reads, one writer, checkpoint monitoring and fault tests |
| Markdown chat is inexpensive | Token updates trigger layout/reparse of the whole transcript | Prototype a long conversation; virtualize, batch and finalize immutable blocks |
| Passing unit tests proves safe integration | Agent can edit tests/build scripts or introduce dependency behavior | Solve now. Offline clean verifier, immutable external tests and explicit approval for target tree |
| External tools are a one-time integration | Flag drift, authentication changes, native dependency notices and Windows sandbox changes accrue ongoing cost | Maintain a compatibility matrix, binary/profile fingerprints, fixture replays and pinned release lanes with an owner |
| Semantic retrieval and autonomous planning are needed on day one | Indexing complexity and variable costs obscure a basic usability failure | Defer. Track retrieval misses and first-attempt success before expanding |

Success means users can understand what leaves their device, correct a bad spec before spending a run, and recover from failure without losing work. Track task outcomes and costs locally. Collection of telemetry outside the device requires its own user decision.
