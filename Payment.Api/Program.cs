using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Polly;
using Polly.Extensions.Http;
using Serilog;
using Payment.Api.Application.Interfaces;
using Payment.Api.Infrastructure.Configuration;
using Payment.Api.Infrastructure.External;
using Payment.Api.Infrastructure.Messaging;
using Payment.Api.Infrastructure.Persistence;
using PaymentService = Payment.Api.Application.Services.PaymentService;

var builder = WebApplication.CreateBuilder(args);

// ================================
// Serilog Configuration
// ================================
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "Payment.Api")
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .CreateLogger();

builder.Host.UseSerilog();

// ================================
// Configuration Binding
// ================================
builder.Services.Configure<PaytrSettings>(builder.Configuration.GetSection(PaytrSettings.SectionName));
builder.Services.Configure<KafkaSettings>(builder.Configuration.GetSection(KafkaSettings.SectionName));

// ================================
// Database Configuration
// ================================
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
builder.Services.AddDbContext<PaymentDbContext>(options =>
{
    options.UseNpgsql(connectionString, npgsqlOptions =>
    {
        npgsqlOptions.EnableRetryOnFailure(
            maxRetryCount: 3,
            maxRetryDelay: TimeSpan.FromSeconds(10),
            errorCodesToAdd: null);
    });
});

// ================================
// Repository & Unit of Work
// ================================
builder.Services.AddScoped<IUnitOfWork, UnitOfWork>();

// ================================
// Application Services
// ================================
builder.Services.AddScoped<PaymentService>();

// ================================
// PayTR HTTP Client with Resilience
// ================================
var paytrSettings = builder.Configuration.GetSection(PaytrSettings.SectionName).Get<PaytrSettings>() ?? new PaytrSettings();

builder.Services.AddHttpClient<IPaytrService, PaytrService>(client =>
{
    client.BaseAddress = new Uri(paytrSettings.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(paytrSettings.TimeoutSeconds);
    client.DefaultRequestHeaders.Add("Accept", "application/json");
})
.AddPolicyHandler(GetRetryPolicy())
.AddPolicyHandler(GetCircuitBreakerPolicy());

// ================================
// Kafka Producer & Consumers
// ================================
builder.Services.AddSingleton<IEventPublisher, KafkaProducer>();
builder.Services.AddHostedService<OrderCreatedConsumer>();
builder.Services.AddHostedService<OutboxPublisherWorker>();

// ================================
// OpenTelemetry Configuration
// ================================
var serviceName = builder.Configuration["OpenTelemetry:ServiceName"] ?? "Payment.Api";
var otlpEndpoint = builder.Configuration["OpenTelemetry:OtlpEndpoint"];

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(serviceName))
    .WithTracing(tracing =>
    {
        tracing
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();

        if (!string.IsNullOrEmpty(otlpEndpoint))
        {
            tracing.AddOtlpExporter(options => options.Endpoint = new Uri(otlpEndpoint));
        }
        else
        {
            tracing.AddConsoleExporter();
        }
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();

        if (!string.IsNullOrEmpty(otlpEndpoint))
        {
            metrics.AddOtlpExporter(options => options.Endpoint = new Uri(otlpEndpoint));
        }
        else
        {
            metrics.AddConsoleExporter();
        }
    });

// ================================
// Health Checks
// ================================
var kafkaSettings = builder.Configuration.GetSection(KafkaSettings.SectionName).Get<KafkaSettings>() ?? new KafkaSettings();

builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString!, name: "postgres", tags: new[] { "db", "ready" })
    .AddKafka(config =>
    {
        config.BootstrapServers = kafkaSettings.BootstrapServers;
        if (!string.IsNullOrEmpty(kafkaSettings.SaslUsername))
        {
            config.SecurityProtocol = Enum.Parse<Confluent.Kafka.SecurityProtocol>(kafkaSettings.SecurityProtocol, true);
            config.SaslMechanism = Enum.Parse<Confluent.Kafka.SaslMechanism>(kafkaSettings.SaslMechanism, true);
            config.SaslUsername = kafkaSettings.SaslUsername;
            config.SaslPassword = kafkaSettings.SaslPassword;
        }
    }, name: "kafka", tags: new[] { "messaging", "ready" });

// ================================
// API Configuration
// ================================
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new Microsoft.OpenApi.Models.OpenApiInfo
    {
        Title = "Payment API",
        Version = "v1",
        Description = "Payment Service API for e-commerce platform with PayTR integration"
    });
});

var app = builder.Build();

// ================================
// Database Migration (Development only)
// ================================
if (app.Environment.IsDevelopment())
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
    try
    {
        await db.Database.MigrateAsync();
        Log.Information("Database migration completed successfully");
    }
    catch (Exception ex)
    {
        Log.Warning(ex, "Database migration failed. Ensure database is running.");
    }
}

// ================================
// Middleware Pipeline
// ================================
app.UseSerilogRequestLogging(options =>
{
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        diagnosticContext.Set("RequestHost", httpContext.Request.Host.Value);
        diagnosticContext.Set("UserAgent", httpContext.Request.Headers.UserAgent.ToString());
    };
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHealthChecks("/health");
app.UseHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});
app.UseHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false // Just checks if app responds
});

app.UseAuthorization();
app.MapControllers();

Log.Information("Payment.Api starting up...");

try
{
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    await Log.CloseAndFlushAsync();
}

// ================================
// Polly Policies
// ================================
static IAsyncPolicy<HttpResponseMessage> GetRetryPolicy()
{
    return HttpPolicyExtensions
        .HandleTransientHttpError()
        .OrResult(msg => msg.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        .WaitAndRetryAsync(3, retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)));
}

static IAsyncPolicy<HttpResponseMessage> GetCircuitBreakerPolicy()
{
    return HttpPolicyExtensions
        .HandleTransientHttpError()
        .CircuitBreakerAsync(5, TimeSpan.FromSeconds(30));
}
