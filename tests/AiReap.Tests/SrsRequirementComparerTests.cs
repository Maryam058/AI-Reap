using AiReap.Application.RequirementSources;
using AiReap.Domain.Enums;
using Xunit;

namespace AiReap.Tests;

// SrsRequirementComparer (ADR-004, phase 2), as a pure function: every classification rule with a small synthetic
// baseline. No database, no AI. The end-to-end accuracy on the Nurse Route fixture is SrsVersionProcessingTests.
[Trait("Category", "SrsVersions")]
public class SrsRequirementComparerTests
{
    private static int _n;

    private static BaselineRequirement Existing(
        string code, string? originalId, string text, ArtifactType type = ArtifactType.FunctionalRequirement,
        ArtifactStatus status = ArtifactStatus.Approved, bool inDocument = true, bool srs = true, string? originalText = "")
        => new(Guid.NewGuid(), code, type, status, originalId, originalId is null ? [] : [originalId], "Title " + code,
            originalText == "" ? text : originalText, text, inDocument, srs);

    private static ComparedStagedItem Staged(string? originalId, string text, StagedRequirementKind kind = StagedRequirementKind.Functional) =>
        new(Guid.NewGuid(), kind, originalId, "Item " + ++_n, text);

    private static ComparedChange Single(IReadOnlyList<ComparedChange> changes, ComparedStagedItem item) =>
        Assert.Single(changes, c => c.Staged?.Id == item.Id);

    private const string Toolbar = "The app shall open with the title Nurse Visit Scheduling, a wide layout and no visible left sidebar.";

    [Fact]
    public void Same_id_and_same_words_is_unchanged()
    {
        var existing = Existing("FR-001", "GUI-SH-01", Toolbar);
        var item = Staged("GUI-SH-01", Toolbar.Replace("  ", " ") + " ");

        var change = Single(SrsRequirementComparer.Compare([item], [existing]), item);

        Assert.Equal((RequirementChangeKind.Unchanged, "id", 1.0, false, false), (change.Kind, change.MatchBasis, change.Confidence, change.Reworded, change.IdChanged));
        Assert.Same(existing, change.Existing);
    }

    [Fact]
    public void Ids_are_matched_ignoring_case_spaces_and_dash_style()
    {
        var existing = Existing("FR-001", "GUI-SH-01", Toolbar);
        var item = Staged("gui–sh–01", Toolbar);

        Assert.Equal(RequirementChangeKind.Unchanged, Single(SrsRequirementComparer.Compare([item], [existing]), item).Kind);
    }

    [Fact]
    public void A_small_rewording_with_no_material_change_stays_unchanged_and_is_flagged_reworded()
    {
        var existing = Existing("FR-002", "GUI-SH-02", "Navigation shall sit at the top and list only Visit Scheduler and Route Planner, each with an icon and its own URL path.");
        var item = Staged("GUI-SH-02", "Navigation shall sit at the top and show only Visit Scheduler and Route Planner, each with an icon and its own URL path.");

        var change = Single(SrsRequirementComparer.Compare([item], [existing]), item);

        Assert.Equal(RequirementChangeKind.Unchanged, change.Kind);
        Assert.True(change.Reworded);
        Assert.Contains("added \"show\"", change.Explanation);
        Assert.Contains("removed \"list\"", change.Explanation);
    }

    [Theory]
    [InlineData("Every list and grid shall show at most 15 rows a page.", "Every list and grid shall show at most 25 rows a page.", "numbers 15 → 25")]
    [InlineData("Saving shall require a nurse to be selected.", "Saving should require a nurse to be selected.", "obligation must → may")]
    [InlineData("The map shall reload the page when a nurse is focused.", "The map shall not reload the page when a nurse is focused.", "negation changed")]
    [InlineData("Emergency dispatch places the patient first.", "Emergency dispatch places the patient first and alerts the assigned nurse by text.", "added")]
    [InlineData("Dispatch now places the patient first; the pin has a pulsing red ring.", "Dispatch now places the patient first and alerts the nurse; the pin has a pulsing red ring.", "added \"alerts\"")]
    public void A_material_change_under_the_same_id_is_modified_and_says_what_changed(string before, string after, string expected)
    {
        var existing = Existing("FR-040", "GUI-PG-01", before);
        var item = Staged("GUI-PG-01", after);

        var change = Single(SrsRequirementComparer.Compare([item], [existing]), item);

        Assert.Equal((RequirementChangeKind.Modified, "id"), (change.Kind, change.MatchBasis));
        Assert.Same(existing, change.Existing);
        Assert.Contains(expected, change.Explanation);
    }

    [Fact]
    public void A_renumbered_requirement_with_the_same_words_is_unchanged_with_the_id_change_flagged_for_confirmation()
    {
        const string legend = "A Nurses legend (top right) shall list each nurse with colour and visit count.";
        var existing = Existing("FR-025", "GUI-MP-03", legend);
        var item = Staged("GUI-MP-11", legend);

        var change = Single(SrsRequirementComparer.Compare([item], [existing]), item);

        Assert.Equal((RequirementChangeKind.Unchanged, "wording", true), (change.Kind, change.MatchBasis, change.IdChanged));
        Assert.Same(existing, change.Existing);
        Assert.Contains("confirm the mapping", change.Explanation);
        Assert.DoesNotContain(SrsRequirementComparer.Compare([item], [existing]), c => c.Kind == RequirementChangeKind.Removed);
    }

    [Fact]
    public void A_renumbered_and_changed_requirement_is_uncertain_never_new_or_merged()
    {
        var existing = Existing("FR-025", "GUI-MP-03", "A Nurses legend (top right) shall list each nurse with colour and visit count.");
        var item = Staged("GUI-MP-11", "A Nurses legend (top left) shall list each nurse with colour, visit count and 12 hour shift length.");

        var changes = SrsRequirementComparer.Compare([item], [existing]);
        var change = Single(changes, item);

        Assert.Equal(RequirementChangeKind.Uncertain, change.Kind);
        Assert.Null(change.Existing); // nothing matched until a person decides
        Assert.Equal(existing.ArtifactId, Assert.Single(change.Candidates).Candidate.ArtifactId);
        Assert.DoesNotContain(changes, c => c.Kind == RequirementChangeKind.Removed); // the candidate is not also "removed"
    }

    [Fact]
    public void A_requirement_nothing_resembles_is_new()
    {
        var existing = Existing("FR-001", "GUI-SH-01", Toolbar);
        var item = Staged("RO-01", "The Route Planner shall propose the shortest visiting order for the selected nurse's visits.");

        var change = Single(SrsRequirementComparer.Compare([item], [existing]), item);

        Assert.Equal((RequirementChangeKind.New, "none"), (change.Kind, change.MatchBasis));
        Assert.Contains("RO-01", change.Explanation);
    }

    [Fact]
    public void A_requirement_of_this_document_the_new_version_no_longer_states_is_removed()
    {
        var kept = Existing("FR-001", "GUI-SH-01", Toolbar);
        var gone = Existing("FR-039", "GUI-RP-09", "Saved schedules mode shall list saved schedules by date range and nurse, paged.");

        var changes = SrsRequirementComparer.Compare([Staged("GUI-SH-01", Toolbar)], [kept, gone]);

        var removed = Assert.Single(changes, c => c.Kind == RequirementChangeKind.Removed);
        Assert.Same(gone, removed.Existing);
        Assert.Contains("GUI-RP-09", removed.Explanation);
    }

    [Fact]
    public void Rejected_requirements_suggestions_accepted_by_a_person_and_other_documents_are_never_removed()
    {
        var rejected = Existing("FR-050", "GUI-XX-01", "Something rejected earlier.", status: ArtifactStatus.Rejected);
        var accepted = Existing("FR-044", null, "Style defaults persist for the session.", srs: false);
        var otherDocument = Existing("FR-060", "OPS-01", "Operations shall rotate logs daily.", inDocument: false);

        var changes = SrsRequirementComparer.Compare([], [rejected, accepted, otherDocument]);

        Assert.Empty(changes);
    }

    [Fact]
    public void A_rejected_requirement_with_the_same_id_is_still_that_requirement_and_never_new()
    {
        var rejected = Existing("FR-050", "GUI-XX-01", "Something rejected earlier.", status: ArtifactStatus.Rejected);
        var item = Staged("GUI-XX-01", "Something rejected earlier.");

        var change = Single(SrsRequirementComparer.Compare([item], [rejected]), item);

        Assert.Equal(RequirementChangeKind.Unchanged, change.Kind);
        Assert.Same(rejected, change.Existing);
    }

    [Fact]
    public void A_stated_requirement_matching_an_accepted_suggestion_by_words_reuses_it()
    {
        var accepted = Existing("FR-044", null, "Style defaults shall persist for the whole session.", srs: false);
        var item = Staged("GUI-ST-01", "Style defaults shall persist for the whole session.");

        var change = Single(SrsRequirementComparer.Compare([item], [accepted]), item);

        Assert.Equal((RequirementChangeKind.Unchanged, "wording", false), (change.Kind, change.MatchBasis, change.IdChanged));
        Assert.Contains("no source ID", change.Explanation);
    }

    [Fact]
    public void Same_id_but_no_recorded_source_words_is_uncertain()
    {
        var legacy = Existing("FR-003", "GUI-SH-03", "Product logo", originalText: null);
        var item = Staged("GUI-SH-03", "The app shall show the product logo (large) and a compact icon logo when collapsed.");

        var change = Single(SrsRequirementComparer.Compare([item], [legacy]), item);

        Assert.Equal(RequirementChangeKind.Uncertain, change.Kind);
        Assert.Contains("no recorded source wording", change.Explanation);
    }

    [Fact]
    public void Kinds_are_kept_apart_by_wording_and_a_kind_change_under_the_same_id_is_modified()
    {
        const string text = "Map pages load with no browser console CSP errors under script-src self.";
        var ac = Existing("RAC-012", "AC-12", text, ArtifactType.RequirementAcceptanceCriterion);

        // By wording, an FR never matches an acceptance criterion.
        var fr = Staged(null, text);
        Assert.Equal(RequirementChangeKind.New, Single(SrsRequirementComparer.Compare([fr], [ac]), fr).Kind);

        // Under the same ID, a change of kind is a modification the reviewer sees.
        var asNfr = Staged("AC-12", text, StagedRequirementKind.NonFunctional);
        var change = Single(SrsRequirementComparer.Compare([asNfr], [ac]), asNfr);
        Assert.Equal(RequirementChangeKind.Modified, change.Kind);
        Assert.Contains("now listed as a non-functional requirement", change.Explanation);
    }

    [Fact]
    public void Each_existing_requirement_is_matched_at_most_once()
    {
        var existing = Existing("FR-001", "GUI-SH-01", Toolbar);
        var first = Staged("GUI-SH-01", Toolbar);
        var copy = Staged(null, Toolbar); // the same words again, without an ID

        var changes = SrsRequirementComparer.Compare([first, copy], [existing]);

        Assert.Single(changes, c => c.Existing?.ArtifactId == existing.ArtifactId);
        Assert.NotEqual(RequirementChangeKind.Unchanged, Single(changes, copy).Kind);
    }

    [Fact]
    public void Partly_overlapping_wording_under_a_new_id_is_uncertain_with_ranked_candidates()
    {
        var toast = Existing("FR-021", "GUI-VS-14", "Every action that changes the plan shall confirm with a toast, e.g. All visits re-planned automatically.");
        var item = Staged("GUI-VS-16", "Every action that changes the plan shall confirm with a toast and offer Undo for ten seconds.");

        var change = Single(SrsRequirementComparer.Compare([item], [toast]), item);

        Assert.Equal(RequirementChangeKind.Uncertain, change.Kind);
        Assert.InRange(change.Confidence!.Value, SrsRequirementComparer.SimilarWording, SrsRequirementComparer.SameWording);
        Assert.Contains("FR-021", change.Explanation);
        Assert.Contains("a person decides", change.Explanation);
    }
}
