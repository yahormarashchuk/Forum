# Approved backlog index

The [issue manifest](issues.json) is the authoritative approved scope. Look up one complete card with `node tools/backlog.mjs show F01`. Live delivery status belongs to GitHub. See the [roadmap](ROADMAP.md) for milestone gates and the [publication runbook](GITHUB-INITIALIZATION.md) for resumable initialization.

| Issue | Outcome | Prerequisites | Priority |
|---|---|---|---|
| F01 · M0 | Establish the Windows build and test baseline | None | high |
| F02 · M0 | Define the private ledger and public packet boundary | F01 | critical |
| F03 · M0 | Qualify native Windows identities and CLI sign-in modes | F01 | critical |
| F04 · M1 | Compile and approve one traceable task packet | F02 | critical |
| F05 · M1 | Stage and supervise a native attempt and restricted verifier | F02, F03 | critical |
| F06 · M1 | Exercise both signed-in CLI adapters on synthetic assignments | F04, F05 | critical |
| F07 · M1 | Prove the full path to a verified review branch | F06 | critical |
| F08 · M2 | Compose the Avalonia shell and navigation | F01 | high |
| F09 · M2 | Reproduce Forma 0.2 and verify DPI behavior | F08 | high |
| F10 · M2 | Persist chats and immutable message branches | F01 | high |
| F11 · M2 | Connect interchangeable primary inference endpoints | F04, F10 | high |
| F12 · M2 | Deliver the complete responsive chat interaction | F08, F10, F11 | high |
| F13 · M3 | Implement source grants and immutable snapshots | F02, F10 | critical |
| F14 · M3 | Index approved sources and build bounded context | F11, F13 | high |
| F15 · M3 | Manage versioned per-chat Skills | F08, F11, F13 | normal |
| F16 · M4 | Compile requirement-led plans and versioned contracts | F04, F14 | critical |
| F17 · M4 | Resolve context sufficiency through reviewed revisions | F07, F13, F16 | critical |
| F18 · M4 | Harden Codex and complete production CLI conformance | F05, F07 | critical |
| F19 · M4 | Expose qualified agent profiles and task inspection | F06, F12, F17, F18 | high |
| F20 · M4 | Benchmark compiled packets against broad-context tasks | F16, F17, F18 | high |
| F21 · M5 | Persist the dependency queue and worker leases | F07, F17 | critical |
| F22 · M5 | Recover safely from interruption and cancellation | F21 | critical |
| F23 · M5 | Ship bounded parallel execution with sibling isolation | F21, F22 | normal |
| F24 · M6 | Verify candidates with independent offline evidence | F07, F17, F22 | critical |
| F25 · M6 | Publish the approved candidate to a local review ref | F22, F24 | critical |
| F26 · M6 | Return evidence and unresolved work to the primary chat | F19, F24, F25 | high |
| F27 · M7 | Meet desktop and worker performance budgets | F09, F12, F14, F22, F23, F26 | high |
| F28 · M7 | Qualify security, recovery and release combinations | F15, F19, F20, F22, F23, F25, F26 | critical |
| F29 · M7 | Package, document and approve the Windows release | F27, F28 | high |

## Dependency graph

Each arrow points from prerequisite to dependent. An external input can hold a task after its issue prerequisites have completed. See each card’s external inputs and the [qualification register](QUALIFICATION.md).

~~~mermaid
flowchart TD
 F01 --> F02
 F01 --> F03
 F02 --> F04
 F02 --> F05
 F03 --> F05
 F04 --> F06
 F05 --> F06
 F06 --> F07
 F01 --> F08
 F08 --> F09
 F01 --> F10
 F04 --> F11
 F10 --> F11
 F08 --> F12
 F10 --> F12
 F11 --> F12
 F02 --> F13
 F10 --> F13
 F11 --> F14
 F13 --> F14
 F08 --> F15
 F11 --> F15
 F13 --> F15
 F04 --> F16
 F14 --> F16
 F07 --> F17
 F13 --> F17
 F16 --> F17
 F05 --> F18
 F07 --> F18
 F06 --> F19
 F12 --> F19
 F17 --> F19
 F18 --> F19
 F16 --> F20
 F17 --> F20
 F18 --> F20
 F07 --> F21
 F17 --> F21
 F21 --> F22
 F21 --> F23
 F22 --> F23
 F07 --> F24
 F17 --> F24
 F22 --> F24
 F22 --> F25
 F24 --> F25
 F19 --> F26
 F24 --> F26
 F25 --> F26
 F09 --> F27
 F12 --> F27
 F14 --> F27
 F22 --> F27
 F23 --> F27
 F26 --> F27
 F15 --> F28
 F19 --> F28
 F20 --> F28
 F22 --> F28
 F23 --> F28
 F25 --> F28
 F26 --> F28
 F27 --> F29
 F28 --> F29
~~~

[Milestone definitions](milestones.json) · [Label taxonomy](labels.json) · [Machine-readable edges](dependencies.json)
