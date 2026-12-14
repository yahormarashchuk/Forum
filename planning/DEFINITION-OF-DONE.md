# Definition of done

Apply the criteria in the individual issue together with these common requirements. Use the actual candidate SHA, relevant platform and provider profile in the evidence.

| Check | Evidence required before closure |
|---|---|
| Scope | The requested behavior works through its intended entry point. The expected artifacts, integration contract, exclusions and external dependencies are accounted for |
| Architecture | Changes respect the four project boundaries, accepted ADRs and runtime authority. Changed public contracts have producer and consumer checks. Material departures require a recorded, approved decision |
| Implementation | The change is reviewable and preserves existing inputs and user work. Failure, cancellation, retry, concurrency, migration and cleanup behavior are addressed where applicable |
| Verification | Applicable build and tests pass on the final candidate. Attach commands or CI run, environment, test scope and observed results. Identify each unexercised path. A mandatory check with no evidence remains pending |
| Security and performance | Required negative *and* positive controls pass. Record measurements for relevant performance claims and separate them from proposed targets. Qualification is tied to a specific native profile |
| Review and integration | Required independent review and branch checks complete. Integrate through a controlled PR or approved research artifact. Record integrated SHA, evidence links and any residual limitations |
| Status | Update the issue to Done and close it only after the above conditions and issue-specific acceptance are satisfied. Reconcile downstream readiness and milestone gates |

For research issues, an exact documented blocker may satisfy a research deliverable where its card permits that disposition. A provider-specific hold or unverified production guarantee remains visible independently. For a milestone, compare all outcomes with its [exit criteria](milestones.json) and [qualification gates](QUALIFICATION.md). Report hold whenever a mandatory release outcome is absent.
