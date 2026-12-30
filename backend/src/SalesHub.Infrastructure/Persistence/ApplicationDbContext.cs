using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Entities.Social;

namespace SalesHub.Infrastructure.Persistence;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options) { }

    public DbSet<Seller> Sellers => Set<Seller>();
    public DbSet<EvolutionInstance> EvolutionInstances => Set<EvolutionInstance>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Lead> Leads => Set<Lead>();
    public DbSet<LeadNote> LeadNotes => Set<LeadNote>();
    public DbSet<CityQueue> Cities => Set<CityQueue>();
    public DbSet<ScrapeLog> ScrapeLogs => Set<ScrapeLog>();
    public DbSet<Competitor> Competitors => Set<Competitor>();
    public DbSet<CompetitorPost> CompetitorPosts => Set<CompetitorPost>();
    public DbSet<CompetitorComment> CompetitorComments => Set<CompetitorComment>();
    public DbSet<ApifyRun> ApifyRuns => Set<ApifyRun>();
    public DbSet<MessageOutbox> Outbox => Set<MessageOutbox>();
    public DbSet<SellerDailyStats> DailyStats => Set<SellerDailyStats>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<Locality> Localities => Set<Locality>();
    public DbSet<SellerLocality> SellerLocalities => Set<SellerLocality>();
    public DbSet<SearchJob> SearchJobs => Set<SearchJob>();
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();
    public DbSet<MessageStepRotation> MessageStepRotations => Set<MessageStepRotation>();
    public DbSet<InstagramAccount> InstagramAccounts => Set<InstagramAccount>();
    public DbSet<InstagramMetrics> InstagramMetrics => Set<InstagramMetrics>();
    public DbSet<InstagramScrapeTarget> InstagramScrapeTargets => Set<InstagramScrapeTarget>();
    public DbSet<InstagramStructureSnapshot> InstagramStructureSnapshots => Set<InstagramStructureSnapshot>();
    public DbSet<InstagramFollowCampaign> InstagramFollowCampaigns => Set<InstagramFollowCampaign>();
    public DbSet<InstagramFollowAction> InstagramFollowActions => Set<InstagramFollowAction>();
    public DbSet<SeoSite> SeoSites => Set<SeoSite>();
    public DbSet<SeoKeyword> SeoKeywords => Set<SeoKeyword>();
    public DbSet<SeoArticle> SeoArticles => Set<SeoArticle>();
    public DbSet<ArcaActivity> ArcaActivities => Set<ArcaActivity>();

    // Módulo Posteos
    public DbSet<PostingProfile> PostingProfiles => Set<PostingProfile>();
    public DbSet<PostingChannel> PostingChannels => Set<PostingChannel>();
    public DbSet<SocialPost> SocialPosts => Set<SocialPost>();
    public DbSet<SocialPostAsset> SocialPostAssets => Set<SocialPostAsset>();
    public DbSet<InspirationItem> InspirationItems => Set<InspirationItem>();
    public DbSet<InspirationSettings> InspirationSettings => Set<InspirationSettings>();
    public DbSet<DailyTheme> DailyThemes => Set<DailyTheme>();

    // Promos automáticas por calendario (cupón + landing en cada app + posteos)
    public DbSet<SalesHub.Core.Domain.Entities.Promos.PromoEvent> PromoEvents => Set<SalesHub.Core.Domain.Entities.Promos.PromoEvent>();
    public DbSet<SalesHub.Core.Domain.Entities.Promos.PromoCampaign> PromoCampaigns => Set<SalesHub.Core.Domain.Entities.Promos.PromoCampaign>();

    // Flags on/off de runners, toggleables desde la UI (override de Workers:*AutoStart).
    public DbSet<RuntimeFlag> RuntimeFlags => Set<RuntimeFlag>();

    // Qué se manda y a quién: permisos por origen de lead (mensajes nuevos / seguimiento /
    // respuestas del bot). Sin fila para un grupo = todo permitido.
    public DbSet<MessagingPolicy> MessagingPolicies => Set<MessagingPolicy>();

    // Relay de transcripción de audios: allowlist de números + config global (on/off + línea).
    public DbSet<TranscriptionPhone> TranscriptionPhones => Set<TranscriptionPhone>();
    public DbSet<TranscriptionSettings> TranscriptionSettings => Set<TranscriptionSettings>();

    // Reporte diario por WhatsApp de leads que entraron a cada teléfono (fila única).
    public DbSet<LeadEntryReportSettings> LeadEntryReportSettings => Set<LeadEntryReportSettings>();
    public DbSet<GoogleCalendarSettings> GoogleCalendarSettings => Set<GoogleCalendarSettings>();

    // Campaña de remarketing: config (fila única) + un registro por mensaje encolado.
    public DbSet<RemarketingSettings> RemarketingSettings => Set<RemarketingSettings>();
    public DbSet<IgDmSettings> IgDmSettings => Set<IgDmSettings>();
    // Instagram desde el celular: seguidores leídos por el device y bitácora de lo que se le pidió.
    public DbSet<IgFollower> IgFollowers => Set<IgFollower>();
    public DbSet<IgDeviceTask> IgDeviceTasks => Set<IgDeviceTask>();
    public DbSet<RemarketingAttempt> RemarketingAttempts => Set<RemarketingAttempt>();
    // Línea outbound: cada contacto nuevo que abrió (contador del tope diario).
    public DbSet<OutboundContact> OutboundContacts => Set<OutboundContact>();
    // Búsquedas de Places del outbound (manuales y del piloto automático) y el piloto de cada app.
    public DbSet<ProspectSearch> ProspectSearches => Set<ProspectSearch>();
    public DbSet<ProspectAutopilot> ProspectAutopilots => Set<ProspectAutopilot>();
    public DbSet<VideoCampaign> VideoCampaigns => Set<VideoCampaign>();
    public DbSet<VideoCampaignRecipient> VideoCampaignRecipients => Set<VideoCampaignRecipient>();

    // Diccionario de tipos de mensaje del lead (respuestas sin IA), editable en /diccionario.
    public DbSet<ReplyIntent> ReplyIntents => Set<ReplyIntent>();
    public DbSet<IntentFeedback> IntentFeedbacks => Set<IntentFeedback>();
    public DbSet<BotProposal> BotProposals => Set<BotProposal>();
    public DbSet<BotLearningRun> BotLearningRuns => Set<BotLearningRun>();
    public DbSet<ClaudeTask> ClaudeTasks => Set<ClaudeTask>();
    public DbSet<ClaudeTaskAttachment> ClaudeTaskAttachments => Set<ClaudeTaskAttachment>();

    // Follow-up de abandono unificado y AGNÓSTICO: secuencias genéricas por (app, trigger) +
    // telemetría que reportan las apps, para reportes centralizados por app.
    public DbSet<FollowupSequence> FollowupSequences => Set<FollowupSequence>();
    public DbSet<FollowupEvent> FollowupEvents => Set<FollowupEvent>();

    // Bot de SOPORTE por capas: tono editable, FAQ curada (capa 1), knowledge por app
    // generada en deploy (capa 2) y casos "abiertos hasta resolver".
    public DbSet<ToneProfile> ToneProfiles => Set<ToneProfile>();
    public DbSet<ProductFaq> ProductFaqs => Set<ProductFaq>();
    public DbSet<ProductKnowledge> ProductKnowledge => Set<ProductKnowledge>();
    public DbSet<SupportCase> SupportCases => Set<SupportCase>();

    // Objetivos de vendedor (metas precargadas por superadmin; progreso calculado en runtime).
    public DbSet<SellerGoal> SellerGoals => Set<SellerGoal>();

    // Uso de la API de Claude (tokens + costo USD por feature) para el widget de gasto.
    public DbSet<AiUsageLog> AiUsageLogs => Set<AiUsageLog>();

    // Reglas duras genéricas de la IA de ventas (CRUD admin; se inyectan al system prompt).
    public DbSet<AiRule> AiRules => Set<AiRule>();
    public DbSet<VoiceCalibrationTake> VoiceCalibrationTakes => Set<VoiceCalibrationTake>();

    // Onboarding de ads multi-app: estado por lead + config por producto.
    public DbSet<LeadOnboarding> LeadOnboardings => Set<LeadOnboarding>();
    public DbSet<OnboardingConfig> OnboardingConfigs => Set<OnboardingConfig>();
    public DbSet<OnboardingPersona> OnboardingPersonas => Set<OnboardingPersona>();
    public DbSet<OnboardingAudio> OnboardingAudios => Set<OnboardingAudio>();
    public DbSet<Pitch> Pitches => Set<Pitch>();
    public DbSet<MetaAd> MetaAds => Set<MetaAd>();
    /// <summary>Rendimiento diario de cada anuncio por provincia (mapa de anuncios, MetaGeoSyncService).</summary>
    public DbSet<MetaGeoDaily> MetaGeoDaily => Set<MetaGeoDaily>();
    /// <summary>Avisos a la Conversions API de Meta (lead calificado / demo agendada): uno por lead y etapa.</summary>
    public DbSet<MetaConversionEvent> MetaConversionEvents => Set<MetaConversionEvent>();
    /// <summary>Listados de la competencia para públicos de Meta. Nunca se contactan (no son leads).</summary>
    public DbSet<AudienceLead> AudienceLeads => Set<AudienceLead>();
    public DbSet<FinderBatch> FinderBatches => Set<FinderBatch>();
    public DbSet<LeadPitchState> LeadPitchStates => Set<LeadPitchState>();
    public DbSet<ConversationFeedback> ConversationFeedbacks => Set<ConversationFeedback>();
    public DbSet<AppTenant> AppTenants => Set<AppTenant>();
    public DbSet<AppMetricsDaily> AppMetricsDaily => Set<AppMetricsDaily>();
    /// <summary>Cobros reales de cada app a sus tenants: MRR de antes de las fotos diarias.</summary>
    public DbSet<AppPaidPeriod> AppPaidPeriods => Set<AppPaidPeriod>();
    /// <summary>Lista de espera de productos que todavía no abrieron (Rootia). No son leads: nadie les escribe solo.</summary>
    public DbSet<WaitlistSignup> WaitlistSignups => Set<WaitlistSignup>();
    /// <summary>Visitas grabadas de las webs propias (efcloud.tech): se ven en Dashboard → Visitas.</summary>
    public DbSet<WebSession> WebSessions => Set<WebSession>();
    public DbSet<WebSessionChunk> WebSessionChunks => Set<WebSessionChunk>();
    public DbSet<WebSessionMark> WebSessionMarks => Set<WebSessionMark>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);
    }
}
