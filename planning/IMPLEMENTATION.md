# Implementation loop and session recovery

GitHub Issues are authoritative for current work, the manifests are authoritative for approved scope, and Git commits/CI provide implementation evidence. Resolve the designated repository, default base and integration rules once. Publish the entire starting backlog using [the initializer](GITHUB-INITIALIZATION.md). Start engineering work on the F01–F07 tranche.

## Ready selection

For each open F-ID, inspect its direct blockers in GitHub and the approved [edge list](dependencies.json). Accept a prerequisite only when the necessary producer artifact and reviewed contract are available on the intended base. A closed investigation can leave a provider profile unavailable. If a consumer needs that profile, it stays blocked. Include external inputs on the card. Target F02 and F03 after F01. F04 needs F02, while F05 needs F02 and F03. F06 needs F04 and F05. F07 needs F06. Within the ready set, select the earliest milestone goal, criticality and readiness of its acceptance evidence. Prefer finishing an active bounded change before starting another.

The initial concurrency cap recommended for the development team is two active implementations. For example, F02 and F03 can overlap if one owns the public schema and the other only produces qualification research. F04 and F05 may overlap against a pinned F02 schema when their files, runtime resources and contract ownership are disjoint. A schema revision pauses both consumers for reconciliation. Coordinate shared project files, migrations, CI configuration, limited provider quota and physical test machines. Use isolated feature branches/worktrees as development conveniences. Runtime isolation inside Forum has its own stronger specification.

## GitHub status contract

Use the visible `Workflow state: ...` line in the issue body as the canonical delivery state. Keep the stable hidden F-ID marker and specification sections intact. The lead is the single status writer. Reread the issue before editing and preserve other contributors’ changes. An existing GitHub Project board may mirror these values. No additional labels or board are needed to run the workflow.

| State | Entry evidence | Lead action |
|---|---|---|
| Backlog | Approved item exists | Check direct prerequisites, applicable qualification rows and external inputs |
| Ready | All inputs needed for this increment are available on the designated base | Record producer versions and assign the issue before opening its branch |
| In Progress | Owner, branch, starting SHA and bounded work agreed | Implement and checkpoint material changes. Keep unfinished work on its issue branch |
| In Review | Reviewable PR and evidence attached to exact candidate | Resolve review findings and re-run affected checks after base or candidate changes |
| Done | Definition of done met and accepted change integrated, or agreed research deliverable reviewed and recorded | Mark Done, close the issue with the integration/evidence link and reassess dependent work |

Apply `status:blocked` alongside the current state when progress depends on missing evidence, external input or a failed prerequisite. Record cause, affected capability, owner and next non-destructive test. Use `status:needs-decision` for genuine decisions. Remove exception labels after resolution. A failed implementation remains open. Record a research hold as a completed investigation only when the issue’s acceptance criteria allow it. The associated live qualification stays open. Do not rely on PR auto-close keywords when closure depends on outstanding evidence.

## Review and progress evidence

Use an issue-specific branch such as `issue/F05-native-worker`. Keep the base protected. A small cohesive PR identifies the F-ID and actual issue number, objective, contract changes, commands and results, evidence, remaining limitations and current head SHA. A reviewer's feedback on an earlier SHA needs reevaluation after relevant changes. Verify checks on the final merge candidate, compare the integrated tree or resulting merge SHA and link the receipt. At M0–M7 exits run the milestone suite, including relevant unit, storage, UI, native hardware, security, evaluation and performance lanes. Never mark an unavailable lane as passing.

A useful checkpoint fits in one GitHub comment:

~~~text
F-ID / delivery state / owner
Base SHA / branch / head SHA / PR
Verified outcome, command or CI link, and tested SHA
Remaining criterion or blocker, including profile and external input
Next action and relevant file or artifact
~~~

## Resume after interruption

1. Inspect uncommitted changes, branches, worktrees, remote refs, issues with active states, PRs and check runs. Preserve unrelated work. Search both open and closed issues by F-ID and stable marker.
2. Reconcile publish progress with the initializer. Resolve any ambiguous create response from the server inventory before retrying. Reuse an existing branch/PR and read its latest checkpoint.
3. Compare checkpoint base/head, current target ref, PR state and observed merge receipt. If a merge succeeded before the status update, record the receipt and reconcile the issue. If the branch diverged, refresh the candidate and repeat affected checks. Never replay a merge blindly.
4. Reconcile live test attempts and provider usage before rerunning. Expired sessions, uncertain paid delivery or a stale isolation profile require an explicit disposition. Continue deterministic work that remains authorized.
5. Update GitHub to the observed state, then resume the earliest unfinished eligible outcome. If all work is blocked, report exact required input and existing evidence. The owner does not need to restate the project or assign the next issue.
