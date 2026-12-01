export type LeadStatus =
  | 'New' | 'Assigned' | 'Queued' | 'Sent' | 'Replied'
  | 'Interested' | 'DemoScheduled' | 'Closed' | 'Lost' | 'Blocked' | 'NoWhatsApp';

// ---------------------------------------------------------------- SEO / GEO

export type SeoIntent = 'Informational' | 'Commercial' | 'Transactional' | 'Navigational';
export type SeoKeywordStatus = 'Idea' | 'Planned' | 'Used' | 'Ignored';
export type SeoContentType = 'Article' | 'Guide' | 'Faq' | 'Comparison' | 'Landing';
export type SeoArticleStatus = 'Draft' | 'NeedsReview' | 'Approved' | 'Published' | 'Archived';

export interface SeoSite {
  id: string;
  productKey?: string | null;
  name: string;
  domain: string;
  language: string;
  sector: string;
  audience: string;
  productSummary: string;
  brandVoice: string;
  targetCountries: string[];
  blogBaseUrl: string;
  autoPublish: boolean;
  publishCadenceHours: number;
  postsPerRun: number;
  repoFullName: string;
  repoBranch: string;
  repoPublicDir: string;
  isActive: boolean;
  keywordCount: number;
  articleCount: number;
  publishedCount: number;
}

export interface SeoKeyword {
  id: string;
  siteId: string;
  term: string;
  cluster: string;
  intent: SeoIntent;
  source: string;
  volume?: number | null;
  difficulty?: number | null;
  priority: number;
  status: SeoKeywordStatus;
  createdAt: string;
}

export interface SeoArticleSummary {
  id: string;
  siteId: string;
  targetKeyword: string;
  title: string;
  slug: string;
  contentType: SeoContentType;
  status: SeoArticleStatus;
  seoScore?: number | null;
  wordCount: number;
  generatedBy: string;
  publishedUrl: string;
  createdAt: string;
  updatedAt: string;
  publishedAt?: string | null;
}

export interface SeoArticleFull extends SeoArticleSummary {
  keywordId?: string | null;
  metaDescription: string;
  bodyMarkdown: string;
  faqJson: string;
  jsonLd: string;
  optimizationNotes: string;
}

export const LEAD_SOURCE_LABEL: Record<LeadSource, string> = {
  GooglePlaces: 'Google Places',
  ApifyGoogleMaps: 'Maps',
  ApifyMetaAdsLibrary: 'Meta Ads',
  ApifyInstagram: 'Instagram',
  ApifyFacebookPages: 'Facebook',
  Manual: 'Manual',
  ManualMaps: 'Maps',
  ManualInstagram: 'Instagram',
  ManualWhatsApp: 'WhatsApp',
  ManualWeb: 'Web',
  Remarketing: 'Remarketing (historial WhatsApp)',
  Competencia: 'Competencia (llamada)',
  InstagramFollower: 'Seguidor de Instagram',
  Listado: 'Listado de la competencia',
  BrowserCapture: 'Captura web',
  InstagramScraper: 'Instagram (scraper)',
  DemoSignup: 'Demo / alta producto',
  ProductReengage: 'Re-enganche producto',
  WhatsAppAd: 'WhatsApp Ad (CTWA)',
  ProductOnboarding: 'Onboarding / OTP',
  MetaLeadAd: 'Meta Lead Ads',
  WhatsAppInbound: 'WhatsApp entrante',
  InstagramDm: 'DM de Instagram'
};

/** Orígenes que se ofrecen como filtro en el CRM y en modo llamadas. */
export const CRM_SOURCES = [
  { value: 'Remarketing', label: 'Remarketing (historial del celu)' },
  { value: 'MetaLeadAd', label: 'Meta Lead Ads' },
  { value: 'WhatsAppAd', label: 'Click to WhatsApp' },
  { value: 'WhatsAppInbound', label: 'Escribió al WhatsApp' },
  { value: 'InstagramDm', label: 'Escribió por DM de Instagram' },
  { value: 'ProductOnboarding', label: 'Onboarding del producto' },
  { value: 'ProductReengage', label: 'Re-enganche' },
  { value: 'GooglePlaces', label: 'Google Maps' },
  { value: 'ApifyGoogleMaps', label: 'Maps (Apify)' },
  { value: 'InstagramScraper', label: 'Instagram' },
  { value: 'Listado', label: 'Listado de la competencia (outbound)' },
];

export const LEAD_STATUS_LABEL: Record<LeadStatus, string> = {
  New: 'Nuevo',
  Assigned: 'Asignado',
  Queued: 'En cola',
  Sent: 'Contactado',
  Replied: 'Respondió',
  Interested: 'Interesado',
  DemoScheduled: 'Demo agendada',
  Closed: 'Cerrado',
  Lost: 'Perdido',
  Blocked: 'Bloqueado',
  NoWhatsApp: 'WhatsApp inexistente'
};

export type LeadSource =
  | 'GooglePlaces' | 'ApifyGoogleMaps' | 'ApifyMetaAdsLibrary'
  | 'ApifyInstagram' | 'ApifyFacebookPages' | 'Manual'
  | 'ManualMaps' | 'ManualInstagram' | 'ManualWhatsApp' | 'ManualWeb' | 'Remarketing'
  | 'Competencia' | 'InstagramFollower' | 'Listado'
  | 'BrowserCapture' | 'InstagramScraper' | 'DemoSignup' | 'ProductReengage'
  | 'WhatsAppAd' | 'ProductOnboarding' | 'MetaLeadAd' | 'WhatsAppInbound' | 'InstagramDm';

export interface Lead {
  id: string;
  productKey: string;
  productName?: string;
  source: LeadSource;
  name: string;
  city?: string;
  province?: string;
  whatsappPhone?: string;
  website?: string;
  instagramHandle?: string;
  facebookUrl?: string;
  rating?: number;
  totalReviews?: number;
  score: number;
  status: LeadStatus;
  sellerId?: string;
  sellerName?: string;
  renderedMessage?: string;
  whatsappLink?: string;
  assignedAt?: string;
  sentAt?: string;
  firstReplyAt?: string;
  notes?: string;
  createdAt: string;
  searchCategory?: string;
  searchQuery?: string;
}

export interface Product {
  id: string;
  productKey: string;
  displayName: string;
  active: boolean;
  country: string;
  countryName: string;
  regionCode: string;
  language: string;
  phonePrefix: string;
  categories: string[];
  messageTemplate: string;
  openerTemplate: string;
  checkoutUrl: string;
  priceDisplay: string;
  dailyLimit: number;
  triggerHours: number[];
  sendHourStart: number;
  sendHourEnd: number;
  requiresAssistedSale: boolean;
  googlePlacesDailyLeadCap: number;
  replyTemplates: string[];
  messageSteps: MessageStep[];
  categoryCadences: CategoryCadence[];
  sourceCadences: SourceCadence[];
  aiSalesPlaybook: string;
  autoPilot: boolean;
  autoReengage: boolean;
  // Solo lo trabajan los vendedores que lo tienen en su whitelist (sin catch-all, pool ni remarketing).
  exclusive?: boolean;
}

export interface MessageStep {
  text: string;
  delaySeconds: number;
  mediaAssetId?: string | null;
  /** Si es audio, podés cargar varias variantes y la app rota round-robin entre ellas. */
  mediaAssetIds?: string[];
}

/** Override de cadencia para una categoría puntual del producto. Si está, sus
 *  steps reemplazan al messageSteps default cuando el lead tiene esa categoría. */
export interface CategoryCadence {
  category: string;
  steps: MessageStep[];
}

/** Override de cadencia por ORIGEN del lead (nombre del enum LeadSource, ej.
 *  "MetaLeadAd"). Gana sobre el override por categoría y sobre el default —
 *  un lead que dejó sus datos en un form no puede recibir el opener frío. */
export interface SourceCadence {
  source: string;
  steps: MessageStep[];
}

export interface LeadPreviewStep {
  index: number;
  text: string;
  delaySeconds: number;
  /** "audio" | "image" | "pdf" | "video" | "file" | null si es texto puro. */
  mediaKind?: string | null;
  mediaFileName?: string | null;
  /** Cuántas variantes hay configuradas en este step (rotación). */
  mediaVariantsCount?: number | null;
}

export interface LeadPreview {
  hasSteps: boolean;
  /** "" cuando es la cadencia default del producto. */
  category: string;
  /** Solo cuando hasSteps=false: el MessageTemplate legacy renderizado. */
  legacyMessage?: string | null;
  steps: LeadPreviewStep[];
}

export interface MediaAsset {
  id: string;
  productKey: string;
  fileName: string;
  mimeType: string;
  sizeBytes: number;
  createdAt: string;
}

export type InstanceStatus = 'Disconnected' | 'Connecting' | 'Connected' | 'Banned' | 'Unknown' | null;
export type SendMode = 'Conservative' | 'Balanced' | 'Aggressive' | 'Custom';

/** Dispositivo Android (bridge) asignado a un vendedor. */
export interface SellerDevice {
  id: string;
  name: string;
  status: 'Offline' | 'Online' | 'Pairing' | 'Error';
  online: boolean;
  batteryLevel?: number | null;
  lastHeartbeatAt?: string | null;
}

export interface Seller {
  id: string;
  sellerKey: string;
  displayName: string;
  email: string;
  role: string;
  isActive: boolean;
  sendingEnabled: boolean;
  whatsappPhone?: string;
  evolutionInstance?: string;
  instanceStatus?: InstanceStatus;
  /** Numero de WhatsApp vinculado a la instancia (backfill lazy desde Evolution). */
  connectedPhoneNumber?: string | null;
  /** Dispositivo Android (bridge) asignado — la linea sale por el celu, sin QR de Evolution. */
  device?: SellerDevice | null;
  /** "Empezar de cero": el reparto automático sólo le da leads creados desde esta fecha. */
  leadsFromAt?: string | null;
  /** A quién le pasa sus leads cuando los lleva a demo (null = se queda con sus demos). */
  demoHandoffSellerId?: string | null;
  /** Archivar el chat de cada lead (linea que comparte telefono con el uso personal). */
  autoArchiveChats?: boolean;
  verticalsWhitelist: string[];
  regionsAssigned: string[];
  keywordRules: string[];
  sendMode: SendMode;
  dailyCap: number;
  dailyVariancePct: number;
  warmupDays: number;
  warmupStartedAt?: string;
  activeHoursStart: number;
  activeHoursEnd: number;
  timezone: string;
  delayMinSeconds: number;
  delayMaxSeconds: number;
  burstSize: number;
  burstPauseMinSeconds: number;
  burstPauseMaxSeconds: number;
  preSendTypingMinSeconds: number;
  preSendTypingMaxSeconds: number;
  readIncomingFirst: boolean;
  skipDayProbabilityPct: number;
  typoProbabilityPct: number;
}

export interface SellerMetricRow {
  sellerId: string;
  displayName: string;
  leadsAssigned: number;
  leadsSent: number;
  leadsReplied: number;
  leadsClosed: number;
  replyRate: number;
  closeRate: number;
  todayCap: number;
  todaySent: number;
  instanceStatus: string;
  sendingEnabled: boolean;
  /** Ganados del mes en curso. Como leadsClosed, cuentan para quien originó el lead. */
  leadsClosedThisMonth: number;
  isActive: boolean;
}

export interface GlobalMetrics {
  totalLeads: number;
  leadsToday: number;
  leadsSent7d: number;
  leadsReplied7d: number;
  leadsClosed7d: number;
  leadsByProduct: Record<string, number>;
  leadsBySource: Record<string, number>;
  sellers: SellerMetricRow[];
}

export interface SellerDashboard {
  metrics: SellerMetricRow;
  activeLeads: Lead[];
  queuedCount: number;
  todaySentCount: number;
  todayCap: number;
}

export type SellerGoalMetric = 'Contactos' | 'Respuestas' | 'Demos' | 'Cierres';
export type SellerGoalPeriod = 'Daily' | 'Weekly';

export interface SellerGoal {
  id: string;
  sellerId: string | null;
  sellerName: string | null;
  productKey: string | null;
  metric: SellerGoalMetric;
  period: SellerGoalPeriod;
  target: number;
  isActive: boolean;
}

export interface SellerGoalProgress {
  goalId: string;
  metric: SellerGoalMetric;
  period: SellerGoalPeriod;
  productKey: string | null;
  target: number;
  current: number;
  percent: number;
}

export interface SellerCompliance {
  sellerId: string;
  sellerName: string;
  overallPercent: number;
  goals: SellerGoalProgress[];
}

// Gasto de la API de Claude (la key de IA): costo USD + desglose por feature de hoy.
export interface AiCostFeature {
  feature: string;
  costUsd: number;
  calls: number;
}

export interface AiCost {
  todayUsd: number;
  last7dUsd: number;
  last30dUsd: number;
  byFeatureToday: AiCostFeature[];
}

// Embudo de efectividad por aplicación (leads → contactados → ... → cerrados + tasas).
export interface AppEffectiveness {
  productKey: string;
  leads: number;
  contactados: number;
  respondieron: number;
  demos: number;
  cerrados: number;
  perdidos: number;
  replyRate: number;
  demoRate: number;
  closeRate: number;
}

// Leads de anuncios (Meta Lead Ads + WhatsApp Ads) por app — para las cards del dashboard.
export interface AdLeads {
  productKey: string;
  displayName: string;
  metaLeadAd: number;
  whatsAppAd: number;
  total: number;
  last7d: number;
}

// Regla dura genérica de la IA de ventas (CRUD admin; se inyecta al system prompt).
export interface AiRule {
  id: string;
  text: string;
  productKey: string | null;
  isActive: boolean;
  sortOrder: number;
}

export interface OnboardingAppConfig {
  productKey: string;
  displayName: string;
  enabled: boolean;
  selfServe: boolean;
  intro: string;
  questions: string[];
  emailPrompt: string;
  provisionUrl: string;
  provisionNameField: string;
  successMessage: string;
  closingMessage: string;
  usePitchAudio: boolean;
  replyDelayMinSec: number;
  replyDelayMaxSec: number;
  audioCount: number;
  /** Reenganche: reemplazo del intro para leads ProductReengage (el opener ya se presentó). */
  reengageIntro: string;
  /** Preguntas del alta para reenganchados (vacío = usa las de arriba). */
  reengageQuestions: string[];
  /** Adjuntos (video demo / precios) que acompañan al reengageIntro. */
  reengageMediaAssetIds: string[];
  /** Pre-calificación: después de N preguntas (o una señal caliente) el lead pasa a una persona. */
  handoffEnabled?: boolean;
  handoffSellerId?: string | null;
  handoffAfterQuestions?: number;
  /** Cómo se presenta el bot en {seller} ("mateo"). */
  presentAs?: string;
  /** Lo que dice el bot antes de que siga la persona. */
  handoffMessage?: string;
  /** Agenda de demos: "google" = ofrece hasta 2 horarios libres de hoy o mañana del Google Calendar y crea el evento con Meet. */
  demoEventTypeUri?: string;
  /** Antes de los horarios: qué le resuelve + si quiere verlo con sus datos (tras una reacción a su respuesta). */
  demoPitch?: string;
  /** 1ª pregunta cuando el anuncio ya dijo el rubro ("comentame, como se llama {negocio}?"). */
  knownBusinessQuestion?: string;
  /** Pitch al terminar la pre-calificación según el ángulo del anuncio ("" = por defecto). */
  anglePitches?: AnglePitch[];
  /** Línea extra del saludo cuando el anuncio dijo qué tiene ("vi que tenes {tiene}, buenisimo"). */
  knownBusinessGreeting?: string;
  /** Paso de precios después del pitch (vacío = pasa a la persona justo después del pitch). */
  pricesMessage?: string;
  pricesMediaAssetIds?: string[];
  /** Pregunta después de los precios ("para cuando tenias pensado comenzar?"). */
  startQuestion?: string;
  /** Demo después del pitch: la pregunta ("te interesa ver una demo?") y lo que manda si dice que sí (el link). */
  demoOffer?: string;
  demoLink?: string;
  /** Seguimiento si se queda callado: [0] a las ~3 h, [1] a las ~24 h. Re-saludo con gancho; si contesta va a la persona. */
  followUpMessages?: string[];
}

export interface AnglePitch {
  angle: string;
  text: string;
  mediaAssetIds: string[];
}

export interface OnboardingAudioVariant {
  id: string;
  durationMs: number;
  createdAt: string;
}

/** ───── Pitches por anuncio (Smart Setter / GHL) ───── */
export interface PitchMessage { text: string; mediaAssetId?: string | null; voiceText?: string | null; delaySeconds: number }
export interface PitchFollowUp { afterHours: number; text: string; mediaAssetId?: string | null }
export interface PitchStep { title?: string | null; messages: PitchMessage[]; followUps: PitchFollowUp[] }
export interface PitchStats { enrolled: number; active: number; replied: number; completed: number; gaveUp: number; converted: number }
export interface Pitch {
  id: string;
  productKey: string;
  name: string;
  active: boolean;
  sortOrder: number;
  adIds: string[];
  triggerText?: string | null;
  isDefault: boolean;
  steps: PitchStep[];
  autoTagOnReply?: string | null;
  statusOnReply?: string | null;
  aiAfterPitch: boolean;
  replyDelayMinSec: number;
  replyDelayMaxSec: number;
  updatedAt: string;
  stats: PitchStats;
  channel: 'WhatsApp' | 'Instagram';
  autoEnroll: boolean;
  dailyEnrollCap: number;
}
export interface AdSeen {
  productKey: string; adId: string; title?: string | null; leads: number; replied: number; closed: number; lastSeen: string;
  pitch?: { id: string; name: string } | null;
}
export interface PitchEnrollment {
  leadId: string; leadName: string; phone?: string; status: string; adTitle?: string | null;
  stepIndex: number; stepSentAt?: string | null; nextStepDueAt?: string | null; followupsSent: number; replies: number;
  firstReplyAfterPitchAt?: string | null; completedAt?: string | null; gaveUpAt?: string | null; enrolledAt: string;
}
