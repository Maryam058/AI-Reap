using System.Text;
using AiReap.Api.Auth;
using AiReap.Api.Authorization;
using AiReap.Api.ErrorHandling;
using AiReap.Api.Serialization;
using AiReap.Api.Startup;
using AiReap.Application.Agents;
using AiReap.Application.Agents.Implementations;
using AiReap.Application.Ai.Pipeline;
using AiReap.Application.Artifacts;
using AiReap.Application.Audit;
using AiReap.Application.Common;
using AiReap.Application.Dashboard;
using AiReap.Application.Sdlc;
using AiReap.Application.Knowledge;
using AiReap.Application.Lifecycle;
using AiReap.Application.LifecycleReview;
using AiReap.Application.Notifications;
using AiReap.Application.Projects;
using AiReap.Application.RequirementSources;
using AiReap.Application.Traceability;
using AiReap.Domain.Common;
using AiReap.Infrastructure;
using AiReap.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers(options => options.Filters.Add<ProjectMembershipFilter>())
    // Timestamps are stored as UTC; emit them with an explicit "Z" so clients don't read them as local time.
    .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddHttpContextAccessor();

// Order matters: tried in registration order, first to claim the exception wins.
builder.Services.AddExceptionHandler<ProjectAccessDeniedExceptionHandler>();
builder.Services.AddExceptionHandler<ApplicationExceptionHandler>();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddScoped<IProjectAccessService, ProjectAccessService>();
builder.Services.AddScoped<IProjectService, ProjectService>();
builder.Services.AddScoped<IRequirementSourceService, RequirementSourceService>();
builder.Services.AddScoped<IArtifactService, ArtifactService>();
builder.Services.AddScoped<ISuggestedRequirementService, SuggestedRequirementService>();
builder.Services.AddScoped<IRequirementAnalysisService, RequirementAnalysisService>();
builder.Services.AddScoped<IClarificationService, ClarificationService>();
builder.Services.AddScoped<IRequirementGenerationService, RequirementGenerationService>();
builder.Services.AddScoped<IAiPlanService, AiPlanService>();
builder.Services.AddScoped<IAiChunkRunService, AiChunkRunService>();
// Batched runs reach each operation through the service that owns it (same prompt, rules, persistence).
builder.Services.AddScoped<IChunkRunOperation>(sp => (RequirementAnalysisService)sp.GetRequiredService<IRequirementAnalysisService>());
builder.Services.AddScoped<IChunkRunOperation>(sp => (RequirementGenerationService)sp.GetRequiredService<IRequirementGenerationService>());
builder.Services.AddScoped<IUserStoryService, UserStoryService>();
builder.Services.AddScoped<IBusinessRuleService, BusinessRuleService>();
builder.Services.AddScoped<IRequirementQualityService, RequirementQualityService>();
builder.Services.AddScoped<IConflictDetectionService, ConflictDetectionService>();
builder.Services.AddScoped<ISolutionDesignService, SolutionDesignService>();
builder.Services.AddScoped<IDatabaseDesignService, DatabaseDesignService>();
builder.Services.AddScoped<IApiDesignService, ApiDesignService>();
builder.Services.AddScoped<IImplementationPlanningService, ImplementationPlanningService>();
builder.Services.AddScoped<ITestGenerationService, TestGenerationService>();
builder.Services.AddScoped<IDashboardService, DashboardService>();
builder.Services.AddScoped<ISdlcProgressService, SdlcProgressService>();
builder.Services.AddScoped<ILifecycleEvidenceService, LifecycleEvidenceService>();
builder.Services.AddScoped<IProjectLifecycleService, ProjectLifecycleService>();
builder.Services.AddScoped<ILifecycleReviewService, LifecycleReviewService>();
builder.Services.AddScoped<LifecycleNotifications>();
builder.Services.AddScoped<ExitCheckGuidanceService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IArtifactWorkService, ArtifactWorkService>();
builder.Services.AddScoped<ITraceabilityService, TraceabilityService>();
builder.Services.AddScoped<IImpactAnalysisService, ImpactAnalysisService>();
builder.Services.AddScoped<IAuditTrailService, AuditTrailService>();
builder.Services.AddScoped<IDocumentService, DocumentService>();
builder.Services.AddScoped<IKnowledgeRetriever, KnowledgeRetriever>();
builder.Services.AddScoped<ICopilotService, CopilotService>();

// Â§36 â€” the agent chain. Registration order is irrelevant; AgentOrchestrator sorts by AgentKind.
builder.Services.AddScoped<IAgent, RequirementsAgent>();
builder.Services.AddScoped<IAgent, AnalysisAgent>();
builder.Services.AddScoped<IAgent, ArchitectureAgent>();
builder.Services.AddScoped<IAgent, DevelopmentPlanningAgent>();
builder.Services.AddScoped<IAgent, QaAgent>();
builder.Services.AddScoped<IAgent, ReviewAgent>();
builder.Services.AddScoped<IAgentOrchestrator, AgentOrchestrator>();

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.AddSingleton<JwtTokenService>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddHostedService<ClarificationWarmup>();

// Secrets are never committed: they come from `dotnet user-secrets` (Development) or environment
// variables (ConnectionStrings__Default, Jwt__Key, Ai__Gemini__ApiKey). See README "Configuration".
if (string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Default")))
{
    throw new InvalidOperationException(
        "ConnectionStrings:Default is not configured. Set it with `dotnet user-secrets set \"ConnectionStrings:Default\" \"...\" " +
        "--project src/AiReap.Api` or the ConnectionStrings__Default environment variable.");
}

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();
if (string.IsNullOrWhiteSpace(jwtOptions.Key))
{
    throw new InvalidOperationException(
        "Jwt:Key is not configured. Set it with `dotnet user-secrets set \"Jwt:Key\" \"<64+ random characters>\" --project src/AiReap.Api` " +
        "or the Jwt__Key environment variable.");
}

// A short key is brute-forceable, and the placeholder that used to be committed to the repository
// is public - neither may sign tokens outside a developer's own machine.
if (!builder.Environment.IsDevelopment()
    && (Encoding.UTF8.GetByteCount(jwtOptions.Key) < 32 || jwtOptions.Key.StartsWith("dev-only-signing-key", StringComparison.Ordinal)))
{
    throw new InvalidOperationException(
        "Jwt:Key is too short or is the public development placeholder. Configure a random key of at least 32 bytes for this environment.");
}

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Key))
        };
        options.Events = new JwtBearerEvents { OnTokenValidated = TokenValidation.ValidateUserStillCurrentAsync };
    });

// Every [Authorize] endpoint needs a signed-in user who has been assigned one of the five roles.
// Public sign-up creates accounts with no role, so a self-registered account can sign in but
// can do nothing until an Administrator assigns one (UsersController).
builder.Services.AddAuthorization(options =>
{
    options.DefaultPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireRole(Roles.All)
        .Build();
});

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "AI-REAP API", Version = "v1" });

    var securityScheme = new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Paste a JWT access token from /api/auth/login."
    };
    options.AddSecurityDefinition("Bearer", securityScheme);
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        { new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }, Array.Empty<string>() }
    });
});

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? Array.Empty<string>())
            .AllowAnyHeader()
            .AllowAnyMethod());
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Roles and the first administrator are needed in every environment, not just Development.
using (var scope = app.Services.CreateScope())
{
    await RoleSeeder.SeedAsync(scope.ServiceProvider);
    await AdminBootstrapper.EnsureAdministratorAsync(scope.ServiceProvider, app.Configuration);
}

app.UseExceptionHandler();

app.UseHttpsRedirection();

app.UseCors();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();

// Exposed for WebApplicationFactory-based integration tests.
public partial class Program { }
