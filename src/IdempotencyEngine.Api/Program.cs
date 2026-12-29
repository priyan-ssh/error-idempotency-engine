using System.Text.Json;
using IdempotencyEngine.Api.Middleware;
using IdempotencyEngine.Data.Extensions;
using IdempotencyEngine.Data.Services.Onnx;
using IdempotencyEngine.Domain.Extensions;
using IdempotencyEngine.Domain.Interfaces;
using IdempotencyEngine.Domain.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Configure Logging (Console only; never log raw error text)
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

// Configure & Validate Options on Startup
builder.Services.AddOptions<EmbeddingOptions>()
    .BindConfiguration("EmbeddingOptions")
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<OnnxHardwareOptions>()
    .BindConfiguration("OnnxHardwareOptions")
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<IngestionOptions>()
    .BindConfiguration(IngestionOptions.SectionName)
    .ValidateDataAnnotations()
    .Validate(
        o => o.KnnMatchThreshold < o.KnnReviewThreshold,
        "Ingestion:KnnMatchThreshold must be strictly less than KnnReviewThreshold.")
    .ValidateOnStart();

// Register Domain Services
builder.Services.AddDomainServices();

// Register Data Services, Repositories, and Embedding Infrastructure
builder.Services.AddDataServices(builder.Configuration);

// ProblemDetails + ExceptionHandler
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// Add Controllers with snake_case JSON (dictionary keys untouched)
builder.Services.AddControllers()
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    })
    .ConfigureApiBehaviorOptions(o =>
    {
        o.InvalidModelStateResponseFactory = context =>
        {
            var isJsonParseFailure = context.ModelState.Keys.Any(k => string.IsNullOrEmpty(k) || k == "$");
            var statusCode = isJsonParseFailure
                ? StatusCodes.Status400BadRequest
                : StatusCodes.Status422UnprocessableEntity;

            var problemDetails = new ValidationProblemDetails(context.ModelState)
            {
                Type = "https://tools.ietf.org/html/rfc7807#section-3.1",
                Title = isJsonParseFailure ? "Malformed request body" : "Validation failed",
                Status = statusCode,
                Instance = context.HttpContext.Request.Path
            };
            problemDetails.Extensions["traceId"] = context.HttpContext.TraceIdentifier;

            return new ObjectResult(problemDetails) { StatusCode = statusCode };
        };
    });

var app = builder.Build();

// Run Database Migrations and Embedding Warm-Up on Startup
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var migrationRunner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();
    var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
    var connectionString = config.GetConnectionString("DefaultConnection");

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "ConnectionStrings:DefaultConnection is not configured. Set the ConnectionStrings__DefaultConnection environment variable (scripts/run-api.sh sets a local default).");
    }

    logger.LogInformation("Executing startup database migrations...");
    if (!migrationRunner.RunMigrations(connectionString))
    {
        logger.LogError("Database migrations failed!");
        throw new InvalidOperationException("Database migrations failed.");
    }

    var hwOptions = scope.ServiceProvider.GetRequiredService<IOptions<OnnxHardwareOptions>>().Value;
    var embeddingProvider = scope.ServiceProvider.GetRequiredService<IEmbeddingProvider>();
    NpuProbe.VerifyWarmup(
        hwOptions,
        () => embeddingProvider.GenerateEmbeddingAsync("startup warmup probe").GetAwaiter().GetResult(),
        logger);
}

app.UseExceptionHandler();

app.MapControllers();

app.Run();

public partial class Program { }
