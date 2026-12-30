using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using SalesHub.Api.Controllers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using SalesHub.Api.Auth;
using SalesHub.Core.Domain.Enums;
using Microsoft.AspNetCore.StaticFiles;
using SalesHub.Api.WebSockets;
using SalesHub.Infrastructure;
using SalesHub.Infrastructure.Options;
using SalesHub.Infrastructure.Persistence;
using SalesHub.Infrastructure.Seed;
using SalesHub.Workers;

// Npgsql 6+ defaults reject non-UTC DateTimeOffsets for timestamptz columns; the codebase passes
// local-time values in several places, so opt back into legacy behavior to avoid runtime errors.
AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
AppContext.SetSwitch("Npgsql.DisableDateTimeInfinityConversions", true);

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSalesHubInfrastructure(builder.Configuration);
builder.Services.AddScoped<IJwtService, JwtService>();
builder.Services.AddHttpClient(); // IHttpClientFactory para el LeadImportWorker
// Bot de configuración por WhatsApp (menú numerado del maestro): ejecutor que pega a la propia API
// con un JWT admin minteado + el relay navegador. Ver src/SalesHub.Api/AdminMenu/.
builder.Services.AddHttpClient<SalesHub.Api.AdminMenu.AdminApiExecutor>();
// Lector de chats de WhatsApp (servicio Node aparte, red interna).
builder.Services.AddHttpClient<SalesHub.Api.Services.WaReaderClient>();
builder.Services.AddScoped<SalesHub.Api.AdminMenu.AdminMenuRelay>();

// WebSocket hub para devices Android
builder.Services.AddSingleton<DeviceHub>();
builder.Services.AddSingleton<DeviceWebSocketMiddleware>();
builder.Services.AddSingleton<SalesHub.Infrastructure.Services.BridgeDirectSendService>();

if ((Environment.GetEnvironmentVariable("SALESHUB_RUN_WORKERS") ?? "false") == "true")
{
    builder.Services.AddHostedService<InstanceMonitorService>();
    builder.Services.AddHostedService<HumanizedSenderService>();
    builder.Services.AddHostedService<PipelineSchedulerService>();
    builder.Services.AddHostedService<LeadRebalanceWorker>();              // auto-reparto: pool retry + rescate de congelados + drenaje a líneas dedicadas (flag 'rebalance')
    builder.Services.AddHostedService<GooglePlacesSchedulerService>();
    builder.Services.AddHostedService<CompetitorIngestWorker>();
    builder.Services.AddHostedService<TrendsIngestWorker>();
    builder.Services.AddHostedService<ConversationAgentWorker>();
    builder.Services.AddHostedService<SeoContentWorker>();
    builder.Services.AddHostedService<SeoDistributeWorker>();
    builder.Services.AddHostedService<SocialContentWorker>();              // posteos automáticos → Buffer (gated por Workers:PosteosAutoStart)
    builder.Services.AddHostedService<LeadImportWorker>();                 // re-engagement: import de leads de TurnosPro/GymHero
    builder.Services.AddHostedService<LeadStateGuardWorker>();             // pull-guard: corta el follow-up de leads que ya convirtieron en su producto
    builder.Services.AddHostedService<ArcaClassifierWorker>();             // rubro ARCA (CLAE F.883) de cada lead, desde categoría/tipos/nombre/producto
    builder.Services.AddHostedService<EvolutionChatSyncWorker>();          // TODOS los chats de cada línea vinculada → Conversaciones (backfill + baches de webhook; flag 'chat-sync')
    builder.Services.AddHostedService<SlaAlertWorker>();                   // avisa al maestro cuando un chat pasa el SLA sin respuesta (flag 'sla-alerts')
    builder.Services.AddHostedService<LeadEntryReportWorker>();            // reporte diario por WhatsApp: leads que entraron a cada teléfono (config en /entradas)
    builder.Services.AddHostedService<RemarketingWorker>();                // remarketing con tope por línea por día (config en /remarketing, arranca apagado)
    builder.Services.AddHostedService<OutboundWorker>();                   // línea outbound: nutre/puntúa leads y manda al mejor, tope de contactos nuevos por día por línea (Leads → Línea outbound)
    builder.Services.AddHostedService<ProspectAutopilotWorker>();          // piloto automático del outbound (EFCloud): busca solo en Places por rubro ARCA × ciudad y aprende de las respuestas (Leads → Buscar)
    builder.Services.AddHostedService<VideoCampaignWorker>();               // campañas con video (Marketing → Campaña con video), arrancan en borrador
    builder.Services.AddHostedService<LineHistoryImportWorker>();          // historial de un teléfono recién escaneado ("cargar para atrás" en /devices)
    builder.Services.AddHostedService<AudiencePlacesWorker>();             // públicos: lo que la extensión no encontró → Google Places solo, tope Audience:PlacesDailyMax (100/día)
    builder.Services.AddHostedService<MetaAdsSyncWorker>();                // anuncios de Meta cada hora → meta_ads + cada 6 h rendimiento por provincia → meta_geo_daily (Meta:AdsAccessToken)
    builder.Services.AddHostedService<TenantMetricsWorker>();              // MRR/pagos/churn de cada app → tab Negocio del Dashboard (config TenantMetrics:Sources)
    builder.Services.AddHostedService<ClaudeTaskSweepWorker>();            // tareas de Claude Code por audio: vence las que la Mac no tomó (12 h) o no devolvió (3 h)
    builder.Services.AddHostedService<DemoReminderWorker>();               // WhatsApp 1 h y 10 min antes de cada demo con Meet (flag 'demo-reminders')
    builder.Services.AddHostedService<PromoWorker>();                      // promos por calendario: cupón + landing en cada app 7 días antes (flag 'promos', Marketing → Promos)

    // Workers de Instagram. Corren acá (no en un contenedor aparte) porque la imagen
    // ya trae Playwright/Chromium y el droplet tiene RAM de sobra. Sin esto, las
    // automatizaciones de IG (follow, DM, inbox) quedan deployadas pero nunca se ejecutan.
    builder.Services.AddHostedService<InstagramScraperWorker>();          // + login batch de cuentas
    // Singleton + hosted sobre la MISMA instancia: así el controller puede inyectarlo
    // (antes solo estaba como hosted → no resoluble → 500 en /api/instagram/structure/*).
    builder.Services.AddSingleton<InstagramStructureAnalyzerWorker>(); // self-healing de selectores
    builder.Services.AddHostedService(sp => sp.GetRequiredService<InstagramStructureAnalyzerWorker>());
    builder.Services.AddHostedService<InstagramReloginWorker>();           // self-heal: cuando el proxy vuelve, relogin auto de cuentas caídas con campañas (flag 'instagram')
    builder.Services.AddHostedService<InstagramFollowWorker>();            // campañas de auto-follow
    builder.Services.AddHostedService<InstagramDmWorker>();                // envío de DMs (Channel=Instagram)
    builder.Services.AddHostedService<InstagramInboxWorker>();             // poll del inbox → conversaciones
}

builder.Services.AddControllers().AddJsonOptions(o =>
{
    o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    o.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "SalesHub API", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization", Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        { new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }, Array.Empty<string>() }
    });
});

var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>()
    ?? throw new InvalidOperationException("Missing Jwt config");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
            ValidateIssuer = true, ValidateAudience = true, ValidateLifetime = true, ValidateIssuerSigningKey = true,
            RoleClaimType = System.Security.Claims.ClaimTypes.Role
        };
    });
builder.Services.AddAuthorization(opts =>
{
    opts.AddPolicy("Admin", p => p.RequireRole(SellerRole.Admin.ToString()));
});

var origins = (builder.Configuration["Cors:Origins"] ?? "http://localhost:5173")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(c =>
{
    c.AddDefaultPolicy(p => p
        .WithOrigins(origins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials());
    // Formularios públicos de las landings (POST /api/public/landing-leads y la agenda de demo,
    // /api/public/demo-booking, que además lee los horarios por GET): solo sus dominios, sin credenciales.
    var landingOrigins = builder.Configuration["Cors:LandingOrigins"]?
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        ?? LandingCors.DefaultOrigins;
    c.AddPolicy(LandingCors.Policy, p => p
        .WithOrigins(landingOrigins)
        .WithHeaders("content-type")
        .WithMethods("POST", "GET"));
});

// Rate limit del formulario público: 5 envíos cada 15 min por IP del visitante. Evita que
// alguien use el form para que nuestras líneas de WhatsApp le escriban a números ajenos.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(LandingCors.RateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
        LandingCors.ClientIp(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(15), QueueLimit = 0 }));
    // Horarios de la agenda de demo: solo lectura (y cacheada un minuto), así que el tope es más alto.
    o.AddPolicy(LandingCors.SlotsRateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
        LandingCors.ClientIp(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 40, Window = TimeSpan.FromMinutes(5), QueueLimit = 0 }));
    // Grabación de visitas: cada pestaña manda un pedazo cada 5 s, y varias personas pueden compartir la IP del celular.
    o.AddPolicy(LandingCors.WebSessionsRateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(
        LandingCors.ClientIp(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 400, Window = TimeSpan.FromMinutes(5), QueueLimit = 0 }));
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    if ((Environment.GetEnvironmentVariable("SALESHUB_AUTO_MIGRATE") ?? "true") == "true")
    {
        await db.Database.MigrateAsync();
        await DatabaseSeeder.SeedAsync(db,
            builder.Configuration["Seed:AdminEmail"],
            builder.Configuration["Seed:AdminPassword"]);
    }
}

// Comandos de consola (audience-import / audience-places): corren y salen sin levantar el server.
if (SalesHub.Api.Services.AudienceCommands.IsCommand(args))
    return await SalesHub.Api.Services.AudienceCommands.RunAsync(app.Services, args);

// Artículos SEO escritos como archivos en el repo (SalesHub.Api/SeoSeed/<siteKey>/<slug>.json + .md)
// → blog central (SeoArticles, Published). Idempotente; un error acá NUNCA frena el arranque.
// Solo corre en el rol API: el componente "workers" de DO usa SalesHub.Workers/Program.cs.
if ((Environment.GetEnvironmentVariable("SALESHUB_SEO_SEED_IMPORT") ?? "true") == "true")
{
    using var seedScope = app.Services.CreateScope();
    var seedLog = seedScope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("SalesHub.SeoSeedImporter");
    try
    {
        // Publicado junto al DLL (ver SalesHub.Api.csproj); fallback al content root para `dotnet run`.
        var seedFolder = Path.Combine(AppContext.BaseDirectory, "SeoSeed");
        if (!Directory.Exists(seedFolder)) seedFolder = Path.Combine(app.Environment.ContentRootPath, "SeoSeed");
        var seedDb = seedScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await SeoSeedImporter.ImportAsync(seedDb, seedFolder, seedLog);
    }
    catch (Exception ex)
    {
        seedLog.LogError(ex, "SeoSeed: falló el import de artículos; la API arranca igual");
    }
}

// Nomenclador de actividades de ARCA (CLAE F.883) desde SalesHub.Api/ArcaSeed/clae_f883.csv → arca_activities.
// Idempotente; un error acá NUNCA frena el arranque. El rubro de cada lead lo pone ArcaClassifierWorker.
{
    using var arcaScope = app.Services.CreateScope();
    var arcaLog = arcaScope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("SalesHub.ArcaSeed");
    try
    {
        var arcaCsv = Path.Combine(AppContext.BaseDirectory, "ArcaSeed", "clae_f883.csv");
        if (!File.Exists(arcaCsv)) arcaCsv = Path.Combine(app.Environment.ContentRootPath, "ArcaSeed", "clae_f883.csv");
        var arcaDb = arcaScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await SalesHub.Infrastructure.Arca.ArcaNomencladorImporter.ImportAsync(arcaDb, arcaCsv, arcaLog);
    }
    catch (Exception ex)
    {
        arcaLog.LogError(ex, "ArcaSeed: falló la carga del nomenclador; la API arranca igual");
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = new FileExtensionContentTypeProvider
    {
        Mappings = { [".apk"] = "application/vnd.android.package-archive" }
    }
});
app.UseDeviceWebSockets();
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.MapGet("/", () => Results.Ok(new { status = "ok", service = "sales-hub", utc = DateTimeOffset.UtcNow }));
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));

app.Run();
return 0;
