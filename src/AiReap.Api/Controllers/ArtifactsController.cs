using AiReap.Api.Authorization;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Domain.Common;
using AiReap.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiReap.Api.Controllers;

[ApiController]
[Authorize]
public class ArtifactsController : ControllerBase
{
    private const string WriterRoles = $"{Roles.Administrator},{Roles.BusinessAnalyst}";
    private const string ReviewerRoles = $"{Roles.Administrator},{Roles.BusinessAnalyst},{Roles.Reviewer}";
    private const string NfrConfirmerRoles = $"{Roles.BusinessAnalyst},{Roles.Reviewer}";
    // §4 — "QA: view requirements and generate/manage test cases". QA may author test cases only;
    // Update enforces that restriction per artifact.
    private const string WriterOrQaRoles = $"{Roles.Administrator},{Roles.BusinessAnalyst},{Roles.QA}";
    // Which of these may record on a given artifact (Developer: tasks, QA: tests) is checked per artifact.
    private const string WorkRecorderRoles = $"{Roles.Administrator},{Roles.Developer},{Roles.QA}";

    private readonly IArtifactService _artifacts;
    private readonly IUserStoryService _userStoryService;
    private readonly ITestGenerationService _testGenerationService;
    private readonly IArtifactWorkService _work;
    private readonly ISuggestedRequirementService _suggestions;

    public ArtifactsController(
        IArtifactService artifacts, IUserStoryService userStoryService, ITestGenerationService testGenerationService, IArtifactWorkService work,
        ISuggestedRequirementService suggestions)
    {
        _artifacts = artifacts;
        _userStoryService = userStoryService;
        _testGenerationService = testGenerationService;
        _work = work;
        _suggestions = suggestions;
    }

    [HttpGet("api/projects/{projectId:guid}/artifacts")]
    public async Task<ActionResult<IReadOnlyList<ArtifactResponse>>> GetForProject(
        Guid projectId, [FromQuery] ArtifactType? type, [FromQuery] Guid? requirementSourceId, CancellationToken cancellationToken)
    {
        return Ok(await _artifacts.GetForProjectAsync(projectId, type, requirementSourceId, cancellationToken));
    }

    [HttpGet("api/artifacts/{id:guid}")]
    public async Task<ActionResult<ArtifactResponse>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var artifact = await _artifacts.GetByIdAsync(id, cancellationToken);
        return artifact is null ? NotFound() : Ok(artifact);
    }

    // §23 — human edit; creates a new version rather than overwriting history.
    [HttpPatch("api/artifacts/{id:guid}")]
    [Authorize(Roles = WriterOrQaRoles)]
    [Capability("Author", "Edit artifacts (QA: test cases only)", 50)]
    public async Task<ActionResult<ArtifactResponse>> Update(Guid id, UpdateArtifactRequest request, CancellationToken cancellationToken)
    {
        if (!User.IsInRole(Roles.Administrator) && !User.IsInRole(Roles.BusinessAnalyst))
        {
            var existing = await _artifacts.GetByIdAsync(id, cancellationToken);
            if (existing is null)
            {
                return NotFound();
            }

            if (existing.ArtifactType != ArtifactType.TestCase)
            {
                return Forbid();
            }
        }

        var updated = await _artifacts.UpdateAsync(id, request, cancellationToken);
        return updated is null ? NotFound() : Ok(updated);
    }

    // §24 — Approved/Rejected are review decisions, gated to reviewer-capable roles.
    [HttpPatch("api/artifacts/{id:guid}/status")]
    [Authorize(Roles = ReviewerRoles)]
    [Capability("Review", "Approve, reject and update artifact status", 70)]
    public async Task<ActionResult<ArtifactResponse>> UpdateStatus(Guid id, UpdateArtifactStatusRequest request, CancellationToken cancellationToken)
    {
        var updated = await _artifacts.UpdateStatusAsync(id, request, cancellationToken);
        return updated is null ? NotFound() : Ok(updated);
    }

    // §8 — answering a clarification question.
    [HttpPost("api/artifacts/{id:guid}/clarification-answer")]
    [Authorize(Roles = WriterRoles)]
    public async Task<ActionResult<ArtifactResponse>> AnswerClarification(Guid id, ClarificationAnswerRequest request, CancellationToken cancellationToken)
    {
        var updated = await _artifacts.AnswerClarificationAsync(id, request, cancellationToken);
        return updated is null ? NotFound() : Ok(updated);
    }

    // An AI-suggested requirement is added to the project's requirements only by a person accepting it:
    // a new FR/NFR in Draft, still to be reviewed and approved. Authoring decisions, so writer roles.
    [HttpPost("api/artifacts/{id:guid}/suggestion/accept")]
    [Authorize(Roles = WriterRoles)]
    [Capability("Author", "Accept an AI-suggested requirement (adds it as a draft requirement)", 51)]
    public async Task<ActionResult<AcceptSuggestionResult>> AcceptSuggestion(Guid id, AcceptSuggestionRequest request, CancellationToken cancellationToken)
    {
        var accepted = await _suggestions.AcceptAsync(id, request, cancellationToken);
        return accepted is null ? NotFound() : Ok(accepted);
    }

    [HttpPost("api/artifacts/{id:guid}/suggestion/reject")]
    [Authorize(Roles = WriterRoles)]
    [Capability("Author", "Reject an AI-suggested requirement (with a reason)", 51)]
    public async Task<ActionResult<ArtifactResponse>> RejectSuggestion(Guid id, RejectSuggestionRequest request, CancellationToken cancellationToken)
    {
        var rejected = await _suggestions.RejectAsync(id, request, cancellationToken);
        return rejected is null ? NotFound() : Ok(rejected);
    }

    // REAP-045 — confirming an NFR's proposed target. Requirement validation, not approval, so
    // Administrator is not included; the service also refuses the NFR's own author.
    [HttpPost("api/artifacts/{id:guid}/nfr-confirmation")]
    [Authorize(Roles = NfrConfirmerRoles)]
    [Capability("Review", "Confirm an NFR target (not one they authored)", 72)]
    public async Task<ActionResult<ArtifactResponse>> ConfirmNfrTarget(Guid id, ConfirmNfrTargetRequest request, CancellationToken cancellationToken)
    {
        var updated = await _artifacts.ConfirmNfrTargetAsync(id, request, cancellationToken);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpGet("api/artifacts/{id:guid}/versions")]
    public async Task<ActionResult<IReadOnlyList<ArtifactVersionResponse>>> GetVersions(Guid id, CancellationToken cancellationToken)
    {
        return Ok(await _artifacts.GetVersionsAsync(id, cancellationToken));
    }

    // §24 — review decisions (who approved/rejected which version, with comment).
    [HttpGet("api/artifacts/{id:guid}/reviews")]
    public async Task<ActionResult<IReadOnlyList<ArtifactReviewResponse>>> GetReviews(Guid id, CancellationToken cancellationToken)
    {
        return Ok(await _artifacts.GetReviewsAsync(id, cancellationToken));
    }

    // §17/§4 — comment-only review of the artifact's current version (any project member). It neither
    // approves nor rejects; recorded under the reviewer's role, it is how a Developer reviews a design.
    [HttpPost("api/artifacts/{id:guid}/reviews")]
    [Capability("Review", "Comment-only review of an artifact (e.g. a Developer's design review)", 75)]
    public async Task<ActionResult<ArtifactReviewResponse>> AddCommentReview(Guid id, CommentReviewRequest request, CancellationToken cancellationToken)
    {
        var review = await _artifacts.AddCommentReviewAsync(id, request.Comment, cancellationToken);
        return review is null ? NotFound() : StatusCode(StatusCodes.Status201Created, review);
    }

    // Implementation / verification evidence: a Developer completes an approved task, QA records an
    // approved test case's outcome. Recorded beside the artifact; its content and approval are untouched.
    [HttpPost("api/artifacts/{id:guid}/work-records")]
    [Authorize(Roles = WorkRecorderRoles)]
    [Capability("Author", "Record task completion (Developer) and test outcomes (QA)", 55)]
    public async Task<ActionResult<ArtifactWorkRecordResponse>> RecordWork(Guid id, RecordWorkRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return StatusCode(StatusCodes.Status201Created, await _work.RecordAsync(id, request, cancellationToken));
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpGet("api/artifacts/{id:guid}/work-records")]
    public async Task<ActionResult<IReadOnlyList<ArtifactWorkRecordResponse>>> GetWork(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _work.GetAsync(id, cancellationToken));
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [HttpGet("api/artifacts/{id:guid}/relationships")]
    public async Task<ActionResult<IReadOnlyList<ArtifactRelationshipResponse>>> GetRelationships(Guid id, CancellationToken cancellationToken)
    {
        return Ok(await _artifacts.GetRelationshipsAsync(id, cancellationToken));
    }

    // REAP-046 — user story {id} depends on another user story. A relationship, not an edit: no new
    // version, no change to status or approval.
    [HttpPost("api/artifacts/{id:guid}/dependencies")]
    [Authorize(Roles = WriterRoles)]
    [Capability("Author", "Link user story dependencies", 52)]
    public async Task<ActionResult<ArtifactRelationshipResponse>> AddDependency(Guid id, AddDependencyRequest request, CancellationToken cancellationToken)
    {
        var added = await _artifacts.AddDependencyAsync(id, request, cancellationToken);
        return added is null ? NotFound() : StatusCode(StatusCodes.Status201Created, added);
    }

    [HttpDelete("api/artifacts/{id:guid}/dependencies/{targetId:guid}")]
    [Authorize(Roles = WriterRoles)]
    public async Task<ActionResult> RemoveDependency(Guid id, Guid targetId, CancellationToken cancellationToken)
    {
        return await _artifacts.RemoveDependencyAsync(id, targetId, cancellationToken) ? NoContent() : NotFound();
    }

    // §13 — only valid when id is a UserStory artifact. ?onlyIfMissing=true (the Analysis "Generate missing
    // acceptance criteria" run) leaves a story that already has criteria alone and returns an empty list.
    [HttpPost("api/artifacts/{id:guid}/generate-acceptance-criteria")]
    [Authorize(Roles = WriterRoles)]
    public async Task<ActionResult> GenerateAcceptanceCriteria(Guid id, CancellationToken cancellationToken, [FromQuery] bool onlyIfMissing = false)
    {
        var created = await _userStoryService.GenerateAcceptanceCriteriaAsync(id, onlyIfMissing, cancellationToken);
        GenerationCountHeaders.Write(Response, created);
        return created is null ? NotFound("Artifact not found or is not a UserStory.") : Ok(created);
    }

    // §12 — user stories for ONE functional requirement (Analysis: "Generate User Story" on its card), each linked to it.
    // Only if missing: a requirement that already has a user story (not rejected or retired) is left alone - no AI call,
    // an empty list - so a repeated click or a retry never adds a second set. Nothing existing is changed.
    [HttpPost("api/artifacts/{id:guid}/generate-user-stories")]
    [Authorize(Roles = WriterRoles)]
    public async Task<ActionResult> GenerateUserStoriesForRequirement(Guid id, CancellationToken cancellationToken)
    {
        var created = await _userStoryService.GenerateStoriesForRequirementAsync(id, cancellationToken);
        GenerationCountHeaders.Write(Response, created);
        return created is null ? NotFound("Artifact not found or is not a functional requirement.") : Ok(created);
    }

    // §20 — only valid when id is a functional or non-functional requirement artifact.
    [HttpPost("api/artifacts/{id:guid}/generate-test-cases")]
    [Authorize(Roles = WriterOrQaRoles)]
    public async Task<ActionResult> GenerateTestCases(Guid id, CancellationToken cancellationToken)
    {
        var created = await _testGenerationService.GenerateAsync(id, cancellationToken);
        GenerationCountHeaders.Write(Response, created);
        return created is null ? NotFound("Artifact not found or is not a functional or non-functional requirement.") : Ok(created);
    }
}
