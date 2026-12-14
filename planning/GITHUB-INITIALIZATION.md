# Publish the approved GitHub backlog

The owner approved all 8 milestones, 29 issue specifications, 27 labels and 65 directed dependencies. Publish them together in the designated Forum repository so the lead can schedule work autonomously. The handoff itself performed no remote writes.

## Inputs and identities

[Milestones](milestones.json) carry M0–M7 and exit criteria. [Labels](labels.json) define the taxonomy. [Issues](issues.json) carry the complete approved cards, priority labels, specification paths and direct prerequisites. [Dependencies](dependencies.json) is a derived edge list checked against every card. Regenerate the projection from `depends_on` after a reviewed backlog change. Preserve F-IDs for the lifetime of the project.

The publisher matches case-insensitive label names and durable HTML comment markers such as `<!-- forum-backlog:F05 -->` and `<!-- forum-backlog:M1 -->`. Markers are embedded in issue bodies and milestone descriptions. Search all states and paginated responses. GitHub issue numbers, milestone numbers, database IDs and Forum IDs are different identifiers. The published issue text carries the F-IDs of its prerequisites. Actual blocked-by edges use the prerequisite’s numeric **database ID** in the API body and the dependent’s **issue number** in the route. [GitHub issue dependencies](https://docs.github.com/en/rest/issues/issue-dependencies) · [GitHub CLI API](https://cli.github.com/manual/gh_api)

## First publication

1. Verify the destination from the user’s designated checkout and remote. In an empty checkout establish the approved default base in the designated repository, preserving existing contents. Import the handoff on a reviewed branch once a base exists. Ensure the workflow and manifests are on the trusted default branch before dispatching initialization.
2. From the repository root run `node tools/backlog.mjs check`, `node --test tools/backlog.test.mjs`, and optionally `node tools/backlog.mjs show F01`. Use Node 22+ for maintenance and a GitHub CLI version supporting paginated, slurped JSON. No package install is required.
3. From that checkout run `gh workflow run initialize-backlog.yml` on its default branch. The workflow restricts writes to Issues and serializes publishers. Identify its run ID and inspect its completion and output with `gh run view RUN_ID --log`. The output maps F-IDs to GitHub issue numbers.
4. If Actions is unavailable, the lead can instead run `node tools/backlog.mjs apply OWNER/REPO` locally in the designated checkout with an authorized GitHub CLI identity. Confirm `gh repo view` resolves that same repository. Use a single publisher per repository and do not overlap this path with an Actions run or another machine. The CLI uses the target host returned by the checkout. The operator needs Issues write access and support for issue dependencies.
5. Verify the issue map and actual edges after publication by rerunning the same serialized publisher. A clean rerun reports zero writes and an empty drift list. Compare reported metadata drift with approved issue changes before marking publication reconciled. Begin with F01 and apply the issue transitions in [the implementation workflow](IMPLEMENTATION.md).

The workflow is manually dispatched. PR builds do not receive its publication token. The workflow’s checkout action is pinned to a full commit and its steps operate on the trusted default branch. Keep changes to the initializer and manifests in ordinary review. [GitHub workflow concurrency](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-workflow-concurrency)

## Reconciliation after interruption

The initializer reads existing resources, creates missing labels and milestones, creates missing issues, then inserts only absent directed edges. A second run reconstructs the mapping directly from GitHub. It preserves existing work, including completed issues, descriptions, comments, added labels and PRs. It never uses an issue’s current open/closed state as a signal to create a replacement.

If a write may have succeeded but its response was lost, inspect the server-side result before restarting. GitHub does not provide a unique constraint on an issue’s hidden marker; the one-publisher rule matters. A matching unmarked title or duplicate identity stops initialization. Inspect the existing resource, preserve its history and attach the canonical marker only after verifying it is the approved item. Resolve an actual ambiguous match with the repository owner. If a resource lost its marker and was also renamed, recover it from the previous mapping or GitHub history before running initialization.

Insufficient permissions, an unsupported dependency API or rate limits can leave partial progress. Keep existing issue numbers, record the failing operation, correct the access issue or honor the provider’s retry interval, and rerun. The prerequisite F-IDs remain readable on the issue even while a native edge is pending. Reconcile milestone/label drift on existing work through review. No automatic deletion, renumbering, reopening or overwriting of work in progress is part of publication.
