using AiReap.Application.Ai;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Xunit;

namespace AiReap.Tests;

// Source-ID coverage of acceptance criteria. An acceptance-criteria table holds no requirement of its
// own: each row states, in a "Covers" column, which requirements it verifies. No requirement is
// expected to cite AC-01 in sourceIds, so AC-01, AC-02 and AC-03 were reported uncovered although
// every requirement they verify was covered. They are now covered through that column, and only when
// every listed requirement is cited by a requirement that is not Rejected. Pure: no database (except
// the in-memory one), no AI call.
//
// The SRS below copies the layout of the extracted PDF this was found on: requirement tables, then an
// "Acceptance criteria" section whose heading is followed by the end of the NFR table (page flow), a
// "# Scenario Expected result Covers" header, multi-line rows with the Covers cell last, a page footer
// and the header repeated mid-table, and en-dash ranges ("VS-10–VS-13").
public class AcceptanceCriteriaTraceCoverageTests
{
    private const string Srs = """
        3. Visit scheduler
        ID Requirement
        VS-01 The system shall generate mock data on demand:
        six nurses and twenty-four patients.
        VS-10 "Auto-plan" shall assign every patient to an on-duty
        nurse.
        VS-11 Emergency patients shall be planned before all
        other patients.
        VS-12 Planning shall use priority-weighted cheapest
        insertion.
        VS-13 Hard rules: skill match, shift end, maximum visits,
        locked patients.
        VS-20 "Emergency" shall open a form for name, age,
        sector and need.
        VS-21 On "Dispatch now" the patient shall be inserted
        into the best nurse's route.
        VS-22 The system shall confirm the nurse, arrival time and
        route change.
        VS-30 The Manual planner shall let a user lock a patient to a nurse.
        5. User interface
        UI-01 Navigation shall be a top bar with only two items,
        Visit Scheduler and Route Planner.
        7. Non-functional requirements
        ID Area Requirement
        NFR-05 Security All database writes shall use parameterised SQL.
        SRS — Nurse Visit Scheduler
        Page 11 of 13
        8. Acceptance criteria
        The release is accepted when each scenario below passes.
        ID Area Requirement
        NFR-06 Security Demo identity is not authentication.
        NFR-07 Privacy Speech processing shall run on the server.
        # Scenario Expected result Covers
        AC-01
        Open the app Visit Scheduler loads with 6
        nurses and 24 patients planned;
        top bar shows only the two
        modules VS-01, UI-01
        SRS — Nurse Visit Scheduler
        Page 12 of 13
        # Scenario Expected result Covers
        AC-02
        Click Auto-plan Every patient is scheduled or
        listed in Alerts with a reason;
        emergencies are each nurse's
        first visits
        VS-10–VS-13
        AC-03
        Add an emergency in Sector G-
        9
        Toast names the nurse and
        arrival time; the pin pulses red
        on the map; other routes
        unchanged
        VS-20–VS-22
        AC-04
        Move a patient in the Manual
        planner and lock them, then
        Auto-plan
        The locked patient stays with
        the chosen nurse VS-30, VS-13
        """;

    private static readonly string[] Requirements =
        ["VS-01", "VS-10", "VS-11", "VS-12", "VS-13", "VS-20", "VS-21", "VS-22", "VS-30", "UI-01", "NFR-05", "NFR-06", "NFR-07"];

    private static (IEnumerable<string> SourceIds, bool Rejected) Req(params string[] ids) => (ids, false);
    private static (IEnumerable<string> SourceIds, bool Rejected) Rejected(params string[] ids) => (ids, true);

    // One saved requirement per requirement ID, as generation does; none cites an AC.
    private static IEnumerable<(IEnumerable<string> SourceIds, bool Rejected)> EveryRequirement(params string[] except) =>
        Requirements.Where(id => !except.Contains(id)).Select(id => Req(id));

    [Fact]
    public void Acceptance_criteria_ids_are_defined_source_ids()
    {
        var (defined, _) = SourceIdCoverage.Classify(Srs);
        Assert.Contains("AC-01", defined);
        Assert.Contains("AC-02", defined);
        Assert.Contains("AC-03", defined);
    }

    [Fact]
    public void Ac_01_02_03_trace_to_exactly_the_requirements_in_their_covers_column()
    {
        var traces = SourceIdCoverage.Traces(Srs);

        Assert.Equal(["VS-01", "UI-01"], traces["AC-01"]);
        Assert.Equal(["VS-10", "VS-11", "VS-12", "VS-13"], traces["AC-02"]);
        Assert.Equal(["VS-20", "VS-21", "VS-22"], traces["AC-03"]);
        Assert.Equal(["VS-30", "VS-13"], traces["AC-04"]);
        // Requirements are never trace rows, including the NFR rows printed under the AC heading.
        Assert.Equal(["AC-01", "AC-02", "AC-03", "AC-04"], traces.Keys.Order());
    }

    [Fact]
    public void Ac_01_02_03_are_covered_when_every_requirement_they_verify_is_covered()
    {
        var coverage = SourceIdCoverage.Compute(Srs, EveryRequirement());

        Assert.Equal(SourceIdCoverage.Complete, coverage.Status);
        Assert.Empty(coverage.Uncovered);
        Assert.Equal(Requirements.Length + 4, coverage.DefinedCount);
        Assert.Contains("AC-01", coverage.Covered);
        Assert.Contains("AC-02", coverage.Covered);
        Assert.Contains("AC-03", coverage.Covered);
        var traced = coverage.CoveredByTrace.ToDictionary(t => t.Id, t => t.TracesTo);
        Assert.Equal(["VS-01", "UI-01"], traced["AC-01"]);
        Assert.Equal(["VS-10", "VS-11", "VS-12", "VS-13"], traced["AC-02"]);
        Assert.Equal(["VS-20", "VS-21", "VS-22"], traced["AC-03"]);
    }

    [Theory]
    [InlineData("VS-01", "AC-01")]
    [InlineData("UI-01", "AC-01")]
    [InlineData("VS-11", "AC-02")] // only inside the range "VS-10–VS-13"
    [InlineData("VS-13", "AC-02")]
    [InlineData("VS-21", "AC-03")] // only inside the range "VS-20–VS-22"
    public void An_acceptance_criterion_stays_uncovered_while_any_requirement_it_verifies_is_uncovered(string missing, string ac)
    {
        var coverage = SourceIdCoverage.Compute(Srs, EveryRequirement(missing));

        Assert.Equal(SourceIdCoverage.Incomplete, coverage.Status);
        Assert.Contains(missing, coverage.Uncovered);
        Assert.Contains(ac, coverage.Uncovered);
        Assert.DoesNotContain(ac, coverage.Covered);
        Assert.DoesNotContain(coverage.CoveredByTrace, t => t.Id == ac);
    }

    [Fact]
    public void A_requirement_cited_only_by_a_rejected_requirement_does_not_cover_its_acceptance_criterion()
    {
        var requirements = EveryRequirement("VS-12").Append(Rejected("VS-12"));

        var coverage = SourceIdCoverage.Compute(Srs, requirements);

        Assert.Equal(["VS-12", "AC-02"], coverage.Uncovered);
        Assert.Equal(["VS-12"], coverage.CoveredOnlyByRejected);
    }

    [Fact]
    public void A_directly_cited_acceptance_criterion_is_covered_by_the_citation_not_listed_as_traced()
    {
        var coverage = SourceIdCoverage.Compute(Srs, EveryRequirement().Append(Req("AC-04")));

        Assert.Contains("AC-04", coverage.Covered);
        Assert.DoesNotContain(coverage.CoveredByTrace, t => t.Id == "AC-04");
        Assert.Contains(coverage.CoveredByTrace, t => t.Id == "AC-01");
    }

    [Fact]
    public void Requirements_are_never_covered_through_another_row_only_by_their_own_citation()
    {
        // Nothing cites the NFRs printed under the AC heading: they stay uncovered.
        var coverage = SourceIdCoverage.Compute(Srs, EveryRequirement("NFR-06", "NFR-07"));
        Assert.Equal(["NFR-06", "NFR-07"], coverage.Uncovered);
    }

    [Fact]
    public void Without_a_trace_column_header_a_row_that_mentions_other_ids_is_not_a_trace()
    {
        const string text = """
            ## Requirements
            FR-001 Users sign in.
            NFR-001 Sign-in shall load in 2 seconds, see FR-001
            ## Acceptance
            This document covers the release.
            AC-01 Sign in works FR-001, NFR-001
            """;

        var coverage = SourceIdCoverage.Compute(text, [Req("FR-001")]);

        Assert.Empty(SourceIdCoverage.Traces(text));
        Assert.Equal(["NFR-001", "AC-01"], coverage.Uncovered);
    }

    [Fact]
    public void A_trace_column_ends_at_the_next_section_heading()
    {
        const string text = """
            ## Acceptance criteria
            | ID | Scenario | Covers |
            | AC-01 | Sign in works | FR-001 |
            ## Further requirements
            NFR-001 Sign-in shall load in 2 seconds once FR-001 passes
            ## Requirements
            FR-001 Users sign in.
            """;

        var coverage = SourceIdCoverage.Compute(text, [Req("FR-001")]);

        Assert.Equal(["AC-01"], coverage.CoveredByTrace.Select(t => t.Id));
        Assert.Equal(["NFR-001"], coverage.Uncovered);
    }

    [Theory]
    [InlineData("| AC-01 | Sign in works | AC-02 |")]          // another row of the same table is not a requirement
    [InlineData("| AC-01 | Sign in works | FR-001, FR-999 |")] // FR-999 is not defined in the source
    [InlineData("| AC-01 | Sign in works | |")]                // traces to nothing
    public void A_row_without_a_valid_trace_stays_uncovered(string row)
    {
        var text = $"""
            ## Requirements
            FR-001 Users sign in.
            ## Acceptance criteria
            | ID | Scenario | Covers |
            {row}
            | AC-02 | Sign out works | FR-001 |
            """;

        var coverage = SourceIdCoverage.Compute(text, [Req("FR-001")]);

        Assert.Contains("AC-01", coverage.Uncovered);
        Assert.Equal(["AC-02"], coverage.CoveredByTrace.Select(t => t.Id));
    }

    [Fact]
    public async Task The_saved_coverage_of_a_source_covers_ac_01_02_03_and_leaves_requirements_unchanged()
    {
        var db = new InMemoryAiReapDb();
        var source = new RequirementSource { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), RawText = Srs };
        db.RequirementSources.Add(source);
        var payloads = new List<string>();
        foreach (var id in Requirements)
        {
            var type = id.StartsWith("NFR") ? ArtifactType.NonFunctionalRequirement : ArtifactType.FunctionalRequirement;
            var json = $$"""{"SourceIds":["{{id}}"],"Evidence":[{"From":"srs","Quote":"q","SourceId":"{{id}}","Status":"verified"}]}""";
            payloads.Add(json);
            db.Artifacts.Add(new Artifact { Id = Guid.NewGuid(), ProjectId = source.ProjectId, RequirementSourceId = source.Id, ArtifactType = type, DataJson = json });
        }

        var coverage = await SourceIdCoverage.ForSourceAsync(db, source, CancellationToken.None);

        Assert.Equal(SourceIdCoverage.Complete, coverage.Status);
        Assert.Equal(["AC-01", "AC-02", "AC-03", "AC-04"], coverage.CoveredByTrace.Select(t => t.Id));
        // Read-only: no requirement is added and no saved sourceIds or evidence change.
        Assert.Equal(Requirements.Length, db.Artifacts.Count());
        Assert.Equal(payloads, db.Artifacts.Select(a => a.DataJson).ToList());
    }

    [Theory]
    [InlineData("VS-10–VS-13", new[] { "VS-10", "VS-11", "VS-12", "VS-13" })]
    [InlineData("VS-20 — VS-22", new[] { "VS-20", "VS-21", "VS-22" })]
    [InlineData("RP-01 - RP-03", new[] { "RP-01", "RP-02", "RP-03" })]
    [InlineData("VS-30, VS-13", new[] { "VS-30", "VS-13" })]          // a list, not a range
    [InlineData("VS-13–UI-15", new[] { "VS-13", "UI-15" })]          // different families
    [InlineData("VS-13–VS-10", new[] { "VS-13", "VS-10" })]          // falling
    [InlineData("REQ-3.1–REQ-3.4", new[] { "REQ-3.1", "REQ-3.4" })]  // dotted numbers are not expanded
    public void Id_ranges_expand_between_ids_of_one_family(string text, string[] expected)
    {
        Assert.Equal(expected, SrsIdExtractor.References(text).Select(r => r.Id));
    }

    // Found on a Nurse Route SRS v1.2 upload (2026-12-09): AC-04's Covers cell wrapped inside the ID GUI-MP-10
    // ("GUI-VS-01–03, 14, GUI-" / "MP-10"). The dangling "GUI-" made the cell line look like a new row defined by
    // GUI-VS-01, so GUI-VS-01 - a functional requirement of 3.2 - became an acceptance criterion (a traceability row),
    // AC-04 lost its Covers, and "MP-10" passed for an ID the document defines.
    private const string WrappedCoversSrs = """
        3. Functional requirements
        3.2 Visit Scheduler
        ID Requirement Priority
        GUI-VS-01 A one-row toolbar shall show: title, Visit date, Auto-plan, Fill
        gaps and Style. Every button shall have an icon and a tooltip.
        M
        GUI-VS-02 Fill gaps shall be disabled when every patient of the selected day is scheduled. M
        GUI-VS-03 A KPI strip shall show, for the selected day: Nurses on duty and Patients. M
        GUI-VS-14 Every action that changes the plan shall confirm with a toast. M
        3.3 Schedule map
        ID Requirement Priority
        GUI-MP-10 The map shall play the new day after a re-plan. M
        6. Acceptance criteria
        # Scenario Covers
        AC-03 Side panel = Hidden shows a full-width map.
        GUI-VS-02
        AC-04 Auto-plan re-plans the day, the KPI strip updates, the map plays the new
        day and a toast appears. Fill gaps is disabled when nothing is waiting.
        GUI-VS-01–03, 14, GUI-
        MP-10
        SRS — Voice Resource Management GUI Enhancement · v1.2
        Page 16 of 20
        AC-05 Emergency → Dispatch now places the patient first.
        GUI-VS-14
        """;

    [Fact]
    public void A_covers_cell_wrapped_inside_an_id_stays_the_cell_of_its_row()
    {
        var traces = SourceIdCoverage.Traces(WrappedCoversSrs);

        Assert.False(traces.ContainsKey("GUI-VS-01"));
        Assert.Equal(["GUI-VS-01", "GUI-VS-02", "GUI-VS-03", "GUI-VS-14", "GUI-MP-10"], traces["AC-04"]);

        var inventory = SourceRequirementInventory.Build(WrappedCoversSrs);
        Assert.Equal(SourceRequirementInventory.Functional, inventory.KindOf("GUI-VS-01"));
        Assert.Equal(SourceRequirementInventory.AcceptanceCriterion, inventory.KindOf("AC-04"));
        Assert.Null(inventory.KindOf("MP-10"));
        Assert.DoesNotContain("MP-10", SourceIdCoverage.Classify(WrappedCoversSrs).Defined);
    }

    [Fact]
    public void A_wrapped_half_id_the_document_does_not_define_is_not_joined_but_never_starts_a_row()
    {
        // "XY-10" is defined nowhere, so "GUI-" + "XY-10" is not joined; the cell line is still no row of GUI-VS-01.
        var srs = WrappedCoversSrs.Replace("MP-10\n", "XY-10\n");

        Assert.False(SourceIdCoverage.Traces(srs).ContainsKey("GUI-VS-01"));
        Assert.Equal(SourceRequirementInventory.Functional, SourceRequirementInventory.Build(srs).KindOf("GUI-VS-01"));
    }

    [Theory]
    [InlineData("GUI-VS-01–03, 14, GUI-\nMP-10\nnext", "GUI-VS-01–03, 14, GUI-MP-10\n\nnext")]
    [InlineData("FR-01 GUI-\n  MP-10 rest", "FR-01 GUI-MP-10\n  rest")]
    [InlineData("The pre-\nMP-10 x", "The pre-\nMP-10 x")]            // prose, not a line of IDs
    [InlineData("FR-01, GUI-\nZZ-10", "FR-01, GUI-\nZZ-10")]            // GUI-ZZ-10 is not defined
    public void Wrapped_ids_are_joined_only_in_a_line_of_ids_and_only_to_a_defined_id(string text, string expected)
    {
        Assert.Equal(expected, SrsIdExtractor.JoinWrappedIds(text + "\nGUI-MP-10 The map shall play.").Replace("\nGUI-MP-10 The map shall play.", ""));
    }
}
