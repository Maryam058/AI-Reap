using AiReap.Api.Authorization;
using AiReap.Application.Artifacts;
using AiReap.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AiReap.Api.Controllers;

// Administrator-only: re-check the evidence of a project's unverified, not yet approved requirements
// whose cited quote was too short to check (RequirementEvidenceRecheckService). A preview by default;
// ?apply=true writes the changes as new versions. Project membership is enforced for {projectId}
// routes by ProjectMembershipFilter.
[ApiController]
[Authorize(Roles = Roles.Administrator)]
public class RequirementEvidenceController : ControllerBase
{
    private readonly IRequirementEvidenceRecheckService _recheck;

    public RequirementEvidenceController(IRequirementEvidenceRecheckService recheck)
    {
        _recheck = recheck;
    }

    [HttpPost("api/projects/{projectId:guid}/requirements/evidence-recheck")]
    [Capability("Administer", "Re-check requirement evidence against the source", 115)]
    public async Task<ActionResult<RequirementEvidenceRecheckResponse>> Recheck(Guid projectId, [FromQuery] bool apply = false, CancellationToken cancellationToken = default)
    {
        return Ok(await _recheck.RecheckAsync(projectId, apply, cancellationToken));
    }
}
