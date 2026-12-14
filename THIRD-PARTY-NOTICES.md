# Third-party notices

Forum ships no third-party runtime packages or native libraries yet. The production projects reference only the .NET 10 shared framework (MIT, with the runtime's own [third-party notices](https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT)).

| Component | Version | Used by | Distributed | License |
|---|---|---|---|---|
| xunit.v3 and its Microsoft.Testing.Platform dependencies | 3.2.2 | `tests/` only | No | Apache-2.0 / MIT |

Every change that adds a package updates this table, its pin in `Directory.Packages.props` and the committed `packages.lock.json` files. Native components (SQLite, Skia and others) record their exact binary version and notice here before they ship. Candidate versions and evidence are in [docs/TECHNOLOGY.md](docs/TECHNOLOGY.md).
