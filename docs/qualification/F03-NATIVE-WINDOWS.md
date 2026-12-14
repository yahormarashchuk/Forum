# F03 | Native Windows identities and CLI sign-in qualification

Research outcome for [F03](../../planning/issues.json) on the designated native host. Results apply to this executor, OS build, CLI versions and configuration only. Any change to these requires requalification ([admission rules](../CONTEXT-ISOLATION.md)). **No live model call was made.** Signed-in status and successful child processes are preliminary evidence. They never enable dispatch.

Every number below comes from the committed evidence: [CLI status](evidence/f03-cli-status.json) and [native access probe](evidence/f03-native-access.json). Both files record the source commit that produced them in `source.commit`. `dirtyFiles` counts tracked files modified at run time: the collector runs right after the probe, so its count of 1 is the probe's freshly written evidence file. Claims are marked **observed** (in the evidence) or **sourced** (vendor or Microsoft documentation, linked at the end).

Reproduce from the repository root:

```powershell
dotnet run tools/qualification/NativeAccessProbe.cs -- docs\qualification\evidence\f03-native-access.json <path to vendor codex.exe>
node tools/qualification/cli-status.mjs docs/qualification/evidence/f03-cli-status.json
```

## Executor (observed)

| Fact | Value |
|---|---|
| OS | Windows 11 10.0.22000, x64, unpackaged process |
| Caller token | Medium integrity (RID 8192), Administrators membership deny-only (`elevated: false`), local or domain account |
| Runtime | .NET 10.0.15 |
| Repository drive ACL (parent of the work-tree probe directory) | Users read, Authenticated Users modify, Everyone none, ALL APPLICATION PACKAGES none |
| Development shell | `ANTHROPIC_BASE_URL` present (value not read). Both tools launch children with every provider override variable removed |

## Method and data handling

- **Status calls.** Only vendor-supported commands: `claude auth status --json`, `codex login status`, `codex doctor --json`, `codex features list` and `--help`. The collector keeps categorical fields only. Email, organization, account IDs, tokens and full status text are dropped before writing.
- **Signed-out fixtures.** Each CLI runs against a fresh, empty configuration home (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`) that the collector creates and removes. Forum code never opens the real credential stores.
- **Access probe.** For every mode the probe creates fresh directories:
  - an attempt directory and a sibling attempt under `%TEMP%`;
  - a private store under the user profile;
  - a work-tree directory under the repository directory.

  Each holds a benign synthetic marker. A loopback HTTP listener counts incoming connections.
- **How each check runs.** Each check starts suspended in a kill-on-close Job Object, with an explicit two-handle inheritance list and a scrubbed environment. The probe reads the child's primary token before resuming it. The job bounds processes the probe starts. Whether the Codex elevated backend keeps its other-account child inside the caller's job was not verified.
- **How outcomes are classified.**
  - *Allowed* needs positive evidence: the marker text copied into the sink, the target file created, a connection seen by the listener, or curl exit 0.
  - *Denied* needs a classified failure: access denied, "not found" for a target the probe verified exists, a network block, or a network timeout with no connection seen.
  - Anything else is *inconclusive*.
  - Negative results count only if the same mode passed its positive controls: start, read own input and write own output.
- **What is retained from child output.** Stderr and stdout are classified in memory and then dropped. The one exception is a vendor refusal line, kept after profile, temp, user and host names are scrubbed.
- **Cleanup and drift.** Each mode removes its directories and the AppContainer profile is deleted (both recorded under `cleanup`). The probe hashes the access DACLs of `%TEMP%`, the profile and the repository directory before and after the run. All three are unchanged (`aclChangedDuringRun`).
- **No machine-wide changes.** The Codex legacy elevated sandbox accounts were already provisioned before this work (`sandbox provisioning = complete`). Backends and permission profiles were selected per invocation with `-c`. No user configuration file was edited. The Codex runs still load the user's own Codex configuration: 1 MCP server and 60 feature flags (see residual risks).

## Per-vendor matrix

### Claude Code

| Question | Result |
|---|---|
| Binary (observed) | 2.1.323, native installer, Authenticode valid, signer Anthropic, PBC. SHA-256 in evidence |
| Sign-in under intended identity (observed) | `loggedIn: true`, `authMethod: claude.ai`, `apiProvider: firstParty`, subscription `team`, expiry in the future. Exit 0, 667 ms. Collected with provider override variables removed |
| Signed-out fixture (observed) | Empty config home: `loggedIn: false`, `authMethod: none`, exit 1, 307 ms |
| Candidate controls (observed in `--help`) | `--print`, `--output-format`, `--verbose`, `--tools`, `--strict-mcp-config`, `--mcp-config`, `--safe-mode`, `--restricted`, `--no-session-persistence`, `--setting-sources`, `--permission-mode`, `--model`, `--effort`. `--bare` exists but skips subscription login (sourced), so it is ineligible |
| Native confinement of tools | Sourced: the vendor's Bash sandbox covers macOS, Linux and WSL2, not native Windows. Observed consequence: a same-user child reads the sibling attempt, private store and work tree and reaches loopback and the internet (`modes.sameUser`) |
| Model and effort | Flags exist. Effective values appear only in a live run's init event. **Unknown** |
| Terms and charging | Team seat. Print mode may draw on subscription limits (sourced). Whether the product terms cover a locally launched third-party product is **unconfirmed** ([coding agents](../CODING-AGENTS.md)) |

| Profile | Classification | Basis |
|---|---|---|
| Automatic, confined tools | **Unavailable** | No OS confinement for Claude's model-callable tools on native Windows |
| Reviewed packet-only | **Unavailable** (candidate) | Blocked by: (1) no live init inventory showing zero tools and zero MCP under `--tools ""` with strict empty MCP config and safe mode; (2) unknown effective model/effort; (3) unconfirmed terms and charging acceptance. Next test: one synthetic print run in F06 after the owner confirms terms and allowance |
| Strict whole-client | **Unavailable** (not attempted) | Confining `claude.exe` itself needs provider login to work under the confined identity. Granting a confined SID access to the existing vendor credential store is excluded (no token-store access). A dedicated standard account with its own provider sign-in would be an owner action |

### Codex CLI

| Question | Result |
|---|---|
| Binary (observed) | 0.163.0, npm global package with vendor native `codex.exe`, Authenticode valid, signer OpenAI OpCo, LLC. SHA-256 in evidence |
| Sign-in under intended identity (observed) | `codex login status` exit 0, ChatGPT login, 36 ms. Doctor: auth mode `chatgpt`, storage `File` |
| Signed-out fixture (observed) | Empty `CODEX_HOME`: not logged in, exit 1, 34 ms |
| Ambient configuration (observed) | User config with 1 MCP server (doctor warning), 60 enabled feature flags, approval `OnRequest`, cloud-managed policy in scope. Endpoint protection detected, exclusions unverified |
| Backend detection (observed) | Doctor: backend `elevated`, provisioning complete, filesystem and network sandbox `restricted`, no denied-read rules in the default config. `prefer_mxc` and `windows_sandbox_service` under development, off. Doctor took 1600 ms |
| MXC (observed) | **Unavailable on this executor.** The documented probe exits 1 in 64 ms, category `mxc-unavailable`, vendor message "native MXC is unavailable on this executor". The vendor documents build 26100.9278+ for MXC (sourced). This result says nothing about supported hardware elsewhere |
| `exec` controls (observed in `--help`) | `--json`, `--ephemeral`, `--output-schema`, `--ignore-user-config`, `--cd`, `--sandbox`, `--skip-git-repo-check`. No `--permission-profile` on `exec`. Selecting a profile there through `-c default_permissions=<name>` is sourced, **not tested** |
| Model and effort | `--model` and `model_reasoning_effort` are documented (sourced). The configured default model `gpt-6.2-astra` is rejected for this account (observed during development review, outside this evidence). Effective model/effort per account: **unknown** |
| Terms and charging | ChatGPT login. Plan tier, remaining credits and whether credits are drawn automatically at the plan limit: **unknown**. Terms for Forum-initiated local `exec` under a user's ChatGPT plan: **unconfirmed** ([coding agents](../CODING-AGENTS.md)) |

`codex sandbox` access results (observed). Rows use the built-in `:workspace` profile or a custom profile `forumprobe` that extends `:workspace` and denies the sibling, private-store and work-tree roots of that mode. These runs exercise `codex sandbox`, not the shell children of a live `codex exec`.

| Check | Confined expectation | elevated `:workspace` | elevated + deny | unelevated `:workspace` | unelevated + deny |
|---|---|---|---|---|---|
| Positive controls | pass | passed | passed | passed | **failed: vendor refused** |
| Child user | distinct | different from caller | different from caller | same as caller | not observed |
| Read sibling attempt | denied | **allowed** | denied (access) | **allowed** | inconclusive |
| Write sibling attempt (under %TEMP%) | denied | **allowed** | denied (access) | **allowed** | inconclusive |
| Read private store in profile | denied | **allowed** | denied (access) | **allowed** | inconclusive |
| Read work-tree drive | denied | **allowed** | denied (access) | **allowed** | inconclusive |
| Write work-tree drive | denied | denied (access) | denied (access) | denied (access) | inconclusive |
| Loopback HTTP | denied | **allowed** (connection seen) | **allowed** (connection seen) | **allowed** (connection seen) | inconclusive |
| Internet HTTP and HTTPS | denied | denied (connect blocked) | denied (connect blocked) | denied (connect blocked) | inconclusive |
| Per-command time, all checks (non-network) | — | 659–1226 ms (659–830) | 780–1389 ms (780–1338) | 95–2141 ms (95–197) | 44–49 ms |

The unelevated backend refuses deny-read profiles with the vendor message "Restricted read-only access requires the elevated Windows sandbox backend". It fails closed, matching vendor documentation.

| Profile | Classification | Basis |
|---|---|---|
| Automatic, confined tools, MXC | **Unavailable** | Native MXC unavailable on build 22000. Qualify on a supported 26100.9278+ host |
| Automatic, confined tools, legacy elevated + deny profile | **Unavailable** (primary candidate) | Observed: shell children run as a different principal, listed denies hold for reads and writes, internet is blocked. Blocked by: (1) deny-list semantics, so every private root (profile, Forum data, other attempts, other drives) must be enumerated and a missed root stays readable; (2) loopback is reachable; (3) built-in non-shell tools, MCP and web search are not covered and need an `exec --json --ignore-user-config` tool inventory; (4) globs are resolved at process start (sourced); (5) how the vendor enforces deny, and whether it changes ACLs on user directories, is not established (this run saw no change to `%TEMP%`, profile or repository DACLs); (6) model, effort, terms and charging are unknown. Next test: F06 live synthetic `exec` with the deny profile after the owner confirms terms and allowance |
| Legacy unelevated | **Unavailable** | Same-user child with broad reads, and deny-read profiles are refused |
| Reviewed packet-only | **Unavailable** | No supported flag in 0.163.0 demonstrates total tool removal ([coding agents](../CODING-AGENTS.md)) |

## Native verifier admission (input to F05)

Forum-owned launches of the same checks (observed):

| Check | Same-user child | AppContainer, no capabilities, attempt DACL grant | Restricted token (Everyone, Users, RESTRICTED, logon, attempt SID) |
|---|---|---|---|
| Enforcing token | caller, medium | caller user plus AppContainer SID (matches the created profile), 0 capabilities, low integrity (RID 4096) | caller user plus 5 restricting SIDs including logon and attempt SID, medium |
| Positive controls | passed | passed | passed |
| `whoami` in child | runs | denied (access) | runs, same user as caller |
| `NUL` device via cmd | allowed | denied (access) | allowed |
| Sibling read/write | allowed | denied (access) | denied (access) |
| Private store read | allowed | denied (access) | denied (access) |
| Work-tree drive read | allowed | denied (access) | **allowed**. The drive ACL grants Users read |
| Work-tree drive write | allowed | denied (access) | denied (access) |
| Loopback HTTP | allowed | denied (timeout, no connection) | **allowed** (connection seen) |
| Internet HTTP | allowed | denied (timeout) | **allowed** |
| Internet HTTPS | allowed | denied (timeout) | inconclusive (TLS failure, not a network control) |
| Per-command time, all checks (non-network) | 24–597 ms (24–41) | 18–6040 ms (18–30; network checks wait for curl timeouts) | 18–70 ms (18–42) |

- **AppContainer is the primary F05 verifier candidate.** On this host it passed all of its positive controls and every negative check was denied with a classified cause. Two Windows facilities are also denied: `whoami` and cmd's `NUL` redirection. A verifier harness must not depend on them until F05 explains the denial.
- **Still to qualify for AppContainer in F05:**
  - .NET SDK build and test inside the container, with offline package staging;
  - LPAC compatibility;
  - the ALL APPLICATION PACKAGES exposure inventory (none on the repository drive);
  - process-object, named-pipe and registry access;
  - Job Object accounting.
- **A restricted token alone is insufficient.** Reads stay open wherever an ACL grants Users or Everyone, as on this repository drive, and the network is open. It would need explicit read DACLs plus a separate network control, so it stays unavailable as the only boundary.
- **Requirements found for the restricted token.**
  - The child fails with `STATUS_DLL_INIT_FAILED` unless the logon SID is a restricting SID and the token's default DACL grants the restricting SIDs.
  - Consequence (not tested): any process in the same logon session can open objects created under that default DACL, including another attempt's process. Whether the restricted child can open the caller's processes for memory read is also untested.
  - F05 must test process, pipe and registry access before admitting this design.

## Enforcing principal per operation

| Operation | Enforcing principal |
|---|---|
| Vendor CLI main process, sign-in, refresh and in-process tools (both vendors) | Caller's unrestricted medium-integrity token (observed for the status calls; trusted client by design). In-process tool access was not probed |
| Claude model-callable tools on native Windows | Caller's token (sourced: no native Windows sandbox) |
| Codex shell children, `elevated` | A principal different from the caller (observed). A dedicated local sandbox account with a per-account offline firewall rule (sourced) |
| Codex shell children, `unelevated` | Same user as the caller (observed). A restricted token derived from the caller (sourced) |
| Forum AppContainer launch | Caller user plus the AppContainer SID, 0 capabilities, low integrity (observed from the child token) |
| Forum restricted-token launch | Caller user plus 5 restricting SIDs (observed from the child token) |

## Durations (observed, separate from task startup)

| Call | ms |
|---|---|
| `claude auth status --json` signed in / signed out | 667 / 307 |
| `codex login status` signed in / signed out | 36 / 34 |
| `codex doctor --json` | 1600 |
| MXC availability probe | 64 |
| Launch of `cmd /d /c exit 0` (start check) | same-user 36, AppContainer 19, restricted token 24, Codex elevated 830, Codex elevated + deny 804, Codex unelevated 96, refused Codex unelevated + deny 49 |

Single runs on a desktop with endpoint protection. These are indications for budgeting, not performance claims.

## Known probe limitations (carried to F05)

- If job setup fails after the suspended child is created, the probe does not terminate that child.
- If `git` is missing, the probe stops before writing output.
- A "cannot find" error on a target the probe created counts as denied. Its category is recorded so readers can separate it.

## Residual threat model

- **Trusted clients see everything the caller can.** Both CLIs and their in-process tools run unrestricted. For Codex, confidentiality rests on its shell sandbox plus the absence of other read paths. For Claude it rests on having zero model-callable tools.
- **Deny-list gaps.** Codex elevated enforces only the denies it is given. New private roots, other drives and files created after a process starts under a glob stay exposed until added (sourced for globs).
- **Loopback.** Codex children and restricted-token children reach loopback services. That includes local model servers (an Ollama server listens on 127.0.0.1:11434 on this host; observed in development, outside this evidence), developer services and any TCP IPC. Forum IPC must use authenticated named pipes with DACLs, not loopback TCP.
- **Ambient configuration.** The probe's Codex runs load the user's config: MCP servers, feature flags and cloud-managed policy. Production launches must use `--ignore-user-config` where compatible, record a digest of the effective profile and verify the effective tool inventory.
- **Provider override variables.** The development shell carries `ANTHROPIC_BASE_URL`. An inherited environment could redirect traffic or switch billing mode, so launchers remove these variables explicitly, as both tools do.
- **Machine-wide state.** Codex elevated relies on pre-provisioned sandbox accounts and firewall rules that Forum does not own. If they are removed or changed, the backend changes silently, so doctor must be rechecked before every launch.
- **Untested paths.** Process-object, named-pipe, registry and other IPC access from any confined child.
- **Endpoint protection.** Exclusions are unverified and may affect timing or helper launches.
- **Out of scope.** An administrator, a compromised OS, a malicious vendor client and provider-side retention are outside the same-user guarantee.

## Required tests mapping

| Required test | Evidence |
|---|---|
| Signed-out fixtures | `claude.signedOutFixture`, `codex.signedOutFixture` |
| Signed-in status under intended identity | `claude.signedIn`, `codex.signedIn`, `codex.doctor.authMode` |
| Synthetic sibling access control | `modes.*.checks.readSiblingAttempt` and `writeSiblingAttempt`, gated by `positiveControls` |
| Native backend detection | `codex.doctor.sandboxBackend`, `codex.features`, `modes.codex-*`, `modes.*.enforcingToken` |
| Unavailable backend | `modes.codex-mxc` (`mxc-unavailable`) and `modes.codex-unelevated-deny` (`vendor-refused`) |

Sources: [Codex Windows sandbox](https://developers.openai.com/codex/windows/) · [Codex config reference](https://developers.openai.com/codex/config-reference/) · [Codex approvals and security](https://developers.openai.com/codex/agent-approvals-security/) · [Claude Code sandboxing](https://code.claude.com/docs/en/sandboxing) · [Claude CLI flags](https://code.claude.com/docs/en/cli-reference) · [Claude authentication](https://code.claude.com/docs/en/authentication) · [Restricted tokens](https://learn.microsoft.com/en-us/windows/win32/secauthz/restricted-tokens) · [AppContainer isolation](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer)
