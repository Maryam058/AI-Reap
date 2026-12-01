using System.Text.Json;
using System.Text.Json.Nodes;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Artifacts.Payloads;
using AiReap.Application.Common;
using AiReap.Domain.Common;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using Xunit;

namespace AiReap.Tests;

// An extracted requirement whose cited quote was too short to check ("Every button", "Generate new data")
// although its stored originalText is the source's own words: the sentence of that text containing the
// quote is checked instead (RequirementEvidence.ExpandShortQuotes), at generation and by the one-off
// Administrator re-check (RequirementEvidenceRecheckService). Nothing else may change: other quotes and
// failures, statuses, approved items. Pure / InMemoryAiReapDb: no SQL Server, no AI call.
public class ShortQuoteEvidenceTests
{
    // Shaped like the Nurse Route SRS (GUI-VS-01 and GUI-VS-13).
    private const string Srs =
        "## 3.2 Visit Scheduler\n\n" +
        "GUI-VS-01 A one-row toolbar shall show: title, Visit date (DD/MM/YYYY), Auto-plan (primary), Fill gaps, Emergency, Patients, Nurses, " +
        "Manual, Timeline, Data, Auto re-plan toggle and Style. Every button shall have an icon and a tooltip.\n" +
        "GUI-VS-13 The Data popover shall offer sliders for Nurses (2–12) and Patients (4–60) and \"Generate new data\", which re-plans and shows a toast.\n";

    private const string Vs01Text =
        "A one-row toolbar shall show: title, Visit date (DD/MM/YYYY), Auto-plan (primary), Fill gaps, Emergency, Patients, Nurses, Manual, " +
        "Timeline, Data, Auto re-plan toggle and Style. Every button shall have an icon and a tooltip.";

    private const string Vs13Text =
        "The Data popover shall offer sliders for Nurses (2–12) and Patients (4–60) and \"Generate new data\", which re-plans and shows a toast.";

    private static readonly RequirementEvidence Checker = RequirementEvidence.Create(Srs);

    private static List<EvidenceQuotePayload> Checked(params EvidenceQuotePayload[] quotes) => Checker.Assess(quotes).Quotes;

    private static EvidenceQuotePayload Srs1(string quote, string? sourceId) => new() { From = "srs", Quote = quote, SourceId = sourceId };

    // ---- the expansion itself ---------------------------------------------------------------------

    [Fact]
    public void A_too_short_quote_is_replaced_by_the_verified_sentence_of_the_original_text_that_contains_it()
    {
        var before = Checked(Srs1("\"Generate new data\",", "GUI-VS-13"));
        Assert.Equal("too_short", Assert.Single(before).Reason);

        var (status, quotes) = Checker.ExpandShortQuotes(before, Vs13Text, "GUI-VS-13");

        Assert.Equal("verified", status);
        var quote = Assert.Single(quotes);
        Assert.Equal("verified", quote.Status);
        Assert.Null(quote.Reason);
        Assert.Equal(Vs13Text, quote.Quote);
        Assert.Equal("\"Generate new data\",", quote.ExpandedFrom);
        Assert.Equal("GUI-VS-13", quote.SourceId);
        Assert.Equal("srs", quote.From);
        // The numbers the short quote could not support are now in a verified quote.
        Assert.Empty(RequirementEvidence.UnsupportedNumbers("Nurse count 2–12; patient count 4–60", quotes));
    }

    [Fact]
    public void The_shortest_sentence_containing_the_quote_is_used_not_the_whole_original_text()
    {
        var (status, quotes) = Checker.ExpandShortQuotes(Checked(Srs1("Every button", "GUI-VS-01")), Vs01Text, "GUI-VS-01");

        Assert.Equal("verified", status);
        Assert.Equal("Every button shall have an icon and a tooltip.", Assert.Single(quotes).Quote);
        Assert.Equal("Every button", quotes[0].ExpandedFrom);
    }

    [Fact]
    public void With_no_cited_id_the_requirements_own_id_is_where_the_sentence_must_verify()
    {
        var (status, quotes) = Checker.ExpandShortQuotes(Checked(Srs1("Every button", null)), Vs01Text, "GUI-VS-01");
        Assert.Equal("verified", status);
        Assert.Null(quotes[0].SourceId);
        Assert.Equal("Every button", quotes[0].ExpandedFrom);
    }

    [Fact]
    public void Nothing_is_expanded_when_the_sentence_does_not_verify_in_the_source_or_at_the_cited_id()
    {
        // Original text that is not the source's words (never stored by extraction, but never trusted here either).
        var invented = Checker.ExpandShortQuotes(Checked(Srs1("Every button", "GUI-VS-01")), "Every button shall glow when pressed by a nurse.", "GUI-VS-01");
        Assert.Equal("unverified", invented.Status);
        Assert.Equal("too_short", invented.Quotes[0].Reason);
        Assert.Null(invented.Quotes[0].ExpandedFrom);

        // The right words, but cited under another requirement's ID.
        var elsewhere = Checker.ExpandShortQuotes(Checked(Srs1("Every button", "GUI-VS-13")), Vs01Text, "GUI-VS-13");
        Assert.Equal("unverified", elsewhere.Status);
        Assert.Equal("too_short", elsewhere.Quotes[0].Reason);
    }

    [Fact]
    public void Nothing_is_expanded_when_the_original_text_does_not_contain_the_quote_or_is_missing()
    {
        var notContained = Checker.ExpandShortQuotes(Checked(Srs1("Every icon", "GUI-VS-01")), Vs01Text, "GUI-VS-01");
        Assert.Equal("too_short", notContained.Quotes[0].Reason);

        var noOriginal = Checker.ExpandShortQuotes(Checked(Srs1("Every button", "GUI-VS-01")), null, "GUI-VS-01");
        Assert.Equal("too_short", noOriginal.Quotes[0].Reason);
    }

    [Fact]
    public void Only_too_short_srs_quotes_change_every_other_result_is_kept_as_the_same_object()
    {
        var quotes = Checked(
            Srs1("Every button", "GUI-VS-01"),
            Srs1("The toolbar shall be bright purple and animated at all times", "GUI-VS-01"));
        var notFound = quotes[1];
        Assert.Equal("unverified", notFound.Status);
        Assert.NotEqual("too_short", notFound.Reason);

        var (status, result) = Checker.ExpandShortQuotes(quotes, Vs01Text, "GUI-VS-01");

        Assert.Equal("unverified", status); // a genuinely unfound quote still blocks
        Assert.Equal("verified", result[0].Status);
        Assert.Same(notFound, result[1]);

        var clarification = new EvidenceQuotePayload { From = "clarification", Quote = "Every button", Ref = "CQ-1", Status = "unverified", Reason = "too_short" };
        Assert.Same(clarification, Checker.ExpandShortQuotes([clarification], Vs01Text, "GUI-VS-01").Quotes[0]);

        var verified = Checked(Srs1("Every button shall have an icon and a tooltip", "GUI-VS-01"));
        Assert.Same(verified[0], Checker.ExpandShortQuotes(verified, Vs01Text, "GUI-VS-01").Quotes[0]);
    }

    [Fact]
    public void An_expanded_quote_is_withheld_with_the_rest_of_the_quote_text_for_a_restricted_caller()
    {
        var (status, quotes) = Checker.ExpandShortQuotes(Checked(Srs1("Every button", "GUI-VS-01")), Vs01Text, "GUI-VS-01");
        var json = JsonSerializer.Serialize(new FunctionalRequirementPayload { Evidence = quotes, EvidenceStatus = status, EvidenceCheck = RequirementEvidence.CheckVersion });

        var redacted = JsonNode.Parse(RequirementEvidenceFields.RedactForRestrictedCaller(json))!.AsObject();

        var quote = redacted["Evidence"]!.AsArray()[0]!.AsObject();
        Assert.False(quote.ContainsKey("Quote"));
        Assert.False(quote.ContainsKey("ExpandedFrom"));
        Assert.True(quote["QuoteWithheld"]!.GetValue<bool>());
        Assert.Equal("verified", quote["Status"]!.GetValue<string>());
    }

    // ---- approval refusal wording -------------------------------------------------------------------

    [Fact]
    public void The_refusal_names_a_remedy_that_resolves_each_blocker_it_actually_has()
    {
        var unverified = RequirementApprovalEvidence.ApprovalRefusal("FR-020", new RequirementApprovalEvidence.Assessment([RequirementApprovalEvidence.EvidenceUnverified], false, null));
        Assert.StartsWith("FR-020 cannot be approved: evidence-unverified (a cited source quote was not found in the text it cites).", unverified);
        Assert.Contains("an Administrator can re-check its evidence", unverified);
        Assert.DoesNotContain("NFR target", unverified);
        Assert.EndsWith("Otherwise reject it with a reason.", unverified);

        var target = RequirementApprovalEvidence.ApprovalRefusal("NFR-004", new RequirementApprovalEvidence.Assessment([RequirementApprovalEvidence.TargetUnconfirmed], false, null));
        Assert.Contains("Confirm the NFR target first.", target);
        Assert.DoesNotContain("re-check", target);

        var missing = RequirementApprovalEvidence.ApprovalRefusal("FR-1", new RequirementApprovalEvidence.Assessment([RequirementApprovalEvidence.EvidenceMissing], false, null));
        Assert.Contains("record its origin as derived or assumed", missing);
    }

    // ---- the one-off re-check -------------------------------------------------------------------------

    private sealed class Admin : ICurrentUser
    {
        public string UserId => "admin";
        public bool IsInRole(string role) => role == Roles.Administrator;
    }

    private sealed class World
    {
        public InMemoryAiReapDb Db { get; } = new();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid SourceId { get; } = Guid.NewGuid();

        public World()
        {
            Db.RequirementSources.Add(new RequirementSource { Id = SourceId, ProjectId = ProjectId, RawText = Srs });
        }

        public Artifact Fr(string code, string quote, string sourceId, string originalText, ArtifactStatus status = ArtifactStatus.AiGenerated, string inputs = "Nurse count 2–12; patient count 4–60")
        {
            var quotes = Checker.Assess([Srs1(quote, sourceId)]).Quotes;
            var payload = new FunctionalRequirementPayload
            {
                Inputs = inputs, Processing = "Generate new data", OriginalId = sourceId, OriginalText = originalText, RequirementOrigin = "explicit",
                Evidence = quotes, EvidenceStatus = RequirementEvidence.Unverified, EvidenceCheck = RequirementEvidence.CheckVersion,
                UnsupportedNumbers = RequirementEvidence.UnsupportedNumbers(inputs, quotes)
            };
            var artifact = new Artifact
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, RequirementSourceId = SourceId, ArtifactType = ArtifactType.FunctionalRequirement,
                Code = code, Title = code, Status = status, Origin = ArtifactOrigin.Ai, CurrentVersion = 1, CreatedByUserId = "ba",
                ApprovedVersion = status == ArtifactStatus.Approved ? 1 : null, DataJson = JsonSerializer.Serialize(payload),
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            };
            Db.Artifacts.Add(artifact);
            return artifact;
        }

        public RequirementEvidenceRecheckService Service() => new(Db, new Admin());
    }

    [Fact]
    public async Task A_preview_reports_the_change_and_writes_nothing()
    {
        var world = new World();
        var fr = world.Fr("FR-020", "\"Generate new data\",", "GUI-VS-13", Vs13Text);
        var before = fr.DataJson;

        var result = await world.Service().RecheckAsync(world.ProjectId, apply: false);

        Assert.False(result.Applied);
        Assert.Equal(1, result.Checked);
        var change = Assert.Single(result.Changed);
        Assert.Equal("FR-020", change.Code);
        Assert.Equal(("unverified", "verified"), (change.EvidenceStatusBefore, change.EvidenceStatusAfter));
        Assert.Equal(new RecheckedQuote("\"Generate new data\",", Vs13Text), Assert.Single(change.Quotes));
        Assert.Equal(["2–12", "4–60"], change.UnsupportedNumbersBefore);
        Assert.Empty(change.UnsupportedNumbersAfter);
        Assert.Null(change.NewVersion);

        Assert.Equal(before, fr.DataJson);
        Assert.Equal(1, fr.CurrentVersion);
        Assert.Equal(0, world.Db.SaveCount);
        Assert.Empty(InMemoryAiReapDb.Rows(world.Db.ArtifactVersions));
    }

    [Fact]
    public async Task Applied_each_changed_requirement_gets_a_new_version_keeps_its_status_and_becomes_approvable()
    {
        var world = new World();
        var fr20 = world.Fr("FR-020", "\"Generate new data\",", "GUI-VS-13", Vs13Text);
        var fr08 = world.Fr("FR-008", "Every button", "GUI-VS-01", Vs01Text, ArtifactStatus.UnderReview, inputs: "Visit date");
        Assert.True(RequirementApprovalEvidence.Assess(ArtifactType.FunctionalRequirement, fr20.DataJson).Blocks);

        var result = await world.Service().RecheckAsync(world.ProjectId, apply: true);

        Assert.True(result.Applied);
        Assert.Equal(["FR-020", "FR-008"], result.Changed.Select(c => c.Code));
        Assert.All(result.Changed, c => Assert.Equal(2, c.NewVersion));
        Assert.Equal(1, world.Db.SaveCount);

        Assert.Equal((ArtifactStatus.AiGenerated, 2), (fr20.Status, fr20.CurrentVersion));
        Assert.Equal((ArtifactStatus.UnderReview, 2), (fr08.Status, fr08.CurrentVersion));
        Assert.False(RequirementApprovalEvidence.Assess(ArtifactType.FunctionalRequirement, fr20.DataJson).Blocks);
        Assert.False(RequirementApprovalEvidence.Assess(ArtifactType.FunctionalRequirement, fr08.DataJson).Blocks);

        var payload = JsonNode.Parse(fr20.DataJson)!.AsObject();
        Assert.Equal("verified", payload["EvidenceStatus"]!.GetValue<string>());
        Assert.Empty(payload["UnsupportedNumbers"]!.AsArray());
        Assert.Equal(Vs13Text, payload["OriginalText"]!.GetValue<string>()); // the rest of the record is untouched
        Assert.Equal("explicit", payload["RequirementOrigin"]!.GetValue<string>());

        var versions = InMemoryAiReapDb.Rows(world.Db.ArtifactVersions);
        Assert.Equal(2, versions.Count);
        Assert.All(versions, v =>
        {
            Assert.Equal(2, v.VersionNumber);
            Assert.Equal(RequirementEvidenceRecheckService.VersionReason, v.Reason);
            Assert.Equal("admin", v.ChangedByUserId);
        });
        Assert.Equal(fr20.DataJson, versions.Single(v => v.ArtifactId == fr20.Id).DataSnapshotJson);
    }

    [Fact]
    public async Task Approved_items_and_items_with_nothing_to_expand_are_left_alone_and_a_second_run_changes_nothing()
    {
        var world = new World();
        var approved = world.Fr("FR-001", "Every button", "GUI-VS-01", Vs01Text, ArtifactStatus.Approved);
        var unrelated = world.Fr("FR-002", "Every icon", "GUI-VS-01", Vs01Text); // not in the original text
        var fixable = world.Fr("FR-003", "Every button", "GUI-VS-01", Vs01Text);
        var approvedJson = approved.DataJson;
        var unrelatedJson = unrelated.DataJson;

        var first = await world.Service().RecheckAsync(world.ProjectId, apply: true);
        Assert.Equal(["FR-003"], first.Changed.Select(c => c.Code));
        Assert.Equal(2, first.Checked); // the approved one is not even looked at
        Assert.Equal(approvedJson, approved.DataJson);
        Assert.Equal(unrelatedJson, unrelated.DataJson);
        Assert.Equal(1, approved.CurrentVersion);
        Assert.Equal(1, unrelated.CurrentVersion);

        var second = await world.Service().RecheckAsync(world.ProjectId, apply: true);
        Assert.Empty(second.Changed);
        Assert.Equal(2, fixable.CurrentVersion);
    }
}
