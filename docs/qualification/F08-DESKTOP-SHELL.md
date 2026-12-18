# F08 | Desktop shell and navigation

**Issue:** #10 · **Milestone:** M2 · **Spec:** [desktop experience](../DESIGN.md), ADR 001 and 008, [performance](../PERFORMANCE.md) (cold desktop shell)

F08 replaces the placeholder `Forum.Desktop` entry point with an Avalonia 12 shell. It adds workspace navigation, a conversation region with composer slots, the optional inspector, and the Tasks, Skills, Context and Settings routes. These run on fake view models and centralized resources. The shell instruments its path to the first interactive frame. Expensive initialization waits until that frame. Chat interaction (messages, sending, streaming and the store-backed list) is F12.

## Environment

| Item | Value |
|---|---|
| OS | Windows 11 Pro 10.0.22000 x64, standard user, 16 logical processors |
| Runtime | .NET 10 (SDK 10.0.404), C# 14 |
| New packages | Avalonia, Avalonia.Desktop and Avalonia.Themes.Fluent **12.2.1**, CommunityToolkit.Mvvm **8.4.2**, Avalonia.Headless.XUnit **12.2.1** (tests only). These are the versions approved in [TECHNOLOGY.md](../TECHNOLOGY.md). Notices are in [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md) |
| Headless platform | Avalonia.Headless with the Skia renderer (`UseHeadlessDrawing = false`), so frames are composed and can be captured |
| Content | Synthetic conversations with frozen timestamps (`FakeConversationCatalog.WithSyntheticChats`). No files, database, network or credentials |

## What was built

| Artifact | Where | Notes |
|---|---|---|
| Shell | `Shell/MainWindow.axaml`, `ShellViewModel` | Left navigation: product name as text (no logo was supplied), New chat, recent conversations, Tasks, Skills, Context and Settings. Top bar: primary model selector and inspector toggle. Content region shows the current page. Pages are created once and kept, so their state survives navigation |
| Routes | `Views/ChatView`, `TasksView`, `SkillsView`, `ContextView`, `SettingsView` | `ShellRoute` maps each route to one page view model and one view through window data templates. Tasks, Skills, Context and Settings show fake empty states |
| Conversation region and composer | `ChatView`, `ChatPageViewModel`, `ComposerViewModel` | Heading for the selected conversation and a message placeholder. The composer has a draft box, Skills and Attach slots, a coding-agent selector independent of the primary model, and Send. Send, Skills and Attach are **disabled**, not faked. The draft belongs to its conversation: switching chats stashes it and restores the other chat's draft. The composer gets focus at `interactive` |
| Inspector | `InspectorViewModel` | Its open state and section (Chat overrides / Health) belong to the shell. Only the conversation it describes follows the selection. Health reads "Not checked yet": nothing is probed at startup |
| Resource dictionary | `Themes/Tokens.axaml`, `Themes/Controls.axaml` | Semantic keys for geometry, spacing, typography, surfaces, foreground, border, focus and error. Light and dark variants. Views use only these keys |
| F12 seam | `IConversationCatalog`, `ShellViewModel.AttachCatalog`, `ShellComposition.Own` / `Shutdown` | `ListRecentAsync` and `CreateAsync` mirror `IChatStore.ListChatsAsync` and `CreateChatAsync`. With `attachCatalogLater`, the shell starts with no catalog and New chat is disabled. A deferred initializer opens the store off the UI thread, registers it with `Own` and posts `AttachCatalog`, which loads the list. Shutdown cancels deferred work, then disposes owned resources in reverse order, isolating failures, within a 2 s grace. Overlapping loads apply only the newest. A chat created while a load is in flight survives an older snapshot |
| Startup instrumentation | `Startup/StartupTimeline`, `StartupInstrumentation` | Monotonic marks measured from **OS process start**: `main-entered`, `app-initialized`, `shell-opened`, `first-frame` (first animation-frame callback on the UI thread, at the start of the first render tick), `interactive` (a background-priority dispatcher job after that frame's layout, render commit and queued input; render-thread presentation is not included), `deferred-started`, `deferred-completed`. If no frame arrives within 5 s of Opened (for example a minimized start), `interactive-fallback` is recorded and deferred work starts anyway. The JSON report holds mark names and timings only |
| Deferred initialization | `Startup/DeferredStartup`, `IDeferredInitializer` | Starts only at `interactive` and moves to the thread pool before any initializer code runs. Initializers run one at a time. A failure, even one from a broken `Name`, is recorded by exception type only and the next initializer still runs. Start and dispose share one lock, and Start after disposal is a no-op. Exit cancels them and waits at most 2 s. No initializer is registered yet: the store opening and the F11 capability probes plug in here |
| Launch switches | `StartupOptions`, `StartupReporter` | `--startup-trace <file>` writes the report at `interactive`, and `--exit-when-interactive` then closes the app, even when the write failed. An unusable path disables the trace instead of failing startup. [`tools/qualification/measure-shell-startup.ps1`](../../tools/qualification/measure-shell-startup.ps1) uses them |
| Headless fixtures | `tests/Forum.Desktop.Tests` (74 tests) | `ShellHarness` composes the shell through the production `ShellComposition.Create`, shows it, pumps render ticks and dispatcher jobs, and drives it with keyboard input |

### Translation matrix tokens

The [DESIGN.md](../DESIGN.md) matrix gives the geometry: button 34 / compact 28, icon-only control 32, icon 14, icon gap 7, button gap and radius 8, top bar 61, sidebar 188, inspector 249. The values in `Tokens.axaml` are labeled as placeholders until the reference is supplied: colors, type sizes, padding, initial window size (1280 × 800) and composer height. The font family stays the platform default.

## Acceptance

| Criterion | Evidence |
|---|---|
| Keyboard navigation reaches every named view | `Tab_cycle_reaches_every_navigation_target_and_the_composer`: one Tab cycle reaches New chat, the conversation list, Tasks, Skills, Context, Settings, the model selector, the inspector toggle, the composer input and the coding-agent selector, **in reading order**. `Enter_on_a_navigation_button_shows_its_view` (4 routes): Tab to the button, then Enter shows that view and keeps focus on the button. `Shortcut_shows_its_view_from_anywhere` (Ctrl+2, Ctrl+3, Ctrl+4, Ctrl+comma, even from the composer). `Ctrl_1_returns_to_the_chat_view`. `Enter_on_the_conversation_list_returns_to_the_chat_view`. `Arrow_keys_in_the_conversation_list_switch_chats`. `New_chat_by_keyboard…` (Ctrl+N). `Shift_tab_walks_the_same_targets_backwards`. Inspector: `Inspector_toggle_is_reachable_and_operable_by_keyboard` (Tab, Space, Enter on its section, Ctrl+I) |
| Inspector state survives chat switching | `Inspector_stays_open_on_its_section_while_switching_chats_and_routes`: open with Ctrl+I, choose Health, switch chats twice with arrow keys. Panel, section and visibility stay. The Chat section then shows the new conversation. A trip to Tasks and back keeps it open. `Reloading_the_recent_list_keeps_the_selected_chat_and_the_inspector` |
| No background service blocks initial paint | `A_blocking_initializer_does_not_hold_back_first_paint_or_input`: an initializer that **blocks its calling thread synchronously** is entered. `interactive` is recorded, a frame is captured, and Ctrl+2 still shows Tasks while it blocks. After release it completes. `A_slow_conversation_catalog_does_not_hold_back_first_paint`: the recent list never answers, yet the shell is interactive and navigable. When the list answers, it fills in without moving the user off Skills. `A_failing_conversation_catalog_leaves_the_shell_usable` shows a fixed message and no exception text. `Deferred_start_returns_before_synchronously_blocking_work…` |

## Required tests (card)

| Card test | Result |
|---|---|
| Headless focus / navigation | `NavigationTests` (16), `InspectorTests` (3), all through real key events on the headless window. `Every_interactive_shell_control_has_an_accessible_name` (with the inspector open). `Composer_has_focus_once_the_shell_is_interactive`. `Tapping_blank_list_space_does_not_leave_the_current_view` |
| Startup instrumentation smoke | `Startup_marks_reach_interactive_in_order_and_deferred_work_starts_only_after`: exact mark order `shell-opened → first-frame → interactive → deferred-started → deferred-completed`, monotonic times, probe outcome `Completed`. Report format, process-start offset and run-once marks: `Startup_report_is_versioned_json…`, `Timeline_measures_from_process_start…`. Real launches are below |

Other tests: tokens match the matrix (9 geometry keys and the radius). Every semantic brush exists in light and dark. `Shell_regions_take_their_sizes_from_the_tokens` checks rendered bounds: sidebar 188, top bar 61, inspector 249, New chat 34, and the content region gets the rest. Closing the inspector returns its width. `Views_use_no_literal_colors_or_sizes_outside_the_token_dictionary`. Six Skia-rendered frames (`CaptureTests`). Deferred failure, cancellation and disposal. `ReviewFollowUpTests` (14) covers the review fixes: deferred catalog attach with an owned store disposed at shutdown, a chat created during a load, overlapping loads, per-chat drafts, action errors, the no-frame fallback, shutdown order and grace, the reporter's write and exit paths, an unusable trace path and a throwing initializer name.

## Security

| Requirement | Implementation | Verified by |
|---|---|---|
| Defer expensive service initialization | Composition only creates view models. The recent list loads asynchronously when the window opens and is never awaited by the UI thread. Probes and store opening go through `DeferredStartup` after `interactive` | First-paint tests above. `ShellComposition.Create` opens no file, database or connection |
| Keep assets local | No fonts, images or icons are referenced. The only URIs are the two XAML namespaces and `avares://Forum.Desktop/…` | `Desktop_xaml_references_only_local_assets` |
| No network calls (card exclusion), including from builds | Avalonia 12 brings **Avalonia.BuildServices**, whose buildTransitive `AvaloniaStats` target posts anonymous usage data during every build. Every project that restores it excludes all its assets. `Directory.Build.targets` replaces the target with an empty one for **every** project, whatever its graph | `AvaloniaBuildTelemetryIsExcludedWhereverAvaloniaIsRestored`, `AvaloniaBuildTelemetryTargetIsReplacedForEveryProject`. A detailed rebuild of the solution logs no `AvaloniaStatsTask`. A scratch project with Avalonia and only the override logs `Overriding target "AvaloniaStats"` and runs no task. Without the override, the same project runs it 3 times (that check had `AVALONIA_TELEMETRY_OPTOUT=1` set) |
| Diagnostics without private data | Trace and outcomes hold mark names, timings and exception type names only. Load failures show fixed text | `A_failing_initializer_is_recorded_by_type_only…`, report-shape test |

**Incident during development.** Before the exclusion covered `tests/Forum.Architecture.Tests` (which references Forum.Desktop), local solution builds from 09:24 to 09:27 WEST on 18 Dec 2026 ran `AvaloniaStatsTask` on the owner's machine. It created `%LOCALAPPDATA%\AvaloniaUI\BuildServices\{id,machine}`. Per the package README, the data is anonymous build metadata: hashed project name, OS, hardware class and detected coding agent. Treat it as sent. The new architecture test caught the gap before any push. After the fix, the folder's timestamp stayed unchanged through a full rebuild. CI never ran the unfixed configuration. The folder was left in place for the owner to keep or delete.

## Performance

`measure-shell-startup.ps1 -Runs 10` on the environment above, Release build of the reviewed code, after an already-warmed run of the test suite: [`f08-startup-warm.json`](evidence/f08/f08-startup-warm.json). Times run from OS process start to each mark, in ms.

| Mark | p50 | p95 (= max of 10) | min |
|---|---:|---:|---:|
| main-entered | 48 | 255 | 47 |
| app-initialized | 642 | 3076 | 617 |
| shell-opened | 924 | 3467 | 900 |
| first-frame | 943 | 3486 | 917 |
| **interactive** | **1117** | **3685** | **1094** |

The 3685 ms outlier is run 1, the first launch after a fresh build. Runs 2–10 stay within 1094–1177 ms. An earlier measurement of the pre-review code gave interactive p50 1140 ms, with 4380 ms on run 1. Most of the time sits between `main-entered` and `app-initialized`: Avalonia platform and Fluent theme initialization, plus JIT. ReadyToRun and trimming have not been tried. The [PERFORMANCE.md](../PERFORMANCE.md) gate (p95 ≤ 2 s over **30 true cold launches** on rebooted or clean-image machines) is **not measured**. These are warm launches on a development machine. The same script is the measuring step for that run.

## Captured frames

Headless Skia frames at 1280 × 800, scale 1, light theme, synthetic content: [chat](evidence/f08/shell-chat.png), [chat with inspector](evidence/f08/shell-chat-inspector.png), [tasks](evidence/f08/shell-tasks.png), [skills](evidence/f08/shell-skills.png), [context](evidence/f08/shell-context.png), [settings](evidence/f08/shell-settings.png). Regenerate them with `FORUM_CAPTURE_DIR=<dir> dotnet test --project tests/Forum.Desktop.Tests`. They prove the shell composes and renders. They are **not** visual acceptance.

## Pending and open inputs

| Item | State |
|---|---|
| Forma v0.2 reference, screenshots, fonts, icons, Forum logo | **External input, not supplied** (`design/` is empty). Colors, type, icons, window size, minimum size and inspector collapse priority are placeholders. Exact visual acceptance, DPI captures (100–200 %) and design sign-off belong to F09 |
| Cold-start gate (p95 ≤ 2 s, 30 cold launches) | Pending: needs controlled cold-boot runs (M7). Only warm launches are measured here |
| Real Windows keyboard walk, screen reader, high contrast, reduced motion | Pending: headless tests cover focus order, activation and automation names only |
| Store-backed recent list, model selector, endpoint and worker health, deferred probes | F12 and later. Seams: `IConversationCatalog`, `AttachCatalog`, `IDeferredInitializer`, `ShellComposition.Own` |

## Review

An independent Claude reviewer read `c3aa2ae..a09b347` (Codex is unavailable). It found no blockers and four should-fix items, all fixed in the review commit:
- a store-backed catalog had nowhere to plug in without opening the store before first paint, and there was no ordered disposal at exit;
- a list reload in flight could drop a just-created chat;
- the composer draft was shared by every chat;
- the `App` startup wiring was untested.

Its nits were fixed too:
- the mark wording now says what is measured;
- a fallback runs when no frame arrives;
- the composer gets initial focus;
- a tap on blank list space no longer navigates;
- load and action errors are separate, and the list is trimmed after New chat;
- `DeferredStartup` start/dispose race and throwing names are handled;
- a bad trace path no longer fails startup;
- the inspector is now in the accessible-name check, and the shortcut test checks the draft.

A second pass reviews the fix commit.

## Commands and results

Tested code: the review fix commit on PR #38 (base `c3aa2ae`; first candidate `a09b347`). Head and CI run: see the PR.

```powershell
dotnet restore Forum.slnx --locked-mode -p:ContinuousIntegrationBuild=true   # ok
dotnet format Forum.slnx --verify-no-changes                                 # ok
dotnet build Forum.slnx -c Release --no-restore --no-incremental -p:ContinuousIntegrationBuild=true   # 0 warnings, 0 errors
dotnet test --solution Forum.slnx -c Release --no-build                      # 537 total, 532 passed, 0 failed, 5 skipped (pre-existing live-endpoint and fixture-writer tests)
dotnet test --project tests/Forum.Desktop.Tests -c Release --no-build        # 74 passed (repeated 4 times, no failures)
pwsh tools/qualification/measure-shell-startup.ps1 -Runs 10 -Output docs/qualification/evidence/f08/f08-startup-warm.json
```
