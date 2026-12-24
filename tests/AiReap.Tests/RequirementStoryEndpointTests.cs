using System.Reflection;
using AiReap.Api.Controllers;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AiReap.Tests;

// Analysis "Generate User Story" on a functional requirement card: POST api/artifacts/{id}/generate-user-stories only
// exposes UserStoryService.GenerateStoriesForRequirementAsync (one requirement, only if missing, linked to it; its
// behaviour is covered in SrsImpactAndIncrementalGenerationTests). Here: route, roles and the HTTP mapping.
public class RequirementStoryEndpointTests
{
    private static MethodInfo Action => typeof(ArtifactsController).GetMethod(nameof(ArtifactsController.GenerateUserStoriesForRequirement))!;

    [Fact]
    public void Route_and_roles_match_the_other_story_generation_requests()
    {
        Assert.Equal("api/artifacts/{id:guid}/generate-user-stories", Action.GetCustomAttribute<HttpPostAttribute>()!.Template);
        var roles = Action.GetCustomAttribute<AuthorizeAttribute>()!.Roles!.Split(',', StringSplitOptions.TrimEntries);
        Assert.Equal(new[] { Roles.Administrator, Roles.BusinessAnalyst }.Order(), roles.Order());

        // Same roles as the per-story acceptance-criteria request it sits beside.
        var criteria = typeof(ArtifactsController).GetMethod(nameof(ArtifactsController.GenerateAcceptanceCriteria))!;
        Assert.Equal(criteria.GetCustomAttribute<AuthorizeAttribute>()!.Roles, Action.GetCustomAttribute<AuthorizeAttribute>()!.Roles);
    }

    [Fact]
    public async Task Not_a_functional_requirement_is_404_and_a_result_is_200_with_the_generated_stories()
    {
        var stories = new FakeStories();
        var controller = new ArtifactsController(null!, stories, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        stories.Result = null;
        Assert.IsType<NotFoundObjectResult>(await controller.GenerateUserStoriesForRequirement(Guid.NewGuid(), default));

        var id = Guid.NewGuid();
        stories.Result = [];
        var ok = Assert.IsType<OkObjectResult>(await controller.GenerateUserStoriesForRequirement(id, default));
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<ArtifactResponse>>(ok.Value));
        Assert.Equal(2, stories.Calls.Count);
        Assert.Equal(id, stories.Calls[^1]);
    }

    private sealed class FakeStories : IUserStoryService
    {
        public IReadOnlyList<ArtifactResponse>? Result;
        public List<Guid> Calls { get; } = [];

        public Task<IReadOnlyList<ArtifactResponse>?> GenerateStoriesForRequirementAsync(Guid functionalRequirementId, CancellationToken cancellationToken = default)
        {
            Calls.Add(functionalRequirementId);
            return Task.FromResult(Result);
        }

        public Task<IReadOnlyList<ArtifactResponse>> GenerateStoriesAsync(Guid requirementSourceId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Source-level generation must not be called.");

        public Task<IReadOnlyList<ArtifactResponse>?> GenerateAcceptanceCriteriaAsync(Guid userStoryArtifactId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not used.");

        public Task<IReadOnlyList<ArtifactResponse>?> GenerateAcceptanceCriteriaAsync(Guid userStoryArtifactId, bool onlyIfMissing, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Not used.");
    }
}
