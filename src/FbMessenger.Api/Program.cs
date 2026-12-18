using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.OpenApi;
using Serilog;
using FbMessenger.Api.Services;
using FbMessenger.Automation;

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .WriteTo.File("logs/api-.log", rollingInterval: RollingInterval.Day)
    .CreateLogger();

try
{
    Log.Information("Starting Facebook Messenger API");

    var builder = WebApplication.CreateBuilder(args);

    // Hosts such as Railway pass the port to listen on in $PORT.
    var port = Environment.GetEnvironmentVariable("PORT");
    if (!string.IsNullOrWhiteSpace(port))
    {
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
    }

    // Every /api call except health and info needs this key in the X-Api-Key header. It is optional only in Development,
    // so a deployed API can never run open to the internet.
    var apiKey = builder.Configuration["Api:Key"];
    if (string.IsNullOrWhiteSpace(apiKey) && !builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException("Set Api:Key (environment variable Api__Key) before running outside Development.");
    }

    builder.Host.UseSerilog();

    builder.Services.AddControllers()
        .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new() { Title = "Facebook Messenger API", Version = "v1" });
        c.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = "X-Api-Key",
            Description = "API key (Api:Key setting)"
        });
        c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("ApiKey", document)] = []
        });
    });

    // Storage: PostgreSQL when DATABASE_URL is set (required in the Docker image), else files in Facebook:StateDir.
    builder.Services.AddSingleton<StateStorage>();
    builder.Services.AddHostedService<StorageInitializer>();

    // Automation: one browser profile, shared by sends and API logins.
    builder.Services.AddSingleton<SessionManager>();
    builder.Services.AddSingleton(sp => new CommenterRegistry(sp.GetRequiredService<StateStorage>().Documents));
    builder.Services.AddSingleton(sp => new PostStore(sp.GetRequiredService<StateStorage>().Documents));
    builder.Services.AddSingleton<FacebookAutomation>();
    builder.Services.AddSingleton<LoginService>();
    builder.Services.AddSingleton<SendJobStore>();
    builder.Services.AddSingleton<SendJobFactory>();
    builder.Services.AddSingleton(sp => new JobQueue(sp.GetRequiredService<SendJobStore>(),
        sp.GetRequiredService<SendJobFactory>(), sp.GetRequiredService<PostStore>(), sp.GetRequiredService<ILogger<JobQueue>>()));
    builder.Services.AddHostedService<JobWorker>();

    builder.Services.AddCors(options =>
    {
        options.AddDefaultPolicy(policy =>
        {
            policy.AllowAnyOrigin()
                  .AllowAnyMethod()
                  .AllowAnyHeader();
        });
    });

    var app = builder.Build();

    // Swagger stays on in every environment; the API key protects the endpoints themselves.
    app.UseSwagger();
    app.UseSwaggerUI();

    app.UseSerilogRequestLogging();
    app.UseCors();

    if (!string.IsNullOrWhiteSpace(apiKey))
    {
        var expected = Encoding.UTF8.GetBytes(apiKey);
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            var needsKey = path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) &&
                           !path.Equals("/api/Messages/health", StringComparison.OrdinalIgnoreCase) &&
                           !path.Equals("/api/info", StringComparison.OrdinalIgnoreCase);

            if (needsKey)
            {
                var given = Encoding.UTF8.GetBytes(context.Request.Headers["X-Api-Key"].ToString());
                if (!CryptographicOperations.FixedTimeEquals(given, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Missing or invalid X-Api-Key header" });
                    return;
                }
            }

            await next();
        });
    }
    else
    {
        Log.Warning("Api:Key is not set: the API is open (allowed only in Development)");
    }

    app.MapControllers();

    Log.Information("API is ready. Navigate to /swagger for API documentation");
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}
