# Release qualification and owner decisions

## Release gates

| Gate | Owner / issues | Evidence to close | If unresolved |
|---|---|---|---|
| Signed-in Claude execution | Integration and terms reviewer, F03/F06/F07/F18 | Applicable product terms, account/seat and usage documented, provider-owned sign-in preserved, actual eligible print run, restricted or tool-disabled surface and synthetic confidentiality evidence | Mark Claude profile unavailable or reviewed-only if that class independently passes. No key fallback |
| Signed-in Codex execution | Integration lead, F03/F06/F07/F18 | Actual supported Windows backend, read denials on all model tools and child network denial, saved login/refresh, events, account and usage policy, independent synthetic run | MXC unavailable on current executor. Qualify on supported hardware or test permitted legacy elevated mode separately |
| Native offline verification | Security and execution, F05/F07/F24 | Restricted-token or AppContainer-compatible build/test, credential/IPC/network/sibling denials, positive clean build, authoritative evidence and job cleanup | Preserve quarantined candidate. Integration stays blocked |
| Worker startup and lifecycle | Performance and execution, F05/F07/F22/F27 | Instrument local spans independently of inference, set native budget from measurements, observe process groups through crash and cleanup | No measured native startup claim or process-containment badge |
| Paired compiler quality | Evaluation lead, F20 | Locked gold set and repeated comparisons reach the approved targets with stated uncertainty, publication of all outcomes | Keep review/manual compilation where semantic gate fails |
| Bounded parallelism | Execution, F23/F28 | Two disjoint jobs progress concurrently, sibling reads and overlapping writes/contracts denied, stale base revalidated, CPU/RAM quotas and fairness measured | Hold parallel release gate and expose serial mode during development |
| Visual and release qualification | Design/release, F09/F27/F29 | Obtain Forma v0.2 files and logo, verify screenshot states/DPI, signed clean-machine release, upgrade/restore and notices | Mark exact visual parity, branding and release evidence pending |

An unsupported profile is a functional outcome of the admission rules. It is not a successful live-adapter qualification.


## F01–F07 evidence ledger

In F01 establish the build and architecture checks. F02/F04 must show a private PlanDraft and TaskDraft from a **real primary endpoint**, the accepted canonical SealedPacket and synthetic prohibited-data checks. F03/F05 record provider-owned sign-in under the actual identity, access denials and positive controls on the chosen native backend. F06/F07 demonstrate **live delegation for each vendor**, native verifier build and test, missing-context handling, safe summary to primary and crash/ref-update recovery. Signed-in status and a successful child process are preliminary evidence only.

Before closing the tranche, post a matrix on F07 covering each gate above plus primary integration, live delegation, interruption recovery and Task Compiler quality. For each row name the issue, effective profile, exact SHA, expected/observed result, evidence, and pass/hold/unavailable. Start compiler evaluation with a positive, negative and private-canary case here. The full paired quality gate remains with F20. For a hold, record the missing evidence, next eligible test, owner and disabled product behavior. A documented hold is a research outcome. It cannot certify a shipping feature or release a dependency that needs that feature.

## External inputs

Supply an eligible operator-controlled account and approved allowance for live qualification. Ask for input only if the next meaningful test requires it. Keep raw account identifiers and credentials out of GitHub. Forma v0.2 source, reference screenshots and the final logo are pending for F09. Signing/distribution ownership and any additional deployment encryption requirements belong to release preparation. Development status lives on the relevant GitHub issue.
