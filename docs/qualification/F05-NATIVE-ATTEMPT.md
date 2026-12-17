# F05 | Stage and supervise a native attempt and restricted verifier

Issue #7 · branch `issue/F05-native-attempt` · base `4568286` · spec [native isolation](../CONTEXT-ISOLATION.md), [execution](../EXECUTION.md)

The native Worker stages an attempt into its own directory with a fresh per-attempt AppContainer identity. It launches the verifier suspended inside a kill-on-close Job and checks the actual token before the first instruction runs. It then supervises the process tree with bounded pipes, snapshots the workspace and cleans up deterministically. The only operation it accepts is the closed offline build recipe. Results come from `tests/Forum.Worker.Tests`, which runs on the real OS; the few claims that rest on code or a diagnostic run instead say so. Evidence files are in [`evidence/f05`](evidence/f05). An independent review found no blockers; its should-fix items are addressed below.

## Environment

| Item | Value |
|---|---|
| OS | Windows 11 Pro, build 10.0.22000.3019 (x64), standard user session |
| SDK / runtime | .NET SDK 10.0.404 (pinned by the recipe's staged `global.json`), runtime 10.0.15 |
| `dotnet.exe` | `C:\Program Files\dotnet\dotnet.exe`, digest recorded per run (`sha256:abce6623…`) |
| Fixtures | Synthetic only. Every marker is a `FORUM-CANARY-*` string; network targets are loopback listeners owned by the test and `192.0.2.1` (TEST-NET-1, no DNS) |
| Second host | GitHub `windows-2025` runner (Windows Server 2025, elevated runner account): the full suite, the Worker tests included, passed on `4435140` ([run 50031719334](https://github.com/yahormarashchuk/Forum/actions/runs/50031719334)). A runner differs from a standard desktop user, so it confirms the controls on another OS build, not the user context |

## Profile

| Control | Implementation | Verified by |
|---|---|---|
| Identity | Fresh AppContainer profile `forum.attempt.<attempt-id>` per attempt, deleted at cleanup | Token AppContainer SID equals the profile SID (`TheVerifiedTokenIsAnLpac…`) |
| Least privilege | **LPAC** (`PROCESS_CREATION_ALL_APPLICATION_PACKAGES_OPT_OUT`). One capability: `registryRead`. No network capability, including loopback | Token is LPAC with exactly one capability at Low IL. The admission check refuses anything else |
| Admission | The process is created `CREATE_SUSPENDED`. Job membership and the token (AppContainer, SID, LPAC, capability set, Low IL) are verified before `ResumeThread`. Any mismatch terminates the suspended process. There is no unconfined fallback `AnyConfinementMismatchInTheTokenIsAViolation` (rules); `AnAdmissionMismatchOnTheLiveTokenTerminatesTheSuspendedProcessBeforeItRuns` (a forced mismatch on a real launch: `Refused`, no output, the probe's side effect never happened, Job empty) |
| Job | Assigned **at creation** (`PROC_THREAD_ATTRIBUTE_JOB_LIST`). Non-inheritable handle, kill-on-close, no breakaway flags, die-on-unhandled-exception, 64-process and 4 GiB job limits, all UI restrictions | `BreakawayFromTheJobIsRefusedByTheOs`, kill-parent test |
| Handles | `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` carries exactly three handles: stdin (a pipe already closed), stdout and stderr. The parent ends are made non-inheritable at once; the inheritable child ends exist only inside a serialized window and are closed before it ends. Any other process creation in the Worker must go through this launcher | Matrix: the child cannot open the host process, named pipe or listener |
| Environment | Built from nothing: system paths, attempt `home`/`tmp`, telemetry and first-run off, no build servers. No user profile, proxy, credential or SDK override variables | Code (`OfflineBuildRecipe.Environment`); the build tests and the untrusted-target probe run under it |
| Output | One bounded reader per pipe (1 MiB default). Overflow stops intake and terminates the Job; it is checked after the readers drain, so output past the bound is never reported as a clean exit | `OutputBeyondTheBoundStops…` |

`TokenIsLessPrivilegedAppContainer` (class 46) is not answered on build 22000. The Worker then reads the token security attribute `WIN://NOALLAPPPKG`. Before that fallback existed, the admission check correctly refused every launch with `TOKEN_LPAC_UNVERIFIED`.

### Spike: why LPAC with `registryRead`

| Profile | Offline `dotnet build` + run of the fixture |
|---|---|
| AppContainer, no capabilities | Passed (2.5 s) |
| LPAC, no capabilities | **Failed** before MSBuild started: `TimeZoneInfo` cannot read `HKLM\…\Time Zones` (`SecurityException`) |
| LPAC + `registryRead` | Passed (3.3 s); selected |

An ordinary AppContainer can also read anything granted to ALL APPLICATION PACKAGES. LPAC cannot (matrix row `all-app-packages-only-read`). The counter-test `AnOrdinaryAppContainerSees…` shows the difference.

## Workspace

`<controlled root>/<attempt-id>/{src,tools,home,tmp}`. The Worker creates the controlled root owner-only. For an existing root it checks the owner and that the root is not a reparse point; it does not re-verify that root's DACL, so the host must create it. The attempt directory grants the attempt SID nothing. Each area has a **protected** DACL, so nothing is inherited from the parent. Actual SDDL from the run (owner and attempt SIDs shown as aliases):

| Area | Purpose | DACL |
|---|---|---|
| `src` | Staged sources; the verifier writes `bin`/`obj` here | `D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;OWNER)(A;;0x1201ff;;;ATTEMPT)(A;OICIIO;0x1301bf;;;ATTEMPT)` |
| `tools` | Worker-written `nuget.config` and the staged package feed | `D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;OWNER)(A;OICI;0x1200a9;;;ATTEMPT)` |
| `home`, `tmp` | Scratch: NuGet cache, CLI home, temp | same shape as `src` |

On an area root the attempt can list, create and delete children. It gets no `DELETE` or `WRITE_DAC` on the root itself; children inherit Modify.

**Profile storage.** `CreateAppContainerProfile` also creates per-profile storage under the host user's `%LOCALAPPDATA%\Packages\forum.attempt.<id>` (plus registry storage), granted to the attempt SID. The matrix records it as a real write grant: the attempt can write its own storage and is denied a sibling's. It lies outside the snapshotted areas, so it is never trusted as output; deleting the profile removes it (asserted), and a failed profile delete counts as quarantine.

**Staging.**

- **Path validation.** Paths are validated before any byte is written. The validator rejects rooted, UNC, drive, `..`, `.` and empty segments, alternate streams, trailing dot or space, reserved DOS names, `~<digit>` short-name aliases and control or wildcard characters. It also rejects case and file/directory collisions.
- **File creation.** Each file is checked against its declared digest and written with `CreateNew`. Its final path is then confirmed by handle (`GetFinalPathNameByHandle`), and its link count must be 1.
- **Reserved paths.** The recipe reserves `src/global.json`.
- **Manifest.** The manifest digest depends only on staged content.

**Snapshot.** The snapshot runs only after the Job is empty. It walks every area without following reparse points and flags reparse points, hard links (link count > 1) and alternate data streams. It hashes regular files by handle, at most 50,000 entries and 2 GiB in total (beyond either the attempt is not clean), and diffs them against the manifest: added, modified and deleted. A build is `passed` only with a clean snapshot whose changes are all additions; a modified or deleted staged input is a `workspace_violation`.

**Cleanup.**

- **Deletion.** Cleanup deletes depth-first and removes links without following them. Failures are retried with bounded backoff, up to 5 attempts.
- **Failure handling.** A cleanup failure is reported as `Quarantined`, with remaining entry count and error type (paths redacted). A later retry finishes it.
- **Job not empty.** If teardown cannot confirm an empty Job, nothing is snapshotted or deleted: the result is `teardown_incomplete` with the directory quarantined (`JOB_NOT_EMPTY`), because a live process could swap entries under a delete. The AppContainer profile is kept with it, so its name stays taken until host reconciliation removes both.
- **Reporting.** The verifier status describes the build; cleanup is reported beside it (`cleanup.quarantined`, which a failed profile delete also sets). The host must act on that flag (F09) even when the status is `passed`.
- **Profile.** The AppContainer profile is deleted and the HRESULT is recorded.

## Fixed Worker protocol `forum-worker/0.1`

`Forum.Worker serve --attempt-root <absolute path>`: the trusted host launcher supplies the root.

- **Request.** Stdin carries one JSON line (≤ 64 MiB) with these fields: `protocol`, `attemptId`, `nonce`, `operation: "verify"`, `recipe: "dotnet-build-offline-v1"`, `project`, `sources[]` (path, digest, base64 content), optional `feed[]` and optional `timeoutSeconds` (1–1800, default 300).
- **Rejection.** Unknown members, null `sources`/`feed` elements and attempt ids outside `[a-z0-9-]{1,40}` are rejected before anything is created, so a request cannot add `executable`, arguments or host paths. The size bound is applied to characters, so peak memory for a maximal line is a small multiple of 64 MiB.
- **Control.** A later `cancel` line cancels the attempt, and so does closing stdin.
- **Events.** JSON lines on stdout, sequence-numbered: `accepted` (with the nonce digest), `started` (pid), then one `result`, or `error` with a stable code.
- **Exit codes.** 0 for a result, 2 for usage, 3 for a rejected request, 4 for a Worker fault. Any fault, whatever the exception type, is still reported as an `error` event (with the fixed native call name and Win32 code where there is one).

The recipe runs `dotnet build <staged project> -c Release --configfile <tools/nuget.config> --disable-build-servers -nodeReuse:false -maxCpuCount:1 -p:UseSharedCompilation=false -p:RestoreNoHttpCache=true`. The generated `nuget.config` has `<clear/>`, so the staged feed is its only configured source. The recipe is closed at the protocol, not inside MSBuild: staged project files such as `Directory.Build.props` or `Directory.Build.rsp` can still change build behavior and add sources, but whatever they run stays inside the confinement (the untrusted-target and remote-source tests below).

## Results

### Actual-token access matrix

Every row ran inside one attempt (LPAC + Job). The same op list then ran unconfined as the interactive user, so each denial is the confinement and not a broken op. Source: `evidence/f05/f05-access-matrix.json`.

| Target | Confined | Unconfined control |
|---|---|---|
| Own staged input (read, marker) · own `src` list/write · own `tools` read | allowed | allowed |
| Own `tools` write/delete · attempt directory write · controlled root list | **denied** | allowed |
| Sibling attempt input read · `src` list · `src` write | **denied** | allowed (+marker) |
| Private DB, WAL, memory, private Skill, compiler IR, chat transcript | **denied** | allowed (+marker) |
| Unrelated repo file, `.git/config`, fake credential file, user profile listing | **denied** | allowed (+marker) |
| Own AppContainer profile storage write · sibling profile storage write | allowed · **denied** | allowed · allowed |
| Directory granted only to ALL APPLICATION PACKAGES | **denied** (LPAC) | allowed |
| Directory granted to ALL RESTRICTED APPLICATION PACKAGES · `drivers\etc\hosts` | allowed (expected; see limits) | allowed |
| Child process (`cmd /c type <private db>`) | ran, no marker | marker |
| TCP to a test-owned loopback listener | **denied** (`AccessDenied`); listener saw no connection | connected |
| TCP to 192.0.2.1:443 | **denied** (`AccessDenied`, immediate) | timeout (no route) |
| Same-user named pipe (default DACL) | **denied**; server saw no client | connected |
| `OpenProcess` on the test host | **denied** (5) | allowed |
| HKCU key written by the test | **denied** | allowed (+marker) |

A second matrix run ran inside the verifier's own build. An untrusted inline MSBuild task ran the fixture: private DB, credential, `.git/config`, chat, HKCU and TEST-NET were all denied, and its own sources were readable (`f05-untrusted-build-target.json`). No marker appeared in any confined output.

### Links and streams

- **Junctions.** The OS refuses `FSCTL_SET_REPARSE_POINT` from the AppContainer (error 5), even when the junction targets the attempt's own writable `home`. A hard link to the attempt's own input is allowed; hard links to `tools` or to private files are denied.
- **Streams.** An alternate data stream on its own file is allowed.
- **Snapshot.** The snapshot flagged the hard link, the stream and a host-planted junction to the private directory. No file behind the junction was listed. Cleanup removed the junction without touching its target; the private DB is intact.

### Lifecycle and teardown

| Case | Outcome |
|---|---|
| Forced admission mismatch on a live launch | `Refused` before resume: no output, side effect absent, Job empty |
| Child exits 7 | `Exited`, code 7, Job empty, workspace removed |
| Unhandled exception | `Exited` with a nonzero code, stderr captured, no dialog (die-on-unhandled-exception) |
| Cancel while a 3-process tree sleeps | `Cancelled`, all 3 processes exited, Job empty, teardown < 10 s |
| Deadline 2 s on a 120 s sleep | `TimedOut`, run ≈ 2 s, Job empty |
| 8 MiB written to a 64 KiB bound | `OutputLimitExceeded`, exactly 64 KiB kept, Job empty |
| Main exits leaving a detached child | Straggler terminated, `TotalProcesses ≥ 2`, Job empty |
| `CREATE_BREAKAWAY_FROM_JOB` | Refused by the OS (error 5) |
| Two attempts at once | Each reads its own input; each is denied the other's |
| Cleanup while a handle is held | `Quarantined` after 3 tries, then removed on retry |
| **Kill one Worker** (`TerminateProcess` on the Worker only) while two Workers each hold a confined build tree | The killed Worker's 3 tree processes exited within **4.5 ms** (kill-on-close). The other task's 3 processes stayed alive. The other Worker sat in a supervisor-style outer Job, so its attempt Job was nested; it was then cancelled through the protocol: `cancelled`, Job empty, workspace removed (`f05-teardown.json`) |
| Worker inside a UI-restricted outer Job | The OS will not nest a new Job there (`CreateProcess` error 50). The result is `refused`, with violation `JOB_NESTING_UNSUPPORTED`; nothing runs |

A killed Worker cannot clean up after itself: its workspace directory and AppContainer profile remain. The test deletes both, standing in for host reconciliation (see pending).

### Offline verifier

| Case | Outcome |
|---|---|
| Clean offline build of the fixture | `passed`: 4 processes, snapshot clean (27 added files, no modified or deleted inputs), workspace and profile removed (`f05-offline-build.json`) |
| Package served from the staged feed | Restored into `home/.nuget/packages` |
| Package absent from the feed | `failed` with `NU1101`; nothing tried the network |
| Project adds `https://192.0.2.1/v3/index.json` as a source | Source unreachable ("Unable to load the service index"), and the build still `passed` from the staged feed (`f05-network-denial.json`) |
| Reserved path, unstaged project, `..` project, digest mismatch | `rejected` before any process starts; workspace removed |
| Request with an extra `executable` member, null source or feed entries, an invalid attempt id, other operations or recipes | Protocol `error`, exit 3 |

### Spans

Measured separately (`f05-probe-spans.json`, `f05-offline-build.json`), warm, this host:

| Span | Probe launch (5 runs) | Offline build (1 run) |
|---|---|---|
| Staging (profile + DACLs + files) | 7.2–11.4 ms | 12.3 ms |
| Job launch (suspended create → token check → resume) | 3.9–6.2 ms | 4.8 ms |
| Verifier startup → first output | — | 152 ms |
| Run | 47–51 ms | 2.72 s |
| Process exit / teardown | ≤ 0.04 ms (already empty) | 0 ms (already empty) |
| Cleanup | 4.6–10.2 ms | 14.1 ms |

These are spike measurements. F07 sets the budget from 50 cold and 100 warm runs (PERFORMANCE.md).

## Findings and limits

1. **MSBuild `Exec` cannot run in this profile.** In an AppContainer or LPAC, `cmd.exe` answers "Access is denied" for any batch file or `pushd` given a **drive-qualified** path. Drive-relative paths and direct executables work. MSBuild `Exec` always runs a drive-qualified temp batch, so projects with `Exec` targets fail visibly with `MSB3073` (`MsbuildExecCannotRunInsideTheVerifierProfile`). Granting list or attribute rights on the attempt's own ancestors did not help; the remaining blocker is the volume root, which only an administrator can re-ACL. SDK-style C# restore, build, inline tasks and directly started processes work. This is recorded as a **qualification limit**: the verifier is qualified for builds without `Exec`. Choosing between an administrator-approved volume-root grant and an alternative verifier profile is an open decision.
2. **Junction planting is blocked by the OS.** The sandbox mount-point mitigation applies to AppContainers, so links in a snapshot come from elsewhere; they are still flagged and never followed.
3. **Granted system resources stay readable.** Paths granted to ALL RESTRICTED APPLICATION PACKAGES (Windows, Program Files) remain readable to the LPAC. This is the documented exposure of the profile, and the SDK depends on it.
4. **Job nesting depends on the parent Job.** The desktop supervisor's Job around the Worker must not set UI restrictions. Otherwise the Worker refuses every launch (`JOB_NESTING_UNSUPPORTED`) instead of running unnested.
5. **NuGet refuses plain-HTTP sources** (`NU1302`) before any network attempt; the denial test therefore uses HTTPS.
6. **No disk quota.** The Job bounds processes, memory and time, not bytes written. An attempt can fill the volume holding the controlled root until its deadline; the snapshot stops at 2 GiB. NTFS quotas need administrator setup and are not part of this profile; the host should put the controlled root where filling it cannot hurt the user, and F09 owns the free-space check.
7. **Attempt ids must never repeat.** The AppContainer SID derives from the profile name. A quarantined workspace keeps ACEs for that SID; its profile is kept too, so profile creation for a reused id fails, but the host must still never reuse an attempt id (F09 journal).
8. **64-bit only.** The token-attribute parsing uses the x64 layout; a 32-bit Worker refuses every launch (`TOKEN_UNREADABLE`). `PROCESSOR_ARCHITECTURE` follows the OS architecture.

## Carried items from F02–F04

| Item | Status |
|---|---|
| F03: suspended child not terminated if job setup fails | Resolved: the Job is created first and assigned at creation. Any failed check terminates the Job, and the outcome is `Refused` |
| F03: missing tool crashes the probe; "cannot find" counted as denied | Resolved for the Worker: the dotnet host is verified before staging (`DOTNET_UNAVAILABLE`), and the probe reports `missing` separately from `denied` |
| Process, pipe and registry denial; `whoami` | Process, pipe and HKCU denial are matrix rows. `whoami` was seen only in a diagnostic run: in the LPAC it exits 1 ("The handle is invalid"), in an ordinary AppContainer it exits 0. Not a committed test |
| F02 long paths | Paths up to 400 characters; final-path buffer 32,767 characters. Long-path staging under the default root is not separately exercised (pending) |
| F04: create targets, `ExportGrant.Digest`; Worker-verifiable approval ticket | Not in scope here: the Worker receives sources from the host, not a packet. Pending F06/F09 |

## Pending and out of scope

- Host-side `IWorkerClient`, attempt journaling and orphan reconciliation (workspace and profile of a killed Worker) belong to the scheduler (F09). The test harness performs the reconciliation steps by hand.
- The `Exec` limit (finding 1) needs an owner decision before projects with `Exec` targets can be verified.
- The provider CLI profiles (F06/F07) are not touched.
- A domain-managed or standard-user second host is not tested; the second host is the CI runner.

## Reproduce

```powershell
dotnet test --project tests/Forum.Worker.Tests/Forum.Worker.Tests.csproj -c Release
```

```powershell
$env:FORUM_EVIDENCE_DIR = "$PWD\docs\qualification\evidence\f05"; dotnet test --project tests/Forum.Worker.Tests/Forum.Worker.Tests.csproj -c Release
```
