using System.Threading.RateLimiting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Picme.Components;
using Picme.Data;
using Picme.Endpoints;
using Picme.Services;

var builder = WebApplication.CreateBuilder(args);

var envPort = Environment.GetEnvironmentVariable("PORT");
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")) &&
    int.TryParse(envPort, out var port) && port > 0)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 104_857_600; // 100 MB
});

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.ForwardLimit = 2;
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 104_857_600; // 100 MB
});

var runtimeConnectionString = DatabaseConnectionHelper.GetRuntimeConnectionString(builder.Configuration);
var migrationsConnectionString = DatabaseConnectionHelper.GetMigrationsConnectionString(builder.Configuration);

builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseNpgsql(runtimeConnectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            DatabaseConnectionHelper.MigrationsHistoryTable,
            DatabaseConnectionHelper.SchemaName)));

builder.Services.AddScoped(sp =>
    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireLowercase = true;
        options.Password.RequireDigit = true;
        options.Password.RequiredLength = 8;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.AllowedForNewUsers = true;
        options.User.RequireUniqueEmail = true;
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddIdentityCookies();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/account/login";
    options.AccessDeniedPath = "/account/login";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest
        : CookieSecurePolicy.Always;
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
});

builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.HttpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.HttpContext.Response.ContentType = "application/json";
            await context.HttpContext.Response.WriteAsJsonAsync(
                new { error = "rate_limited", message = "Too many requests. Please wait a moment and try again." },
                cancellationToken);
        }
        else
        {
            context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
            await context.HttpContext.Response.WriteAsync(
                "Too many requests. Please wait a moment and try again.",
                cancellationToken);
        }
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        if (HttpMethods.IsPost(httpContext.Request.Method) &&
            (httpContext.Request.Path.Equals("/account/login", StringComparison.OrdinalIgnoreCase) ||
             httpContext.Request.Path.Equals("/account/register", StringComparison.OrdinalIgnoreCase)))
        {
            var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var key = $"auth:{ip}:{httpContext.Request.Path.Value?.ToLowerInvariant()}";
            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(5),
                QueueLimit = 0,
                AutoReplenishment = true
            });
        }

        return RateLimitPartition.GetNoLimiter("default");
    });

    options.AddPolicy("pin-unlock", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"pin:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(5),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    options.AddPolicy("upload", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"upload:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    options.AddPolicy("selfie", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter($"selfie:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 15,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });
});
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddDataProtection()
    .SetApplicationName("Picme")
    .PersistKeysToDbContext<AppDbContext>();

var s3StorageOptions = S3StorageOptions.TryFromConfiguration(builder.Configuration);
if (s3StorageOptions is not null)
{
    builder.Services.AddSingleton(s3StorageOptions);
    builder.Services.AddSingleton<IStorageService, S3StorageService>();
}
else if (builder.Environment.IsDevelopment() ||
         string.Equals(builder.Configuration["Storage:Provider"], "Local", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IStorageService, LocalStorageService>();
}
else
{
    throw new InvalidOperationException(
        "Missing S3 storage configuration for Production. Link a Railway Storage Bucket " +
        "(AWS_ENDPOINT_URL, AWS_S3_BUCKET_NAME or BUCKET, AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY) " +
        "or explicitly set Storage:Provider=Local.");
}
builder.Services.AddSingleton<QuotaService>();
builder.Services.AddSingleton<AlbumService>();
builder.Services.AddSingleton<AlbumAccessService>();
builder.Services.AddSingleton<FaceRecognitionService>();
builder.Services.AddSingleton<IFaceIndexingQueue, FaceIndexingQueue>();

builder.Services.AddHostedService<FaceIndexingWorker>();
builder.Services.AddHostedService<AlbumCleanupWorker>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

var migrationOptions = new DbContextOptionsBuilder<AppDbContext>()
    .UseNpgsql(migrationsConnectionString, npgsql =>
        npgsql.MigrationsHistoryTable(
            DatabaseConnectionHelper.MigrationsHistoryTable,
            DatabaseConnectionHelper.SchemaName))
    .Options;

await using (var migrationDb = new AppDbContext(migrationOptions))
{
    await migrationDb.Database.MigrateAsync();
}

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(self), microphone=(), geolocation=()";
        headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: https://i.imgur.com; font-src 'self'; media-src 'self' blob:; connect-src 'self' ws: wss: data:; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";
        return Task.CompletedTask;
    });
    await next();
});

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapAccountEndpoints();
app.MapAlbumEndpoints();
app.MapPhotoEndpoints();

app.MapGet("/health", () => Results.Ok(new { status = "healthy" })).AllowAnonymous();

app.MapGet("/health/ready", async (IDbContextFactory<AppDbContext> dbFactory, CancellationToken ct) =>
{
    try
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var canConnect = await db.Database.CanConnectAsync(ct);
        return canConnect
            ? Results.Ok(new { status = "ready" })
            : Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch
    {
        return Results.Json(new { status = "unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).AllowAnonymous();

app.Run();
