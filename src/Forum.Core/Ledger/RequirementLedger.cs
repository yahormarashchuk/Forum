using System.Collections.Immutable;

namespace Forum.Core.Ledger;

/// <summary>
/// An immutable, append-only requirement ledger. Revising a requirement adds a new revision and makes
/// earlier revisions stale; nothing is overwritten or removed.
/// </summary>
public sealed class RequirementLedger
{
    public static readonly RequirementLedger Empty = new(ImmutableDictionary<RequirementId, ImmutableList<RequirementRevision>>.Empty);

    private readonly ImmutableDictionary<RequirementId, ImmutableList<RequirementRevision>> _history;

    private RequirementLedger(ImmutableDictionary<RequirementId, ImmutableList<RequirementRevision>> history) => _history = history;

    public IEnumerable<RequirementRevision> Current => _history.Values.Select(h => h[^1]);

    /// <summary>Adds a new requirement at revision 1.</summary>
    public RequirementLedger Add(RequirementRevision requirement)
    {
        ArgumentNullException.ThrowIfNull(requirement);
        Check(requirement);
        if (requirement.Revision != 1)
        {
            throw new ArgumentException("A new requirement starts at revision 1.", nameof(requirement));
        }

        if (_history.ContainsKey(requirement.Id))
        {
            throw new InvalidOperationException($"Requirement {requirement.Id} already exists; supersede it instead.");
        }

        return new(_history.Add(requirement.Id, [requirement]));
    }

    /// <summary>Records the next revision of an existing requirement.</summary>
    public RequirementLedger Supersede(RequirementRevision next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Check(next);
        if (!_history.TryGetValue(next.Id, out var revisions))
        {
            throw new InvalidOperationException($"Requirement {next.Id} does not exist.");
        }

        if (next.Revision != revisions[^1].Revision + 1)
        {
            throw new ArgumentException($"Next revision of {next.Id} must be {revisions[^1].Revision + 1}.", nameof(next));
        }

        return new(_history.SetItem(next.Id, revisions.Add(next)));
    }

    public RequirementRevision? Find(RequirementRevisionRef reference) =>
        _history.TryGetValue(reference.Id, out var revisions) ? revisions.Find(r => r.Revision == reference.Revision) : null;

    public RequirementRevision? CurrentOf(RequirementId id) =>
        _history.TryGetValue(id, out var revisions) ? revisions[^1] : null;

    public IReadOnlyList<RequirementRevision> History(RequirementId id) =>
        _history.TryGetValue(id, out var revisions) ? revisions : [];

    public bool IsCurrent(RequirementRevisionRef reference) => CurrentOf(reference.Id)?.Revision == reference.Revision;

    private static void Check(RequirementRevision r)
    {
        if (string.IsNullOrWhiteSpace(r.Id.Value) || string.IsNullOrWhiteSpace(r.NormativeText) || string.IsNullOrWhiteSpace(r.Stakeholder))
        {
            throw new ArgumentException("Requirement ID, normative text and stakeholder are required.", nameof(r));
        }

        if (r.Id.Value.Length > 64 || r.Id.Value.Any(c => c is < '!' or > '~'))
        {
            throw new ArgumentException("Requirement ID must be 1-64 printable ASCII characters.", nameof(r));
        }

        _ = r.SourceSpan.Validated();
    }
}
