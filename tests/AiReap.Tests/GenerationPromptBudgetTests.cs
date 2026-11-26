using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AiReap.Application.Ai;
using AiReap.Application.Ai.Pipeline;
using AiReap.Domain.Entities;
using AiReap.Domain.Enums;
using AiReap.Infrastructure.Ai;
using AiReap.Tests.SrsEval;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AiReap.Tests;

// RequirementGeneration-v6 must fit the same request budgets v5 did. The SQL-backed split-run tests
// (GroundedGenerationTests, SourceIdCoverageIntegrationTests, ChunkedRequirementGenerationTests) run the
// generation prompt through Groq's bounded budget (8,000 tokens per request, 4,000 reserved for output);
// a longer system prompt makes their parts - or the single part and its repair - go over it. These are
// the same stacks and sources, offline: the REAL generation service over InMemoryAiReapDb, real Gemini/
// Groq clients over fake HTTP. No AI provider, no SQL Server, no network.
public class GenerationPromptBudgetTests
{
    private const string GeminiKey = "AIzaSyTESTTESTTESTTESTTESTTESTTESTTEST12";
    private const string GroqKey = "gsk_TESTTESTTESTTESTTESTTESTTESTTESTTESTTESTTESTTESTTEST";
    private const int InputBudget = 8000 - 4000;
    private static readonly Regex PartPattern = new(@"This is part (\d+) of (\d+)\.");

    private sealed class Http(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public ConcurrentQueue<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Enqueue(body);
            return respond(body);
        }
    }

    // As GroundedGenerationTests.GroqStack: Gemini cooling down, every part goes to Groq's bounded budget.
    private static (IAiChatClient Client, Http Groq) GroqStack(Func<string, HttpResponseMessage> groq)
    {
        var geminiHttp = new Http(_ => throw new InvalidOperationException("Gemini must not be called."));
        var groqHttp = new Http(groq);
        var resilience = new AiResilienceOptions { BaseDelayMilliseconds = 0 };
        Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;
        var cooldown = new AiProviderCooldown();
        cooldown.CoolDown("Gemini", DateTimeOffset.UtcNow.AddHours(1));
        var client = new FallbackAiChatClient(
            new ResilientAiChatClient(new GeminiAiChatClient(new HttpClient(geminiHttp), Options.Create(new GeminiOptions { ApiKey = GeminiKey })),
                "Gemini", resilience.WithoutRateLimitRetry(), NullLogger.Instance, NoDelay), "Gemini",
            new RequestBudgetAiChatClient(
                new ResilientAiChatClient(new GroqAiChatClient(new HttpClient(groqHttp), Options.Create(new GroqOptions { ApiKey = GroqKey })),
                    "Groq", resilience, NullLogger.Instance, NoDelay), "Groq",
                "Ai:Groq:MaxRequestTokens", 8000, 4000, NullLogger.Instance, 8, "Ai:Groq:MaxChunkedParts"), "Groq",
            cooldown, TimeSpan.FromHours(1), NullLogger.Instance);
        return (client, groqHttp);
    }

    private static string UserPrompt(string groqBody) => JsonNode.Parse(groqBody)!["messages"]![1]!["content"]!.GetValue<string>();

    private static int PartOf(string groqBody) => PartPattern.Match(UserPrompt(groqBody)) is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;

    // As GroundedGenerationTests.PartGeneration: every part restates "Request leave" with its own quote and
    // adds an FR quoting section 1.
    private static HttpResponseMessage PartGeneration(string groqBody)
    {
        var part = PartOf(groqBody);
        var own = Regex.Match(UserPrompt(groqBody), @"Managers see their team calendar for area \d+").Value;
        var content = GroundedGenerationTests.Response(
        [
            GroundedGenerationTests.FrItem("Request leave", "explicit", new JsonArray(GroundedGenerationTests.Quote("srs", own))),
            GroundedGenerationTests.FrItem($"Record leave for part {part}", "explicit",
                new JsonArray(GroundedGenerationTests.Quote("srs", "Employees see their balance for area 1")))
        ]);
        return GroqAiChatClientTests.Json(GroqAiChatClientTests.Success(content));
    }

    private static (InMemoryAiReapDb Db, RequirementSource Source) World(string text)
    {
        var db = new InMemoryAiReapDb();
        var project = new Project { Id = Guid.NewGuid(), Name = "Budget", CreatedByUserId = "phase0-offline-user" };
        var source = new RequirementSource
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, SourceType = RequirementSourceType.Paste, RawText = text, CreatedByUserId = "phase0-offline-user"
        };
        db.Projects.Add(project);
        db.RequirementSources.Add(source);
        return (db, source);
    }

    private static RequirementGenerationService Service(IAiChatClient client, InMemoryAiReapDb db) =>
        new(client, db, new OfflineCurrentUser(), new AllowAllProjectAccess(), new NoDocumentsRetriever(), new BatchModeOff(),
            NullLogger<RequirementGenerationService>.Instance);

    [Fact]
    public void The_v7_system_prompt_is_no_longer_than_v5_and_keeps_its_extraction_instructions()
    {
        var prompt = (string)typeof(RequirementGenerationService)
            .GetField("SystemPrompt", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetRawConstantValue()!;
        // v5 was 4,852 characters; the split-run budgets above were sized with it.
        Assert.True(prompt.Length <= 4_852, $"The generation system prompt is {prompt.Length} characters; v5 was 4,852.");
        Assert.True(PromptBudgetReducer.EstimateTokens(prompt) < InputBudget / 2);

        foreach (var instruction in new[]
                 {
                     "EXTRACT the requirements it states. Do not suggest or add any.", "split, merge or repeat one", "originalText",
                     "verbatim", "originalPriority", "statedAcceptanceCriteria", "covers", "coversSourceIds", "not the nearest heading",
                     "originalCategory", "targetOrigin", "Never present a proposed target as stated",
                     "requirementOrigin", "Leave out anything inferred or assumed", "evidence", "Never paraphrase", "sourceIds", "dependsOnSourceIds",
                     "businessObjectiveCodes", "sourceReferences", "Never invent"
                 })
        {
            Assert.Contains(instruction, string.Join(' ', prompt.Split((char[])['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)));
        }

        // The user-story stage's routing key (StubAiChatClient, PromptRoutingTests) never appears here.
        Assert.DoesNotContain("acceptanceCriteria", prompt);
        Assert.DoesNotContain("userStories", prompt);
        Assert.DoesNotContain("suggestedRequirements", prompt); // v7: extraction never generates
    }

    // GroundedGenerationTests.A_split_run_checks_every_quote_against_the_full_source_and_merges_duplicate_evidence
    // and SourceIdCoverageIntegrationTests.A_split_run_reports_coverage_over_the_whole_source, offline.
    [Fact]
    public async Task A_split_groq_run_sends_every_part_within_the_request_budget()
    {
        var (client, groq) = GroqStack(PartGeneration);
        var (db, source) = World(ChunkedAnalysisTests.StructuredSource(9_000));

        var result = await Service(client, db).GenerateAsync(source.Id);

        var parts = groq.Bodies.Count;
        Assert.InRange(parts, 2, 8);
        Assert.Equal(parts + 1, result.FunctionalRequirements.Count);
        Assert.All(groq.Bodies, b =>
        {
            var messages = JsonNode.Parse(b)!["messages"]!.AsArray();
            var input = PromptBudgetReducer.EstimateTokens(messages[0]!["content"]!.GetValue<string>())
                        + PromptBudgetReducer.EstimateTokens(messages[1]!["content"]!.GetValue<string>()) + PromptBudgetReducer.RequestOverheadTokens;
            Assert.True(input <= InputBudget, $"A Groq part of ~{input} tokens exceeds the {InputBudget}-token input budget.");
        });
    }

    private sealed class RefusesWholeRequestClient : IUncondensedAiChatClient
    {
        public List<string> PartPrompts { get; } = new();
        public string ModelName => "groq:openai/gpt-oss-120b";

        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default) =>
            CompleteUncondensedAsync(systemPrompt, userPrompt, cancellationToken);

        public Task<string> CompleteUncondensedAsync(string systemPrompt, string userPrompt, CancellationToken cancellationToken = default)
        {
            if (!userPrompt.Contains("This is part 1 of 1."))
            {
                throw new AiRequestOverBudgetException("Groq", InputBudget, InputBudget + 1);
            }

            PartPrompts.Add(userPrompt);
            return Task.FromResult("{\"functionalRequirements\":[],\"nonFunctionalRequirements\":[]}");
        }
    }

    // ChunkedRequirementGenerationTests.Single_part_returning_no_functional_requirements_fails_clearly_after_one_repair_and_saves_nothing,
    // offline: the source still fits in one part, so the failure is the invalid output (after one repair), not the budget.
    [Fact]
    public async Task A_one_part_source_still_fits_one_part_and_fails_on_invalid_output_after_one_repair()
    {
        const string tinyPrompt = """
            You are a requirements engineer. Respond with ONLY a single JSON object matching exactly this shape:
            {"functionalRequirements": [{"title": "string", "actor": "string"}], "nonFunctionalRequirements": []}
            """;
        var client = new RefusesWholeRequestClient();
        var (db, source) = World(ChunkedAnalysisTests.StructuredSource(1_500, tinyPrompt));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Service(client, db).GenerateAsync(source.Id));

        Assert.IsNotType<AiStageOverBudgetException>(ex);
        Assert.Contains("functionalRequirements must contain at least 1 item(s)", ex.ToString());
        Assert.Equal(2, client.PartPrompts.Count); // the part and its one repair attempt
        Assert.Empty(InMemoryAiReapDb.Rows(db.Artifacts));
    }
}
