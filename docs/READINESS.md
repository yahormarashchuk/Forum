# Revision record and implementation readiness

**Disposition.** The owner approved the backlog for phased implementation beginning with F01–F07. The production architecture has been approved. Runtime qualification of both coding clients is still open. A signed-in CLI, a returned patch or an OS feature name does not establish that the full delegation path meets Forum's privacy and recovery requirements.

## What changed

| Earlier proposal | Final implementation contract |
|---|---|
| Hyper-V, disposable guests, guest OS licensing, images, provisioning/boot/teardown, and guest-specific CI | Use independent local Worker processes, explicit staged file copies, qualified native access controls and Job-based lifecycle. Run builds/tests under a separately confined native verifier. No mandatory Windows Sandbox, WSL or Docker |
| Custom coding inference relay, scoped relay tokens and separate provider API-key onboarding | Use installed vendor clients and their supported sign-in. Credentials remain with the provider. No proxy, login emulation, token copying or automatic billing-source switch. Optional primary endpoint authentication is separate |
| One guest-centric qualification gate | Record qualification per OS, binary, account/terms, model, tools, effective permission profile and verifier. Show automatic-after-approval, reviewed packet-only or unavailable |
| Single-agent early demonstration and optional parallel milestone | Exercise each vendor independently in the complete slice. Two disjoint native workers, conflict control and sibling denial are release requirements |
| Cold guest boot budget | Measure local process/staging overhead separately from provider latency. Establish the numerical native startup target from the F07 distribution |
| Proposed architecture choices awaiting general approval | Record accepted decisions and preserve the four projects, compiler, SealedPacket, SQLite/FTS, design, evaluation and milestones. Publication belongs to the implementation handoff. Operator and release inputs remain |

## Evidence register | 14 December 2026

| Observation or source | Established | Not established |
|---|---|---|
| Claude Code 2.1.323 version/help and vendor auth status | Existing first-party claude.ai Team sign-in. Status also succeeded with safe-mode, restricted and no-session-persistence options. Raw account identifiers were not retained | Successful delegated print run, plan-specific billing at limit, actual tool inventory throughout a run or permission to offer every subscription plan in Forum |
| Codex CLI 0.163.0 version/help and login status | Existing ChatGPT sign-in under the current user, exec event/ephemeral options present | Specific plan, remaining allowance, refresh in a different identity, per-tool read confinement or commercial partner entitlement |
| Official one-command MXC probe with managed configuration and workspace permissions | On this executor (OS build 22000) the probe failed before command execution with exit 1 and reported native MXC unavailable | General Windows incompatibility or success of any legacy backend. Eligibility must be retested on each intended Windows build |
| Ordinary same-user child, two temporary directories and one synthetic marker | Child in directory A could read the marker in sibling B. A distinct working directory alone gives no file read boundary | Restricted token/AppContainer access behavior, which must be evaluated using actual qualified tokens |
| Windows Job Object with kill-on-close and one assigned waiting fixture process | Closing the sole handle caused that child to exit within the four-second test timeout | Nesting, descendant breakaway, vendor helper lifecycle, crash recovery or a performance bound. These require additional tests |
| Earlier package and SQLite compatibility checks | Selected net10.0 packages restored together. Windows x64 SQLite 3.54.0 created and populated an FTS5 table | Complete application build, native verifier SDK compatibility or performance measurements |
| Repository and attachment inspection | Local planning package and text briefs present, Forma v0.2 source/screenshots and final logo absent | Visual sign-off or actual protected branch configuration |

Official evidence and version-sensitive limits are recorded beside each claim. [Windows sandbox diagnostic](https://developers.openai.com/codex/windows/) · [Saved login in Codex exec](https://developers.openai.com/codex/noninteractive/) · [Claude headless execution](https://code.claude.com/docs/en/headless) · [Claude subscription accounting](https://support.claude.com/en/articles/15036540-use-the-claude-agent-sdk-with-your-claude-plan) · [Claude Code product terms](https://code.claude.com/docs/en/legal-and-compliance)

## Critical review

1. **Authentication is a deliberate trust exception.** The vendor client needs its own credential context and provider network connection. A same-user launcher cannot guarantee the binary itself cannot read user files. Automatic dispatch requires proof that each model-directed operation is bounded. If strict whole-client protection is requested, a separate verified identity or AppContainer must also support official sign-in. Otherwise the profile stays unavailable.
2. **Reviewed mode has a precise limit.** User review permits deliberate export of a known packet. It cannot certify an unrestricted shell. The packet-only candidate removes model-callable tools and receives a typed candidate as data. It requires its own effective-config proof. The separate verifier still needs native containment.
3. **The build pipeline is as sensitive as coding.** Even a tool-less coder can generate executable MSBuild targets. Receipt, validation, user approval and atomic review-branch publication are separate. A missing verifier blocks integration.
4. **Provider-side charges and retention remain partly outside Forum.** Clarify credit/overage settings and block uncertain charge exposure that the user has not authorized. Record unknown usage honestly. Synthetic captured inputs and OS access evidence do not reveal every byte in a vendor-managed connection.
5. **Parallel correctness has two dimensions.** Scheduler reservations prevent incompatible modifications. Per-attempt OS rights prevent reads between siblings. Both must pass under concurrent load. A cancelled task cannot release another task's resources.
6. **Requirements and performance remain measurable.** Preserve critical semantics and the original paired evaluation. Provisional desktop targets remain p95 2 s cold startup and 100 ms cached conversation switch on the specified hardware. No native launch time or model-quality improvement is claimed.

## Handoff

The approved revision is consolidated in the [repository index](../README.md). Begin the first tranche through [the implementation workflow](../planning/IMPLEMENTATION.md).
