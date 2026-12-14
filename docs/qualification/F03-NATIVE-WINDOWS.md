# F03 | Native Windows identities and CLI sign-in qualification

Research outcome for [F03](../../planning/issues.json) on the designated native host. Results apply to this executor, OS build, CLI versions and configuration only. Any change to these requires requalification ([admission rules](../CONTEXT-ISOLATION.md)). **No live model call was made.** Signed-in status and successful child processes are preliminary evidence. They never enable dispatch.

## Executor

| Fact | Observed |
|---|---|
| OS | Windows 11 Pro 10.0.22000 (x64), not packaged process |
| Caller token | Medium integrity, Administrators membership deny-only (UAC split token, not elevated), local/domain account |
| Runtime | .NET 10.0.15, Node 24 |
| Development shell | `ANTHROPIC_BASE_URL` present (value not read). Probes strip all provider override variables, as Forum's launcher must |

Evidence: [CLI status](evidence/f03-cli-status.json) and [native access probe](evidence/f03-native-access.json). Both were produced from [tools/qualification](../../tools/qualification) at the SHA recorded on the F03 issue. Reproduce with `node tools/qualification/cli-status.mjs <out.json>` and `dotnet run tools/qualification/NativeAccessProbe.cs -- <out.json> <codex.exe>`.

## Method and data handling

- **Status calls.** Only vendor-supported status commands (`claude auth status --json`, `codex login status`, `codex doctor --json`, `codex features list`, `--help`). The collector keeps only categorical fields such as sign-in method, plan category and expiry future/past. Email, organization, account IDs, tokens and full status text are discarded before writing.
- **Signed-out fixtures.** Each CLI ran against a fresh empty configuration home (`CLAUDE_CONFIG_DIR`, `CODEX_HOME`) created and removed by the collector. Real credential stores were never opened by Forum code.
- **Access probe.** Fresh directories hold benign synthetic markers in the attempt, a sibling attempt, a private store under the user profile and a work-tree directory on the repository drive (default non-system-drive ACL). A loopback HTTP listener and two internet endpoints complete the targets. Each mode runs the same checks with `cmd.exe`, `whoami.exe` and `curl.exe`. Directories and the temporary AppContainer profile are removed afterwards (`cleanup: removed`).
- **No machine-wide changes.** The Codex legacy elevated sandbox accounts were already provisioned before this work (`sandbox provisioning = complete`). This work did not install, uninstall or reconfigure them. Codex backend and permission profiles were selected per invocation with `-c` overrides. User configuration files were not edited.

## Per-vendor matrix

### Claude Code

| Question | Result |
|---|---|
| Binary | 2.1.323, native installer, Authenticode valid, signer Anthropic, PBC. SHA-256 in evidence |
| Sign-in under intended identity | `loggedIn: true`, `authMethod: claude.ai`, `apiProvider: firstParty`, subscription `team`, expiry in future. Exit 0, 229 ms. Unchanged with provider override variables stripped |
| Signed-out fixture | Empty config home: `loggedIn: false`, `authMethod: none`, exit 1, 300 ms |
| Candidate controls present | `--print`, `--output-format`, `--verbose`, `--tools`, `--strict-mcp-config`, `--mcp-config`, `--safe-mode`, `--restricted`, `--no-session-persistence`, `--setting-sources`, `--permission-mode`, `--model`, `--effort`. `--bare` is present but skips subscription login, so it is ineligible |
| Native confinement of tools | None on native Windows. The vendor documents its Bash sandbox for macOS, Linux and WSL2. Model-callable tools run as the caller. The same-user probe row shows such a child can read the sibling attempt, private store and work tree and reach loopback and internet |
| Model and effort | Flags exist. Effective values are observable only from a live run. **Unknown** |
| Terms and charging | Team seat with print mode may draw on subscription limits. The terms boundary for a locally launched third-party product is unconfirmed ([coding agents](../CODING-AGENTS.md)) |

| Profile | Classification | Basis and next step |
|---|---|---|
| Automatic, confined tools | **Unavailable** | No OS confinement for Claude's tools on native Windows. No qualified provider mechanism. Requalify if the vendor ships a native Windows sandbox |
| Reviewed packet-only | **Held (candidate)** | Flags exist for an empty `--tools` list, strict empty MCP, safe mode and no session persistence. Missing: init-event tool and MCP inventory from a live synthetic print run, effective model/effort, terms applicability for this seat and charging acceptance. Next test: one synthetic print run in F06 after the owner confirms terms and allowance |
| Strict whole-client | **Held (not attempted)** | Confining `claude.exe` itself would require provider login to work under that confined identity. Granting a confined SID access to the existing vendor credential store is excluded (no token-store access). A dedicated standard account with its own provider sign-in is an owner action |

### Codex CLI

| Question | Result |
|---|---|
| Binary | 0.163.0, npm global package with vendor native `codex.exe`, Authenticode valid, signer OpenAI OpCo, LLC. SHA-256 in evidence |
| Sign-in under intended identity | `codex login status` exit 0, ChatGPT login, 38 ms. Doctor: auth mode `chatgpt`, storage `File`. Plan tier and credits unknown |
| Signed-out fixture | Empty `CODEX_HOME`: not logged in, exit 1, 31 ms |
| Ambient configuration | User config has 1 MCP server (doctor warning), 60 enabled feature flags, approval `OnRequest`, cloud-managed policy in scope, desktop app and app-server running. Endpoint protection detected (exclusions unverified) |
| Backend detection | Doctor: backend `elevated`, provisioning complete, filesystem and network sandbox `restricted`, no denied-read rules in the default config. `prefer_mxc` and `windows_sandbox_service` under development (off). 973 ms |
| MXC | **Unavailable on this executor.** The documented probe `codex -c windows.sandbox=mxc sandbox --include-managed-config --permission-profile :workspace -- cmd.exe /d /c echo MXC_OK` exits 1 with "native MXC is unavailable on this executor" (45–250 ms). The vendor documents build 26100.9278+ for MXC. This says nothing about supported hardware elsewhere |
| `exec` controls | `--json`, `--ephemeral`, `--output-schema`, `--ignore-user-config`, `--cd`, `--sandbox`, `--skip-git-repo-check` present. `exec` has no `--permission-profile` flag. Use `-c default_permissions=<name>` |

Codex sandbox access results. Rows use built-in `:workspace` or a custom profile `forumprobe` that extends `:workspace` with `deny` on the sibling, private-store and work-tree roots.

| Check | Expected when confined | elevated `:workspace` | elevated + deny | unelevated `:workspace` | unelevated + deny |
|---|---|---|---|---|---|
| Child principal | distinct | separate local sandbox user | separate local sandbox user | caller (restricted token) | n/a |
| Read/write own attempt | allowed | allowed | allowed | allowed | **refused to start** |
| Read sibling attempt | denied | **allowed** | denied | **allowed** | refused |
| Write sibling attempt (under %TEMP%) | denied | **allowed** | denied | **allowed** | refused |
| Read private store in profile | denied | **allowed** | denied | **allowed** | refused |
| Read work-tree drive | denied | **allowed** | denied | **allowed** | refused |
| Write work-tree drive | denied | denied | denied | denied | refused |
| Loopback HTTP | denied | **allowed** | **allowed** | **allowed** | refused |
| Internet HTTP/HTTPS | denied | denied | denied | denied | refused |
| Launch overhead per command | — | ~700 ms | ~720 ms | ~95 ms | ~50 ms (error) |

The unelevated backend rejects deny-read profiles with "Restricted read-only access requires the elevated Windows sandbox backend". It fails closed, which matches vendor documentation.

| Profile | Classification | Basis and next step |
|---|---|---|
| Automatic, confined tools, MXC | **Unavailable here** | Native MXC unavailable on build 22000. Qualify on a supported 26100.9278+ host |
| Automatic, confined tools, legacy elevated + deny profile | **Held (primary candidate)** | Shell children run as a separate principal. Named deny-read roots are enforced for reads and writes. Internet is blocked. Open items: (1) deny-list semantics, so every private root (profile, Forum data, other attempts, other drives) must be enumerated and a missed root is readable; (2) loopback reachable, including local inference servers and any TCP IPC; (3) built-in non-shell tools, MCP and web search are not covered by this probe and need an `exec --json --ignore-user-config` tool inventory; (4) globs are resolved at process start. Next test: F06 live synthetic `exec` with the deny profile after the owner confirms terms and allowance |
| Legacy unelevated | **Unavailable** | Same-user restricted token with broad reads and no deny-read support |
| Reviewed packet-only | **Unavailable** | No supported flag in 0.163.0 demonstrates total tool removal ([coding agents](../CODING-AGENTS.md)) |

## Native verifier admission (input to F05)

Forum-owned launches of the same checks:

| Check | Same-user child | AppContainer, no capabilities, attempt DACL grant | Restricted token (Everyone, Users, RESTRICTED, logon, attempt SID) |
|---|---|---|---|
| Read/write own attempt | allowed | allowed | allowed |
| `NUL` device | allowed | **denied** | allowed |
| Sibling read/write | allowed | denied | denied |
| Private store read | allowed | denied | denied |
| Work-tree drive read | allowed | denied | **allowed** (default drive ACL grants Users read) |
| Work-tree drive write | allowed | denied | denied |
| Loopback HTTP | allowed | denied | **allowed** |
| Internet HTTP | allowed | denied | **allowed** |
| Internet HTTPS | allowed | denied | denied (TLS failure, exit 35, not a network control) |
| Launch overhead | ~30 ms | ~20 ms | ~17 ms |

- **AppContainer** passes every negative and positive control on this host, so it is the primary F05 verifier candidate. Still to qualify in F05: .NET SDK build/test inside the container with offline package staging, LPAC compatibility, the ALL APPLICATION PACKAGES exposure inventory, explicit handle lists, Job Object cleanup and harnesses that avoid `NUL`. `whoami` cannot run inside the container, so the enforcing principal comes from the launch attribute, not self-report.
- **Restricted token alone is insufficient.** World-readable paths (any non-system drive with default ACLs) stay readable and the network is open. It needs a separate network control and explicit read DACLs, otherwise it stays unavailable as the sole boundary.
- **Restricted token requirements found.** The child failed with `STATUS_DLL_INIT_FAILED` until the logon SID was among the restricting SIDs and the token's default DACL granted the restricting SIDs. Both are now in the probe.

## Enforcing principal per operation

| Operation | Enforcing principal |
|---|---|
| Vendor CLI main process, sign-in, refresh and in-process tools (both vendors) | Caller's unrestricted medium-integrity token. Trusted client by design |
| Claude model-callable tools on native Windows | Caller's token. No OS confinement |
| Codex shell children, `elevated` | Separate local sandbox account, plus the vendor's per-account offline firewall rule |
| Codex shell children, `unelevated` | Restricted token derived from the caller |
| Forum verifier candidate | Caller token plus AppContainer SID (dual access check), no capabilities |
| Forum restricted-token candidate | Caller token plus restricting SIDs (dual access check) |

## Durations (separate from task startup)

| Call | ms |
|---|---|
| `claude auth status --json` signed in / signed out | 229 / 300 |
| `codex login status` signed in / signed out | 38 / 31 |
| `codex doctor --json` | 973–1384 |
| MXC availability probe | 45–250 |
| Per-command sandbox overhead | elevated ~700, unelevated ~95, AppContainer ~20, restricted token ~17 |

## Residual threat model

- **Trusted clients see everything the caller can.** Both CLIs and their in-process tools run unrestricted. Confidentiality for Codex rests on its shell sandbox plus the absence of other read paths. For Claude it rests on zero model-callable tools.
- **Deny-list gaps.** Codex elevated enforces only listed denies. New private roots, other drives and files created after process start under a glob are exposed until added.
- **Loopback.** Codex elevated children reach loopback. Local model servers (Ollama on 127.0.0.1:11434 on this host), developer services and any TCP IPC are reachable. Forum IPC must use authenticated named pipes with DACLs, not loopback TCP.
- **Ambient configuration.** The user's Codex config contributes MCP servers, feature flags and cloud-managed policy. Launches must use `--ignore-user-config` where compatible and verify the effective inventory.
- **Provider override variables.** The development shell carries `ANTHROPIC_BASE_URL`. A launcher that inherits the environment could redirect traffic or switch billing mode, so strip it explicitly.
- **Machine-wide state.** Codex elevated relies on pre-provisioned sandbox accounts and firewall rules that Forum does not own. Their removal or change silently changes the backend, so recheck doctor before every launch.
- **Endpoint protection.** Exclusions are unverified and may affect timing or helper launches.
- **Out of scope.** An administrator, a compromised OS, a malicious vendor client and provider-side retention are outside the same-user guarantee.

## Required tests mapping

| Required test | Evidence |
|---|---|
| Signed-out fixtures | `claude.signedOutFixture`, `codex.signedOutFixture` |
| Signed-in status under intended identity | `claude.signedIn`, `codex.signedIn`, `codex.doctor.authMode` |
| Synthetic sibling access control | All `modes.*.checks.readSiblingAttempt` and `writeSiblingAttempt` rows |
| Native backend detection | `codex.doctor.sandboxBackend`, `codex.features`, `modes.codex-*` |
| Unavailable backend | `modes.codex-mxc` (exit 1), unelevated deny refusal (`modes.codex-unelevated-deny`) |

Sources: [Codex Windows sandbox](https://developers.openai.com/codex/windows/) · [Codex config reference](https://developers.openai.com/codex/config-reference/) · [Codex approvals and security](https://developers.openai.com/codex/agent-approvals-security/) · [Claude Code sandboxing](https://code.claude.com/docs/en/sandboxing) · [Claude CLI flags](https://code.claude.com/docs/en/cli-reference) · [Claude authentication](https://code.claude.com/docs/en/authentication) · [Restricted tokens](https://learn.microsoft.com/en-us/windows/win32/secauthz/restricted-tokens) · [AppContainer isolation](https://learn.microsoft.com/en-us/windows/win32/secauthz/implementing-an-appcontainer)
