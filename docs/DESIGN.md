# Approved desktop experience

The visual source of truth is **Forma 0.2**, to be presented under the Forum name. Source, screenshots, typography details, icons and final logo were absent at inspection. Acquire the original HTML/CSS/JS, light/dark screenshots with viewport and scale, state variations, font/icon rights and logo assets. Record their hashes under design/reference when supplied. Product logic and semantic view-model tests can progress now. Exact visual acceptance and any responsive-layout choice outside the supplied states await that reference.

## Translation matrix

| Prototype measurement at 100% | Avalonia logical units | Validation |
|---|---:|---|
| Standard / compact button height | 34 / 28 | Check content, focus ring, disabled and pressed states |
| Icon-only control | 32 × 32 | Accessible name, keyboard and pointer target |
| Standard icon / gap to text | 14 × 14 / 7 | Center icon box and text line box on one axis; inspect actual glyph |
| Neighboring button gap / radius | 8 / 8 | Central spacing and corner tokens |
| Top navigation height | about 61 | Align selector and inspector controls to same center |
| Sidebar / optional inspector width | about 188 / 249 | Check open/closed state and central content width |

Start at one CSS pixel to one device-independent unit for the reference at 100%. At 150%, a 34-unit button spans approximately 51 physical pixels. Verify layout rounding on borders and icons and behavior while dragging between mixed-DPI displays. Capture at 100%, 125%, 150% and 200% in both themes. Accept intentional one-physical-pixel rounding differences when the underlying logical bounds match.

## Surface and behavior

| Surface | Required behavior |
|---|---|
| Left navigation | Recent workspace conversations, New chat, Tasks, Skills and Context. Persist active chat, maintain focus and stable scroll |
| Central chat | Virtualized immutable messages, Markdown/code blocks and syntax highlighting, copy actions, edit/regenerate with branch history, stop streaming, input restored after failure |
| Top model selector | Selected primary model plus endpoint identity on inspection, connection/capability state without crowding the default view |
| Bottom composer | Skills and file/folder controls, coding-agent selector independent of primary model, attach permissions and clear feedback if a file is unavailable |
| Inline plan and task dialog | Dependencies, progress, missing information, technical spec and exact destination/file preview, separate execution and integration decisions |
| Optional right inspector / Settings | Per-chat overrides, endpoint and worker health, settings validated before save. Restore configurations without exposing credentials |
| Tasks / Skills / Context | Durable task status and evidence, Skill editing/version and selection, indexed roots, source references and access/export grants |

Use semantic theme resources for typography, spacing, border, surface, foreground, focus and state. Reuse shared button/icon template, selector, dialog, message block and plan row. Choose exact fonts and icons from supplied assets/licensing. Preserve neutral colors and compact layout. Window-width behavior, minimum size and inspector collapse priority are pending prototype verification. Use keyboard traversal, screen-reader automation names, visible focus, high contrast and reduced motion; record any accessibility-driven discrepancy for design approval.

## Verification method

Create fixed fixtures for a new chat, long code answer, streaming tail, open inspector, blocked task, execution results, technical dialog and each page. Freeze timestamps, content, locale, font files, window bounds and OS build. Run headless interaction tests for focus, commands and view bounds; use the Skia-backed rendering path for headless pixel captures where supported. On real Windows compare aligned crops to Forma references by overlay and image difference. Mask only documented dynamic regions. Proposed starting geometry tolerance ±1 DIP on reference controls, no clipping or overlap, approved human review for typography/icon/color differences. Track screenshot baseline changes in review and require design owner sign-off. Headless images cannot certify monitor DPI or native window chrome. [Avalonia headless platform](https://docs.avaloniaui.net/docs/concepts/headless/)

**Settings content after architecture approval.** Preserve Forma v0.2 layout and spacing. Use the existing coding-agent settings area to show installed version, provider-managed sign-in state, qualified execution mode and actionable failure reason. Keep the primary endpoint's optional authentication separate. Show queue limits and individual task status in the existing plan/inspector surfaces. The prototype files, screenshots and final logo remain external dependencies.
