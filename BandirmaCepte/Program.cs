// Program.cs - ASP.NET Core Web API setup
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using System.Text.Json.Serialization;
using BandirmaCepte;
using BandirmaCepte.Data;
using BandirmaCepte.Models;
using Microsoft.OpenApi.Models;

var builder = WebApplication.CreateBuilder(args);

// Load local secrets from .env when present. Existing appsettings/environment values take precedence.
var envFilePath = Path.Combine(builder.Environment.ContentRootPath, ".env");
if (File.Exists(envFilePath))
{
    var dotenvValues = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
    foreach (var rawLine in File.ReadLines(envFilePath))
    {
        var line = rawLine.Trim().TrimStart('\uFEFF');
        if (line.Length == 0 || line.StartsWith('#')) continue;
        if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
            line = line[7..].TrimStart();

        var separator = line.IndexOf('=');
        if (separator <= 0) continue;
        var key = line[..separator].Trim().Replace("__", ":", StringComparison.Ordinal);
        var value = line[(separator + 1)..].Trim();
        if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            value = value[1..^1];
        else
        {
            var commentStart = value.IndexOf(" #", StringComparison.Ordinal);
            if (commentStart >= 0) value = value[..commentStart].TrimEnd();
        }

        if (string.IsNullOrWhiteSpace(builder.Configuration[key]))
            dotenvValues[key] = value;
    }

    builder.Configuration.AddInMemoryCollection(dotenvValues);
}

// Add PostgreSQL DbContext
builder.Services.AddDbContext<BandirmaContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("BandirmaDb")));
builder.Services.AddHttpClient<BandirmaCepte.Services.MunicipalNewsService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("BandirmaCepte/1.0 (+local community news reader)");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHttpClient<BandirmaCepte.Services.AfadEarthquakeService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("BandirmaCepte/1.0 (AFAD earthquake data integration)");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHttpClient<BandirmaCepte.Services.WeatherService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("BandirmaCepte/1.0 (weather forecast client)");
    client.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddHttpClient<BandirmaCepte.Services.BandirmaTransitService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("BandirmaCepte/1.0 (public bus timetable reader)");
    client.Timeout = TimeSpan.FromSeconds(20);
});
builder.Services.AddHttpClient<BandirmaCepte.Services.BandirmaPharmacyService>(client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("BandirmaCepte/1.0 (on-call pharmacy reader)");
    client.Timeout = TimeSpan.FromSeconds(15);
});
builder.Logging.AddFilter("System.Net.Http.HttpClient.WeatherService", LogLevel.Warning);
builder.Services.AddMemoryCache();

// Add authentication (JWT)
var jwtSettings = builder.Configuration.GetSection("Jwt");
var jwtKey = jwtSettings["Key"];
if (string.IsNullOrWhiteSpace(jwtKey) && builder.Environment.IsDevelopment())
{
    jwtKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(64));
    builder.Configuration["Jwt:Key"] = jwtKey;
}

if (string.IsNullOrWhiteSpace(jwtKey) || Encoding.UTF8.GetByteCount(jwtKey) < 32)
    throw new InvalidOperationException("JWT imzalama anahtarını Jwt__Key ortam değişkeniyle en az 32 bayt olacak şekilde tanımlayın.");

builder.Services.AddAuthentication(options =>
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
        ValidIssuer = jwtSettings["Issuer"],
        ValidAudience = jwtSettings["Audience"],
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
    };
});

// Authorization policies (AdminOnly, UserOrAdmin)
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    options.AddPolicy("UserOrAdmin", policy => policy.RequireRole("User", "Admin"));
});

// MVC controllers and views, plus API controllers
builder.Services.AddControllersWithViews()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Bandırma Cepte API",
        Version = "v1",
        Description = "Bandırma Cepte - Yerel Bilgi Portalı Web API (BLM4581 Ağ Tabanlı Teknolojiler ve Uygulamaları)"
    });

    // JWT support in Swagger UI
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "JWT Authorization header using the Bearer scheme. Example: 'Bearer {token}'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

// Ensure DB is created and seed admin/user + sample data (Week 3)
await SeedData.EnsureCreatedAsync(app);

app.Run();
