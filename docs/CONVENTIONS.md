# Engineering conventions

These rules apply to every change in this repository. The four-project boundary is [ADR 001](adr/DECISIONS.md); the issue workflow is in [the implementation loop](../planning/IMPLEMENTATION.md).

## Toolchain

- .NET SDK pinned by `global.json` to the 10.0.4xx feature band (latest patch). Target `net10.0`, C# 14, nullable enabled.
- `dotnet test` runs on Microsoft.Testing.Platform (configured in `global.json`). Tests use xUnit v3.
- Node 22+ and the GitHub CLI are developer tools for `tools/backlog.mjs` only; Forum does not depend on them.

## Projects and references

| Project | May reference | Must never reference |
|---|---|---|
| Forum.Core | BCL and approved abstractions | Platform, Desktop, Worker, Avalonia, EF Core, SQLite |
| Forum.Platform | Core | Desktop, Worker, Avalonia |
| Forum.Desktop | Core, Platform | Worker (it talks to Worker over authenticated IPC) |
| Forum.Worker | BCL only; the public protocol is linked as source | Core, Platform, Desktop, Avalonia, EF Core, SQLite, Microsoft.Extensions.AI |

No fifth production project. `tests/Forum.Architecture.Tests` enforces this table against declared project references, the committed lock files (transitive graph) and compiled assembly metadata. Change the table and the rule data together, through review.

## Dependencies

- Versions live only in `Directory.Packages.props` (central package management with transitive pinning). Never put `Version` on a `PackageReference`.
- Every project commits `packages.lock.json`. After changing a reference run `dotnet restore Forum.slnx` and commit the updated lock files; CI restores with `--locked-mode` and fails on drift.
- NuGet audit runs on restore for direct and transitive packages; a reported advisory fails the build.
- Record each new package (and any native binary) in [THIRD-PARTY-NOTICES.md](../THIRD-PARTY-NOTICES.md) with its license.

## Warnings, analyzers and formatting

- `TreatWarningsAsErrors` for compiler, analyzer and MSBuild warnings. `AnalysisLevel=latest`, `AnalysisMode=Recommended`, code style enforced in build.
- Suppress a diagnostic only at the narrowest scope with a justification; test-only relaxations live in `.editorconfig` under `[tests/**.cs]`.
- `.editorconfig` is the formatting authority. Run `dotnet format Forum.slnx` before committing; CI runs `--verify-no-changes`.

## Local verification

```powershell
dotnet restore Forum.slnx --locked-mode
dotnet format Forum.slnx --verify-no-changes --no-restore
dotnet build Forum.slnx -c Release --no-restore
dotnet test --solution Forum.slnx -c Release --no-build
node tools/backlog.mjs check
```

## CI

`.github/workflows/ci.yml` runs the same sequence on `windows-2025` for every PR and push to `main`, with `contents: read` permissions, `persist-credentials: false` and actions pinned to full commit SHAs. It writes restore/build/test durations and the per-project package footprint to the job summary. CI holds no provider credentials; live provider and native-profile qualification run outside PR contexts (see [Testing](TESTING.md)).

## Branches and commits

One issue per branch (`issue/F05-native-worker`), started from the current `main`. Commits are small, in scope and build on their own. PRs name the F-ID and issue number and attach evidence for the exact head SHA.
