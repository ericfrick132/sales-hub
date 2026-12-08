using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>Resultado de procesar un turno de onboarding. PendingQuestion (solo en off-script
/// durante el alta) es la pregunta del guion a reenviar después de la respuesta de la IA.
/// MediaAssetIds + PostMediaText (solo reenganche): adjuntos a mandar DESPUÉS de Reply y el
/// texto que va después de los adjuntos (la 1ª pregunta) — orden reacción → media → pregunta.
///
/// Handoff (modo pre-calificación): el motivo del pase a la persona; el caller manda Reply (si hay),
/// silencia el bot en la charla y le avisa a la persona con el resumen.
///
/// FunnelStage: etapa del embudo a la que llegó el lead en este turno ("qualified" / "demo_scheduled", ver
/// <see cref="MetaFunnel"/>), para avisarle a Meta. No cambia nada de la charla.</summary>
public record OnboardingResult(string? Reply, bool OffScript, bool Provisioned, string? PendingQuestion = null, bool WithPitchAudio = false,
    List<Guid>? MediaAssetIds = null, string? PostMediaText = null, List<string>? MediaCaptions = null, string? Handoff = null,
    string? Notify = null, string? FunnelStage = null);

/// <summary>
/// Motor de onboarding de ads GENÉRICO y multi-app. Lee la <see cref="OnboardingConfig"/> de cada
/// producto (intro, preguntas, endpoint de provisión, mensaje de éxito) y corre la máquina de
/// pasos: alta → N preguntas (la 1ª es el nombre del negocio) → email → provisiona → manda link.
/// Off-script (precio/info/etc.) → la IA contesta corto sin avanzar. El separador [NUEVO_MENSAJE]
/// lo splittea el sender.
/// </summary>
public partial class OnboardingService
{
    /// <summary>
    /// Step centinela: un humano llevó la conversación y la devolvió con "+". El guion NO debe
    /// re-arrancar (nada de intro/preguntas): ProcessAsync cae al else final → IA libre, que
    /// continúa la charla con todo el contexto del hilo.
    /// </summary>
    public const int StepHumanHandoff = -9;

    /// <summary>Le ofrecimos hasta 2 horarios de demo (Google Calendar, hoy o mañana) y esperamos que elija uno.</summary>
    public const int StepAwaitSlot = -20;

    /// <summary>Eligió horario pero no tenemos su mail: esperamos el mail para reservar.</summary>
    public const int StepAwaitSlotEmail = -21;

    /// <summary>
    /// La APP le ofreció los horarios en su bienvenida (alta desde la app, POST /api/hub/demo-offer) y
    /// esperamos que elija uno: se agenda igual que <see cref="StepAwaitSlot"/>, pero a diferencia de ese
    /// paso no lleva seguimientos automáticos si no contesta (no es una charla que arrancó él).
    /// </summary>
    public const int StepAwaitSlotAppWelcome = -23;

    /// <summary>Pasos en los que el próximo mensaje del lead es la respuesta a horarios de demo ofrecidos.</summary>
    public static bool IsAwaitingDemoSlot(int? step) =>
        step is StepAwaitSlot or StepAwaitSlotEmail or StepAwaitSlotAppWelcome;

    /// <summary>
    /// Terminó las preguntas: le reaccionamos a lo que contó, le dijimos qué le resuelve y le
    /// preguntamos si quiere verlo con sus datos. Recién si dice que sí van los horarios (en las
    /// charlas reales, proponer el cierre después de 1 turno del lead sigue 43%; después de 4, 82%).
    /// </summary>
    public const int StepAwaitDemoOk = -22;

    /// <summary>
    /// Pre-calificación: mandamos SOLO el saludo ("buenass / como estas? buen dia") y esperamos
    /// que conteste antes de la 1ª pregunta, como una persona. Su "bien y vos?" no es una duda.
    /// </summary>
    public const int StepGreeted = -30;

    /// <summary>Le mandamos el pitch que cierra con "queres que te pase los precios?" y esperamos el sí.</summary>
    public const int StepAwaitPricesOk = -31;

    /// <summary>Ya vio los precios; esperamos "para cuando tenias pensado comenzar?" y ahí pasa a la persona.</summary>
    public const int StepAwaitStart = -32;

    /// <summary>El pitch cerró con "te interesa ver una demo?": sí → link + cierre (StepAwaitStart); otra cosa → la persona.</summary>
    public const int StepAwaitDemoLink = -33;

    /// <summary>Se quedó callado y le mandamos el re-saludo de seguimiento (FollowUpStep = dónde había quedado). Contesta → la persona.</summary>
    public const int StepAwaitFollowUpReply = -34;

    /// <summary>
    /// Pre-calificación con el rubro del anuncio: el saludo ya salió con la 1ª pregunta
    /// ("vi que tenes un gimnasio, buenisimo / comentame, como se llama el gimnasio?"). Su respuesta se lee
    /// como al saludo ("bien y vos?" no es una duda) y lo que quede es la respuesta a la 1ª pregunta.
    /// </summary>
    public const int StepGreetedAsked = -35;


    /// <summary>En el saludo pregunta qué es / cómo funciona (y no el precio): eso lo contesta el pitch, no hace falta la persona.</summary>
    private static readonly Regex ExplainRx = new(
        @"como es|como funciona|como seria|como va (esto|el tema)|el tema|de que se trata|que es (esto|eso|el sistema|la app)|que ofrecen|que hace|\binfo\b|informacion|mas datos|me (contas|explicas)|contame|explicame",
        RegexOptions.Compiled);
    /// <summary>Quiere comprar ya ("quiero contratarlo", "como lo contrato", "quiero arrancar"): no se pregunta nada, va a la persona.</summary>
    private static readonly Regex BuyNowRx = new(
        @"quiero (contratar|arrancar|empezar|activar|darme de alta|suscribir|el plan|pagar|abonar)|lo quiero|como (lo )?(contrato|activo|arranco|pago|abono)|me (lo )?(quedo|anoto|sumo)|donde (me )?(anoto|registro|pago)",
        RegexOptions.Compiled);

    /// <summary>"se llama el tano", "se llama padel norte, tenemos 6 canchas": el nombre del negocio en el saludo.</summary>
    private static readonly Regex NameInGreetRx = new(@"se llama\s+([^,.;:!?\n]+?)\s*(?=[,.;:!?\n]| y (?:somos|tengo|tenemos|trabajo|uso|usamos|no|si)\b|$)", RegexOptions.Compiled);
    private static readonly Regex GreetWordsRx = new(
        @"\b(hola+|holis|buenas+|buen dia|buenos dias|buenas tardes|buenas noches|bien|bn|re|muy|todo|tranqui|gracias|joya|y|vos|vs|tu|usted|como|estas|andas|que tal|aca|andamos)\b|[,.;:!?¡¿]",
        RegexOptions.Compiled);

    /// <summary>"bien", "todo bien", "re bien gracias" al principio de la respuesta: es al "como estas?", no el nombre.</summary>
    private static readonly Regex GreetAckRx = new(
        @"^\s*((hola+|buenas+|buen dia|buenas tardes|buenas noches|(todo|muy|re) bien|bien|bn|joya|tranqui|gracias)\b[\s,.!]*)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>"comentame, " del arranque de la 1ª pregunta: al recordarla va sin eso ("y como se llama el gimnasio?").</summary>
    private static readonly Regex LeadInRx = new(@"^\s*(comentame|contame|decime)\s*,?\s*", RegexOptions.Compiled);

    private static readonly Regex PriceAskRx = new(@"precio|cuesta|cuanto (sale|es|vale|cobran)|valor|tarifa|costo|abono|mensual", RegexOptions.Compiled);

    private static readonly Regex PricesYesRx = new(
        @"^(hola |ah |bueno |uh )?(si+|sisi|dale+|ok|oka|okey|bueno|perfecto|genial|de una|obvio|joya|claro|pasa(me|melos|los)?|manda(me|melos|los)?|porfa|por favor|va|vamos|me interesa)\b",
        RegexOptions.Compiled);
    private static readonly Regex PricesNoRx = new(@"\bno\b|ahora no|mas adelante|despues|no gracias", RegexOptions.Compiled);

    private readonly ApplicationDbContext _db;
    private readonly IOnboardingProvisionClient _provision;
    private readonly IEmailSender _email;
    private readonly IAdminAlerter _alerter;
    private readonly ILogger<OnboardingService> _log;
    private readonly IntentClassifier _intents;

    public OnboardingService(ApplicationDbContext db, IOnboardingProvisionClient provision, IEmailSender email,
        IAdminAlerter alerter, ILogger<OnboardingService> log, IntentClassifier intents, GoogleCalendarClient calendar)
    {
        _db = db; _provision = provision; _email = email; _alerter = alerter; _log = log; _intents = intents; _calendar = calendar;
    }

    private readonly GoogleCalendarClient _calendar;

    /// <summary>
    /// Valor de <see cref="OnboardingConfig.DemoEventTypeUri"/> que prende la agenda de demos en Google
    /// Calendar para esa app (la columna viene de cuando era un evento de Calendly).
    /// </summary>
    public const string GoogleCalendarDemo = "google";

    /// <summary>La app agenda demos en Google Calendar y la cuenta está conectada. Se calcula al entrar a ProcessAsync.</summary>
    private bool _calendarOn;

    /// <summary>Simulador (/probar-bot): la reserva en Google Calendar se simula (no se crea nada).</summary>
    public bool DryRunBooking { get; set; }

    /// <summary>Simulador (/probar-bot): el alta no crea la cuenta en la app ni manda el mail.</summary>
    public bool DryRunProvision { get; set; }

    /// <summary>
    /// Dijo que sí a la demo: ofrece hasta 2 horarios libres reales del Google Calendar, solo de hoy o
    /// mañana. Si no hay agenda o no hay horarios, null (el caller pasa a la persona).
    /// </summary>
    private async Task<string?> OfferSlotsAsync(LeadOnboarding ob, OnboardingConfig cfg, Guid leadId, CancellationToken ct)
    {
        if (!_calendarOn) return null;
        var now = DateTimeOffset.UtcNow;
        var free = await _calendar.GetFreeSlotsAsync(now, ct);
        if (free is null || free.Count == 0) return null;
        var two = DemoScheduling.PickTwo(free, now);
        if (two.Count == 0) return null;
        ob.OfferedSlots = two;
        ob.ChosenSlot = null;
        ob.Step = StepAwaitSlot;
        var options = two.Count == 2
            ? DemoScheduling.Local(two[0]).Date == DemoScheduling.Local(two[1]).Date
                ? $"{DemoScheduling.Say(two[0], now)} o a las {DemoScheduling.SayHour(two[1])}"
                : $"{DemoScheduling.Say(two[0], now)} o {DemoScheduling.Say(two[1], now)}"
            : DemoScheduling.Say(two[0], now);
        return two.Count == 2
            ? Spin("{dale|genial}. tengo ", leadId, 91) + options + Spin(", {cual te queda mejor|te sirve alguno}?", leadId, 94)
            : Spin("{dale|genial}. tengo ", leadId, 91) + options + ", te sirve?";
    }

    private async Task<bool> CalendarOnAsync(OnboardingConfig cfg, CancellationToken ct) =>
        string.Equals(cfg.DemoEventTypeUri, GoogleCalendarDemo, StringComparison.OrdinalIgnoreCase)
        && await _calendar.IsConnectedAsync(ct);

    /// <summary>
    /// Con agenda: después del pitch del anuncio, la pregunta de si quiere verlo en una llamada (los
    /// horarios van recién si dice que sí). Sin agenda se usa DemoOffer / el link.
    /// </summary>
    private const string CalendarDemoOffer =
        "{si queres te lo muestro andando con tus datos|te lo puedo mostrar andando con tus datos}, es una videollamada {corta|cortita}. te sirve?";

    private const string DefaultDemoPitch =
        "{si queres te lo muestro andando con tus datos, son 15 minutos por videollamada|te lo puedo mostrar andando con tus datos en una videollamada de 15 minutos}. te sirve?";

    private static readonly Regex DemoYesRx = new(
        @"^(hola |ah |bueno |uh )?(si+|sisi|dale+|ok|oka|okey|bueno|perfecto|genial|de una|obvio|joya|claro|buenisimo|me sirve|me interesa|me encantaria|me gustaria|puede ser|por que no|mostrame|vamos|va)\b",
        RegexOptions.Compiled);
    private static readonly Regex DemoWhenRx = new(@"^(si |dale |ok |bueno )?(y )?(cuando|que dia|que dias|a que hora|que horario|que horarios)\b", RegexOptions.Compiled);
    private static readonly Regex DemoNoRx = new(@"\bno\b|ahora no|mas adelante|despues|no puedo|no tengo tiempo|mandame info|por (aca|escrito)", RegexOptions.Compiled);

    /// <summary>
    /// Reacción a cómo maneja hoy el negocio (la última respuesta del guion), como hacía la persona
    /// en las charlas que vendieron: algo sobre SU caso antes de proponer nada. Genérica entre apps.
    /// </summary>
    private static string ReactTo(string answer, Guid leadId)
    {
        var t = IntentText.Normalize(answer);
        if (Regex.IsMatch(t, @"cuaderno|papel|anotador|libreta|a mano|agenda de papel"))
            return Spin("{uf|uh}, a mano es donde mas se {escapan|pierden} las cosas", leadId, 95);
        if (Regex.IsMatch(t, @"excel|planilla|drive|sheets"))
            return Spin("{el excel|la planilla} anda bien hasta que {crece|se llena} y hay que estar encima de todo", leadId, 95);
        if (Regex.IsMatch(t, @"whatsapp|wpp|whats|mensaje"))
            return Spin("{uf|uh}, por whatsapp se te va {medio dia|un monton de tiempo} contestando", leadId, 95);
        if (Regex.IsMatch(t, @"\bnada\b|ninguno|todavia|recien|por abrir|no abr|arranco|empiezo|empezando|desde cero|de cero"))
            return Spin("{mejor|buenisimo}, asi arrancas ordenado desde el principio", leadId, 95);
        if (Regex.IsMatch(t, @"sistema|\bapp\b|programa|software|fitco|uso |usamos"))
            return Spin("{ah mira|buenisimo}, entonces ya sabes bien lo que te sirve y lo que no", leadId, 95);
        return Spin("{buenisimo|joya|genial}", leadId, 95);
    }

    /// <summary>
    /// Reserva el turno elegido y arma la confirmación. Si Google Calendar falla (ej. alguien lo tomó en el
    /// medio), pasa a la persona para que lo coordine a mano.
    /// </summary>
    private async Task<OnboardingResult> BookChosenAsync(Lead lead, LeadOnboarding ob, OnboardingConfig cfg, string email, CancellationToken ct)
    {
        var slot = ob.ChosenSlot!.Value;
        var phone = string.IsNullOrWhiteSpace(lead.WhatsappPhone) ? null : "+" + new string(lead.WhatsappPhone.Where(char.IsDigit).ToArray());
        var name = MessageRenderer.FirstName(ob.ContactName) is { Length: > 0 } fn ? fn : (ob.GymName ?? lead.Name);
        var app = DemoScheduling.AppName(cfg.ProductKey);
        var title = $"Demo {app} - {ob.GymName ?? lead.Name}";
        var description = $"Demo de {app} agendada por el bot de WhatsApp.\nNegocio: {ob.GymName ?? lead.Name}\n" +
                          $"Contacto: {name}\nWhatsApp: {phone ?? "-"}\nMail: {email}";
        var res = DryRunBooking
            ? new GoogleCalendarClient.Booking(true, "simulado", null)
            : await _calendar.BookAsync(slot, title, description, email, ct);
        ob.Email ??= email;
        if (!res.Ok)
        {
            ob.Step = StepHumanHandoff;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new OnboardingResult(null, OffScript: false, Provisioned: false,
                Handoff: $"eligio {DemoScheduling.Say(slot, DateTimeOffset.UtcNow)} pero no se pudo agendar en Google Calendar ({res.Error}); coordinalo a mano");
        }
        ob.DemoBookedAt = slot;
        ob.DemoEventUri = res.EventId;
        ob.Step = StepHumanHandoff;
        ob.UpdatedAt = DateTimeOffset.UtcNow;
        lead.Status = LeadStatus.DemoScheduled;
        lead.DemoScheduledAt = slot;
        lead.DemoMeetUrl = res.MeetUrl; // con Meet salen los recordatorios de 1 h y 10 min antes
        lead.DemoEventId = res.MeetUrl is null ? null : res.EventId; // antes de cada recordatorio se mira si lo movieron o borraron
        await _db.SaveChangesAsync(ct);
        var when = DemoScheduling.Say(slot, DateTimeOffset.UtcNow);
        return new OnboardingResult(
            Spin("{listo|buenisimo}, quedo agendado para " + when + ". te llega la invitacion al mail con el link de la llamada", lead.Id, 92),
            OffScript: false, Provisioned: false, Handoff: $"demo agendada {when} (Google Calendar, invitacion a {email}{(res.MeetUrl is null ? "" : $", Meet: {res.MeetUrl}")})",
            FunnelStage: MetaFunnel.DemoScheduled);
    }

    /// <summary>
    /// Tipos del diccionario que, en modo pre-calificación, disparan el pase inmediato: el lead pidió o
    /// preguntó algo que tiene que contestar la persona (y rápido: el precio respondido en menos de 5
    /// minutos sigue el 71% vs 27% a la hora).
    /// </summary>
    private static readonly HashSet<string> HandoffNowTypes = new()
    {
        "precio", "pago", "pide_llamada", "pide_material", "prueba", "como_funciona", "interes", "desconfianza",
        "ya_tiene", "no_decisor", "mas_adelante", "lo_veo", "soporte", "horario", "de_donde", "no_audio", "rechazo",
    };

    private static readonly Regex OpeningSoonRx = new(@"\babr(o|imos|e|iendo)\b|inaugur|por abrir|no abr|recien (arranco|empiezo|abr)|todavia no (arranque|empece)|estoy armando", RegexOptions.Compiled);
    /// <summary>El lead nos devolvió el saludo ("bien y vos?", "todo bien, vos?", "que tal vos").</summary>
    private static readonly Regex ReciprocalAnyCaseRx = new(ReciprocalPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const string ReciprocalPattern = @"\b(y vos|y tu|vos|y usted|como (estas|andas|va)|que tal|todo bien)\b\s*\?*";
    private static readonly Regex ReciprocalRx = new(ReciprocalPattern, RegexOptions.Compiled);

    private static readonly Regex AsksToolRx = new(@"sistema|como (llevas|tomas|manejas|cobras|registras)|que usas", RegexOptions.Compiled);

    private static readonly Regex WantsToPayRx = new(
        @"quiero (pagar|abonar|contratar|el plan)|como (te )?(pago|abono|contrato)|hago el pago|hacer el pago|voy a (pagar|abonar|transferir)|puedo pagar|necesito pagar|donde (pago|abono)|pasame (el |tu )?(alias|cbu|link)|comprobante|ya (te )?(pague|transferi|abone)",
        RegexOptions.Compiled);

    private static readonly Regex SpinRx = new(@"\{([^{}]*\|[^{}]*)\}", RegexOptions.Compiled);

    /// <summary>Elige una variante de {a|b} por lead+paso (estable si se reprocesa el mismo turno).</summary>
    /// <summary>
    /// No contestó el saludo: el bot sigue con la 1ª pregunta (una sola) y espera. Null = no aplica.
    /// </summary>
    public async Task<OnboardingResult?> ContinueAfterSilentGreetingAsync(Lead lead, OnboardingConfig cfg, CancellationToken ct)
    {
        // Antes acá iba el pitch entero + demo + cierre (8 mensajes seguidos a alguien que no contestó
        // ni el saludo): sonaba a bot. Ahora va UNA pregunta corta y se espera a que conteste; el pitch
        // sale recién cuando hay charla (2026-10-16).
        var ob = await _db.Set<LeadOnboarding>().FirstOrDefaultAsync(o => o.LeadId == lead.Id, ct);
        if (ob is null || ob.Step != StepGreeted) return null;
        var questions = await QuestionsForAsync(lead, cfg, ob, ct);
        if (questions.Count == 0) return null;
        ob.Step = 1;
        ob.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return new OnboardingResult(PresentAs(questions[0], cfg), OffScript: false, Provisioned: false);
    }

    /// <summary>Las preguntas del guion como se las hicimos a ESTE lead (rubro del anuncio, clases vs pase libre).</summary>
    private async Task<List<string>> QuestionsForAsync(Lead lead, OnboardingConfig cfg, LeadOnboarding ob, CancellationToken ct)
    {
        var ad = lead.AdId is null ? null : await _db.MetaAds.AsNoTracking().FirstOrDefaultAsync(a => a.AdId == lead.AdId, ct);
        if (ScriptFor(cfg, ad) is { } script) return script.Questions.ToList();
        var questions = cfg.Questions.ToList();
        if (questions.Count == 0) return questions;
        if (ad?.BusinessRef is { } negocio && !string.IsNullOrWhiteSpace(cfg.KnownBusinessQuestion))
            questions[0] = cfg.KnownBusinessQuestion.Replace("{negocio}", negocio);
        return AdaptQuestionsToRubro(questions, string.Join(" ",
            ob.GymName, lead.Name, lead.AdTitle, lead.SearchCategory, ad?.BusinessRef));
    }

    /// <summary>Pasos de la pre-calificación donde el lead se puede quedar callado y le hacemos seguimiento.</summary>
    public static bool IsFollowUpStage(int step) =>
        step is >= 1 and <= 10 or StepAwaitDemoLink or StepAwaitDemoOk or StepAwaitSlot or StepAwaitStart or StepAwaitPricesOk or StepGreetedAsked;

    /// <summary>
    /// Seguimiento sin IA al lead que se quedó callado en la pre-calificación: un re-saludo "como si nada"
    /// con el gancho de la config (<see cref="OnboardingConfig.FollowUpMessages"/>), no "seguis por ahi?".
    /// Máx. uno por mensaje cargado (2). El paso donde había quedado se guarda en FollowUpStep y la
    /// charla queda esperando: si contesta, va a la persona (no es la respuesta a la pregunta pendiente).
    /// </summary>
    public async Task<string?> StageFollowUpAsync(Lead lead, OnboardingConfig cfg, CancellationToken ct)
    {
        var ob = await _db.Set<LeadOnboarding>().FirstOrDefaultAsync(o => o.LeadId == lead.Id, ct);
        if (ob is null || !(IsFollowUpStage(ob.Step) || ob.Step == StepAwaitFollowUpReply)) return null;
        var count = ob.Step == StepAwaitFollowUpReply ? ob.FollowUpCount : 0;
        if (count >= cfg.FollowUpMessages.Count) return null;
        if (ob.Step != StepAwaitFollowUpReply) ob.FollowUpStep = ob.Step;
        var stage = ob.FollowUpStep ?? ob.Step;
        var text = await FollowUpTextForStageAsync(lead, cfg, ob, stage, Spin(cfg.FollowUpMessages[count], lead.Id, 200 + count), ct);
        if (string.IsNullOrWhiteSpace(text)) return null;
        ob.Step = StepAwaitFollowUpReply;
        ob.FollowUpCount = count + 1;
        ob.LastFollowUpAt = DateTimeOffset.UtcNow;
        ob.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return PresentAs(text, cfg);
    }

    /// <summary>
    /// Ping de ~20 min al lead que no contestó (<see cref="OnboardingConfig.QuickNudge"/>). No toca el paso:
    /// si contesta, sigue el guion donde estaba. En el cierre (ya vio demo y precios) usa
    /// <see cref="OnboardingConfig.QuickNudgeAfterDemo"/>, que puede ofrecer la llamada porque ahí cualquier
    /// respuesta pasa a la persona. null = no corresponde (otro paso, ya se mandó en las últimas 24 h, texto vacío).
    /// </summary>
    public async Task<string?> QuickNudgeAsync(Lead lead, OnboardingConfig cfg, CancellationToken ct)
    {
        var ob = await _db.Set<LeadOnboarding>().FirstOrDefaultAsync(o => o.LeadId == lead.Id, ct);
        if (ob is null || !IsFollowUpStage(ob.Step)) return null;
        var now = DateTimeOffset.UtcNow;
        if (ob.QuickNudgeAt is { } last && now - last < TimeSpan.FromHours(24)) return null;
        var configured = ob.Step == StepAwaitStart && !string.IsNullOrWhiteSpace(cfg.QuickNudgeAfterDemo)
            ? cfg.QuickNudgeAfterDemo : cfg.QuickNudge;
        if (string.IsNullOrWhiteSpace(configured)) return null;
        ob.QuickNudgeAt = now;
        ob.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return PresentAs(Spin(configured, lead.Id, 300), cfg);
    }

    private static readonly Regex PriceMentionRx = new(@"precio", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UrlRx = new(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// El seguimiento tiene que ser coherente con dónde quedó la charla: "pudiste ver los precios?" solo si el
    /// bot de verdad los mandó (llegó a StepAwaitStart por el paso de precios). Si quedó a mitad de las preguntas,
    /// la burbuja de precios se cambia por la pregunta pendiente (re-saludo + misma pregunta, como una persona);
    /// si vio la demo, "pudiste verlo andando?"; en otro paso, solo el re-saludo. A mitad de las preguntas SIEMPRE
    /// se re-pregunta la pendiente, así su respuesta retoma el guion (ver el handler de StepAwaitFollowUpReply).
    /// </summary>
    private async Task<string> FollowUpTextForStageAsync(Lead lead, OnboardingConfig cfg, LeadOnboarding ob, int stage, string configured, CancellationToken ct)
    {
        // StepAwaitStart se alcanza también por la demo (sin precios): se mira si el link de precios salió en el chat.
        var pricesSent = false;
        if (stage == StepAwaitStart && !string.IsNullOrWhiteSpace(cfg.PricesMessage))
        {
            var url = UrlRx.Match(cfg.PricesMessage) is { Success: true } um ? um.Value : null;
            pricesSent = url is not null && await _db.ConversationMessages.AnyAsync(m => m.LeadId == lead.Id
                && m.Direction == MessageDirection.Outbound && m.Text.Contains(url), ct);
        }
        var bubbles = configured.Split(NL, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var questionStage = stage is >= 1 and <= 10 or StepGreetedAsked;
        if (!questionStage && (pricesSent || !bubbles.Any(b => PriceMentionRx.IsMatch(b)))) return configured;

        string? pending = null;
        if (questionStage)
        {
            var questions = await QuestionsForAsync(lead, cfg, ob, ct);
            var i = stage == StepGreetedAsked ? 0 : stage - 1;
            if (i >= 0 && i < questions.Count) pending = Spin(questions[i], lead.Id, i + 1);
        }
        else if (stage == StepAwaitStart && !string.IsNullOrWhiteSpace(cfg.DemoLink))
            pending = "pudiste verlo andando?";

        var kept = bubbles.Where(b => !PriceMentionRx.IsMatch(b)).ToList();
        if (pending is not null && !PriceMentionRx.IsMatch(pending)) kept.Add(pending);
        return string.Join(NL, kept);
    }

    private bool DemoStepEnabled(OnboardingConfig cfg) =>
        _calendarOn || (!string.IsNullOrWhiteSpace(cfg.DemoLink) && !string.IsNullOrWhiteSpace(cfg.StartQuestion));

    /// <summary>
    /// Lo que sigue al pitch. Sin <see cref="OnboardingConfig.DemoOffer"/> (lo normal): la demo va directo
    /// ("mira, aca lo podes ver andando" + link) y el cierre "para cuando…" — no le pedimos permiso, no hay
    /// "no" servido. Con DemoOffer: primero la pregunta y el link recién si dice que sí.
    /// </summary>
    private string DemoTail(OnboardingConfig cfg, Guid leadId) =>
        _calendarOn ? Spin(CalendarDemoOffer, leadId, 99)
        : string.IsNullOrWhiteSpace(cfg.DemoOffer)
            ? Join(Spin(cfg.DemoLink, leadId, 97), Spin(cfg.StartQuestion, leadId, 98))
            : Spin(cfg.DemoOffer, leadId, 99);

    private int AfterDemoStep(OnboardingConfig cfg) =>
        _calendarOn ? StepAwaitDemoOk
        : string.IsNullOrWhiteSpace(cfg.DemoOffer) ? StepAwaitStart : StepAwaitDemoLink;

    /// <summary>El pitch del ángulo del anuncio; si no hay, el por defecto (ángulo vacío).</summary>
    /// <summary>El anuncio tiene guion propio (preguntas distintas a las de la config): ver <see cref="AnglePitch.Questions"/>.</summary>
    private static AnglePitch? ScriptFor(OnboardingConfig cfg, MetaAd? ad) =>
        PitchFor(cfg, ad) is { Questions.Count: > 0 } p && (!string.IsNullOrWhiteSpace(p.Angle) || cfg.Questions.Count == 0) ? p : null;

    /// <summary>Preguntó el precio y el anuncio tiene respuesta cargada (<see cref="AnglePitch.PriceReply"/>): se la decimos antes del pase.</summary>
    private static string? PriceReplyFor(OnboardingConfig cfg, MetaAd? ad, string text, Guid leadId) =>
        PitchFor(cfg, ad) is { PriceReply: { Length: > 0 } pr } && PriceAskRx.IsMatch(IntentText.Normalize(text))
            ? Spin(pr, leadId, 94) : null;

    private static AnglePitch? PitchFor(OnboardingConfig cfg, MetaAd? ad) =>
        cfg.AnglePitches.FirstOrDefault(p => !string.IsNullOrWhiteSpace(ad?.Angle)
            && string.Equals(p.Angle, ad!.Angle, StringComparison.OrdinalIgnoreCase))
        ?? cfg.AnglePitches.FirstOrDefault(p => string.IsNullOrWhiteSpace(p.Angle));

    private static string Spin(string text, Guid leadId, int step)
    {
        var rnd = new Random(leadId.GetHashCode() ^ step);
        return SpinRx.Replace(text, m => { var o = m.Groups[1].Value.Split('|'); return o[rnd.Next(o.Length)].Trim(); });
    }

    /// <summary>"{seller}" → el nombre con el que se presenta el bot en esta app ("mateo"), si está configurado.</summary>
    private static string? PresentAs(string? text, OnboardingConfig cfg)
        => text is null || string.IsNullOrWhiteSpace(cfg.PresentAs) ? text : text.Replace("{seller}", cfg.PresentAs.Trim());

    /// <summary>
    /// Manda el link de acceso por MAIL (canal único para links: WhatsApp está restringido
    /// para enviarlos). Un reintento porque los fallos SMTP suelen ser transitorios.
    /// </summary>
    public async Task<bool> SendAccessEmailAsync(string to, string appName, string url, CancellationToken ct)
    {
        if (!_email.IsConfigured) return false;
        var subject = $"Tu acceso a {appName}";
        var body =
            $"<p>Hola! Tu cuenta de <b>{appName}</b> ya está lista.</p>" +
            $"<p><a href=\"{url}\">Entrar a mi cuenta</a></p>" +
            "<p>Es un acceso directo, sin usuario ni contraseña. Cualquier cosa respondé el WhatsApp.</p>";
        return await _email.SendAsync(to, subject, body, appName, ct)
            || await _email.SendAsync(to, subject, body, appName, ct);
    }

    /// <summary>
    /// Arranca el onboarding self-serve como PRIMER contacto de un lead de Meta Lead Ads:
    /// crea el LeadOnboarding (Step→1) y encola intro + 1ª pregunta al outbox. Devuelve
    /// false si no aplica (otro origen, flag apagado, config sin self-serve) — el caller
    /// cae al drip normal.
    ///
    /// Es el ÚNICO camino válido para encolar el primer mensaje de estos leads, y lo
    /// comparten ingest y rebalancer. Sin esto, el rebalancer (que solo conocía
    /// EnqueueLeadMessages) les encolaba la CADENCIA, y al responder el lead el agente
    /// arrancaba el onboarding igual → dos openers con pitch distinto al mismo lead.
    /// </summary>
    public async Task<bool> TryKickoffAsync(Lead lead, Product product, Seller seller,
        string whatsappPhone, string instanceName, IMessageRenderer renderer, CancellationToken ct)
    {
        if (lead.Source != LeadSource.MetaLeadAd) return false;
        if (!await _db.IsFlagOnAsync("onboarding", false, ct)) return false;
        var cfg = await _db.OnboardingConfigs.FirstOrDefaultAsync(
            c => c.Enabled && c.SelfServe && c.ProductKey == product.ProductKey, ct);
        if (cfg is null) return false;

        var ob = await ProcessAsync(lead, string.Empty, cfg, ct);
        if (string.IsNullOrWhiteSpace(ob.Reply)) return false;

        // El onboarding toma la conversación: la cadencia pendiente que haya dejado un
        // path viejo muere acá — dos guiones no conviven en el mismo chat.
        var pendingCadence = await _db.Outbox
            .Where(o => o.LeadId == lead.Id && o.Status == OutboxStatus.Scheduled && o.StepIndex != null)
            .ToListAsync(ct);
        foreach (var row in pendingCadence)
        {
            row.Status = OutboxStatus.Cancelled;
            row.Error = "Onboarding kickoff: la cadencia no convive con el guion de alta";
        }

        OutboxEnqueueHelper.EnqueueOnboardingText(_db, lead, seller, whatsappPhone, instanceName,
            renderer.RenderTemplate(ob.Reply!, lead, product, seller));
        return true;
    }

    private static readonly Regex KeywordRx = new(
        @"\b(precio|costo|cuesta|cu[aá]nto sale|cu[aá]nto vale|valor|tarifa|presupuesto|info|informaci[oó]n|qu[eé] es|c[oó]mo funciona|para qu[eé] sirve|qu[eé] hace|demo|prueba|gratis|trial|probar|funcion(a|es)|features|caracter[ií]sticas|qu[eé] incluye)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex EmailRx = new(@"[^\s@]+@[^\s@]+\.[^\s@]+", RegexOptions.Compiled);
    // Señales de que el lead está preguntando/dudando en vez de contestar. En el paso del mail
    // esto evita el "pasame el mail" robótico: primero resolvemos la duda, después pedimos el mail.
    private static readonly Regex DoubtRx = new(
        @"(\?|no s[eé]\b|no estoy segur|no entiend|(duda|consulta|pregunta)s?\b|y si\b|se puede|puedo\b|es seguro|no me convence|desconf[ií])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // El lead se fue del guion sin preguntar un precio: objeción, excusa, o simplemente
    // otro tema. Si no lo detectamos, el bot le pasa por arriba con la siguiente pregunta
    // del script y queda contestando a algo que el lead nunca dijo.
    private static readonly Regex OffTopicRx = new(
        @"(ya (tengo|uso|tenemos|usamos|estoy usando|trabajo con|contrat)|otro sistema|no me interesa|no gracias|mas adelante|m[aá]s adelante|otro momento|estoy (de viaje|ocupad|en)|ahora no|despu[eé]s te (escribo|hablo|aviso)|te aviso|qui[eé]n (sos|habla|es)|de d[oó]nde (sos|hablan)|sos un bot|es un bot|c[oó]mo conseguiste|de donde sacaste)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string NL = "[NUEVO_MENSAJE]";

    // Typos clásicos de dominio tipeados a mano en WhatsApp. Se corrigen en silencio antes de
    // provisionar (un "gmial.com" crea una cuenta con mail muerto y el cliente nunca recibe nada).
    private static readonly Dictionary<string, string> DomainFixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gmial.com"] = "gmail.com", ["gmai.com"] = "gmail.com", ["gmal.com"] = "gmail.com",
        ["gamil.com"] = "gmail.com", ["gemail.com"] = "gmail.com", ["gmail.co"] = "gmail.com",
        ["gmail.con"] = "gmail.com", ["gmail.cm"] = "gmail.com", ["gmaill.com"] = "gmail.com",
        ["hotmial.com"] = "hotmail.com", ["hotmal.com"] = "hotmail.com", ["hotmil.com"] = "hotmail.com",
        ["hotmail.con"] = "hotmail.com", ["hotmail.co"] = "hotmail.com", ["hormail.com"] = "hotmail.com",
        ["outlok.com"] = "outlook.com", ["outlook.con"] = "outlook.com",
        ["yaho.com"] = "yahoo.com", ["yahooo.com"] = "yahoo.com", ["yahoo.con"] = "yahoo.com",
        ["icloud.con"] = "icloud.com", ["iclod.com"] = "icloud.com",
    };

    /// <summary>Corrige typos obvios del dominio ("juan@gmial.con" → "juan@gmail.com"). También
    /// arregla el TLD ".con"/".cm" pegado a dominios conocidos. Devuelve el mail final.</summary>
    private static string FixEmailTypos(string email)
    {
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1) return email;
        var local = email[..at];
        var domain = email[(at + 1)..].Trim().TrimEnd('.');
        if (DomainFixes.TryGetValue(domain, out var fixedDomain)) return local + "@" + fixedDomain;
        // TLD ".con"/".cm" es SIEMPRE typo de ".com"
        if (domain.EndsWith(".con", StringComparison.OrdinalIgnoreCase)) return local + "@" + domain[..^4] + ".com";
        if (domain.EndsWith(".cm", StringComparison.OrdinalIgnoreCase) && !domain.EndsWith("cameroon.cm", StringComparison.OrdinalIgnoreCase))
            return local + "@" + domain[..^3] + ".com";
        return local + "@" + domain;
    }

    public async Task<OnboardingResult> ProcessAsync(Lead lead, string lastMessage, OnboardingConfig cfg, CancellationToken ct, string? recentBurst = null)
    {
        _calendarOn = await CalendarOnAsync(cfg, ct);
        var ob = await _db.Set<LeadOnboarding>().FirstOrDefaultAsync(o => o.LeadId == lead.Id, ct);
        if (ob is null)
        {
            ob = new LeadOnboarding { LeadId = lead.Id, Step = 0, ContactName = lead.Name };
            _db.Add(ob);
        }

        var msg = (lastMessage ?? string.Empty).Trim();
        var lower = msg.ToLowerInvariant();

        // Guion closer de GymHero (flag closer-gymhero): leads nuevos y los que ya están en él.
        if (await UsesCloserAsync(lead, cfg, ob, ct))
            return await ProcessCloserAsync(lead, ob, msg, string.IsNullOrWhiteSpace(recentBurst) ? msg : recentBurst!, cfg, ct);

        // ── Precios: dijo que sí → precios + "para cuando…"; otra cosa (no, una pregunta) → la persona ──
        if (ob.Step == StepAwaitPricesOk)
        {
            var t = IntentText.Normalize(msg);
            var yes = PricesYesRx.IsMatch(t) && !PricesNoRx.IsMatch(t) && !msg.Contains('?') && IntentText.WordCount(t) <= 12;
            if (!yes)
            {
                ob.Step = StepHumanHandoff;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(null, OffScript: false, Provisioned: false,
                    Handoff: msg.Contains('?') ? "pregunto algo antes de ver los precios" : "no pidio los precios de una");
            }
            ob.Step = StepAwaitStart;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            var prices = Spin(cfg.PricesMessage, lead.Id, 97);
            var start = Spin(cfg.StartQuestion, lead.Id, 98);
            return cfg.PricesMediaAssetIds.Count > 0
                ? new OnboardingResult("{dale|de una}, ahi te paso", OffScript: false, Provisioned: false,
                    MediaAssetIds: cfg.PricesMediaAssetIds, PostMediaText: Join(prices, start))
                : new OnboardingResult(Join(prices, start), OffScript: false, Provisioned: false);
        }
        // ── Contestó el re-saludo de seguimiento ("si, contame", "cual es la promo?"): la persona sigue ──
        // Si el seguimiento re-preguntó la pregunta pendiente del guion, su respuesta sigue el guion
        // (las dudas/precio las resuelve el flujo normal, que pasa a la persona).
        if (ob.Step == StepAwaitFollowUpReply && ob.FollowUpStep is { } fu && (fu is >= 1 and <= 10 or StepGreetedAsked))
        {
            ob.Step = fu;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
        }
        if (ob.Step == StepAwaitFollowUpReply)
        {
            ob.Step = StepHumanHandoff;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            lead.Status = LeadStatus.Interested;
            await _db.SaveChangesAsync(ct);
            var said = msg.Length > 80 ? msg[..80] + "…" : msg;
            return new OnboardingResult(null, OffScript: false, Provisioned: false,
                Handoff: $"contesto al seguimiento (promo): {said}");
        }
        // ── Demo: dijo que sí → link + "para cuando…"; no, precio u otra pregunta → la persona ──
        if (ob.Step == StepAwaitDemoLink)
        {
            var t = IntentText.Normalize(msg);
            if (msg.Contains('?') || PriceAskRx.IsMatch(t) || PricesNoRx.IsMatch(t))
            {
                ob.Step = StepHumanHandoff;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                var said = msg.Length > 80 ? msg[..80] + "…" : msg;
                return new OnboardingResult(null, OffScript: false, Provisioned: false,
                    Handoff: msg.Contains('?') || PriceAskRx.IsMatch(t) ? $"pregunto: {said}" : $"no quiso ver la demo: {said}");
            }
            ob.Step = StepAwaitStart;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new OnboardingResult(PresentAs(Join(Spin(cfg.DemoLink, lead.Id, 97), Spin(cfg.StartQuestion, lead.Id, 98)), cfg),
                OffScript: false, Provisioned: false);
        }
        if (ob.Step == StepAwaitStart)
        {
            ob.Step = StepHumanHandoff;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            var answer = msg.Length > 80 ? msg[..80] + "…" : msg;
            var sawPrices = !string.IsNullOrWhiteSpace(cfg.PricesMessage);
            return new OnboardingResult(null, OffScript: false, Provisioned: false,
                Handoff: msg.Contains('?')
                    ? (sawPrices ? $"vio los precios y pregunto: {answer}" : $"pregunto: {answer}")
                    : (sawPrices ? $"vio los precios, para cuando arranca: {answer}" : $"contesto al cierre: {answer}"));
        }

        // ── Le preguntamos si quiere verlo con sus datos: sí → horarios; otra cosa → la persona ──
        if (ob.Step == StepAwaitDemoOk)
        {
            var t = IntentText.Normalize(msg);
            // "si, cuando?" / "a que hora seria?" también es un sí: la respuesta son los horarios.
            var askWhen = DemoWhenRx.IsMatch(t);
            var yes = (DemoYesRx.IsMatch(t) || askWhen) && !DemoNoRx.IsMatch(t)
                      && (!msg.Contains('?') || askWhen) && IntentText.WordCount(t) <= 12;
            var offer = yes ? await OfferSlotsAsync(ob, cfg, lead.Id, ct) : null;
            if (offer is not null)
            {
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(PresentAs(offer, cfg), OffScript: false, Provisioned: false);
            }
            ob.Step = StepHumanHandoff;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new OnboardingResult(null, OffScript: false, Provisioned: false,
                Handoff: yes ? "dijo que si a la demo pero no hay horarios libres hoy ni mañana en el calendario: coordinalo a mano"
                             : "le propusimos verlo con sus datos y no dijo que si de una");
        }

        // ── Agendado de demo (Google Calendar): esperando que elija horario o que pase el mail ──────────
        if (IsAwaitingDemoSlot(ob.Step))
        {
            var burstText = string.IsNullOrWhiteSpace(recentBurst) ? msg : recentBurst!;
            if (ob.Step is StepAwaitSlot or StepAwaitSlotAppWelcome)
            {
                var slotNow = DateTimeOffset.UtcNow;
                var slotReply = DemoScheduling.ParseReply(msg, ob.OfferedSlots, slotNow);
                var pick = slotReply.Pick;
                if (pick is null && slotReply.Alternative is { } alt)
                {
                    // "hoy no podre": ese horario no se agenda. Queda el otro y se le pregunta antes de agendarlo.
                    var other = ob.OfferedSlots[alt];
                    ob.OfferedSlots = new List<DateTimeOffset> { other };
                    ob.UpdatedAt = slotNow;
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(
                        Spin("{no hay problema|todo bien}. ", lead.Id, 96) + DemoScheduling.Say(other, slotNow) + " te queda bien?",
                        OffScript: false, Provisioned: false);
                }
                if (pick is null)
                {
                    // Otro horario, una pregunta o no se entiende: lo coordina la persona.
                    ob.Step = StepHumanHandoff;
                    ob.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(null, OffScript: false, Provisioned: false,
                        Handoff: "le ofrecimos horarios de demo y no eligio uno claro");
                }
                ob.ChosenSlot = ob.OfferedSlots[pick.Value];
                var known = ob.Email ?? (EmailRx.Match(burstText) is { Success: true } m1 ? FixEmailTypos(m1.Value.Trim()) : null);
                if (known is not null) return await BookChosenAsync(lead, ob, cfg, known, ct);
                ob.Step = StepAwaitSlotEmail;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(Spin("{genial|perfecto}. pasame tu mail asi te llega la invitacion con el link de la llamada", lead.Id, 93),
                    OffScript: false, Provisioned: false);
            }
            var em = EmailRx.Match(burstText);
            if (!em.Success)
            {
                ob.Step = StepHumanHandoff;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(null, OffScript: false, Provisioned: false,
                    Handoff: $"eligio {DemoScheduling.Say(ob.ChosenSlot!.Value, DateTimeOffset.UtcNow)} pero no paso el mail");
            }
            return await BookChosenAsync(lead, ob, cfg, FixEmailTypos(em.Value.Trim()), ct);
        }
        // El mail puede venir en un mensaje y el lead seguir escribiendo (ráfaga). Buscamos el
        // mail en TODA la ráfaga desde nuestra última respuesta, no solo en el último mensaje.
        var burst = string.IsNullOrWhiteSpace(recentBurst) ? msg : recentBurst;

        // ── Reenganche: el lead YA recibió el opener (que se presenta y promete precios) ──
        // El guion NO se re-presenta: ReengageIntro reacciona y cumple la promesa, y las
        // ReengageQuestions suelen ser más cortas (el opener ya hizo la pregunta calificadora).
        var reengage = lead.Source == LeadSource.ProductReengage;
        var hasReengageIntro = reengage && !string.IsNullOrWhiteSpace(cfg.ReengageIntro);
        var effectiveIntro = hasReengageIntro ? cfg.ReengageIntro : cfg.Intro;

        // ── Apps multi-perfil: antes de las preguntas, elegir la persona ───────────────
        var hasPersonas = !string.IsNullOrWhiteSpace(cfg.PersonaQuestion);
        var personas = hasPersonas
            ? await _db.Set<OnboardingPersona>().Where(p => p.ProductKey == cfg.ProductKey).OrderBy(p => p.SortOrder).ToListAsync(ct)
            : new List<OnboardingPersona>();
        if (personas.Count == 0) hasPersonas = false;
        var persona = ob.PersonaKey is null ? null : personas.FirstOrDefault(p => p.Key == ob.PersonaKey);

        if (hasPersonas && persona is null)
        {
            // Step 0 = recién llegó el ad → intro + pregunta de persona; -1 = esperando que elija.
            if (ob.Step == 0)
            {
                ob.Step = -1;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(Join(effectiveIntro, cfg.PersonaQuestion), OffScript: false, Provisioned: false);
            }
            var picked = DetectPersona(personas, lower);
            if (picked is null && ob.GymRetries < 1)
            {
                ob.GymRetries++; // re-preguntamos una vez (el contador se resetea al fijar la persona)
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult("perdón, no te seguí 🙏 " + LastSegment(cfg.PersonaQuestion), OffScript: false, Provisioned: false);
            }
            persona = picked ?? personas[0]; // tras el re-ask, default a la primera
            ob.PersonaKey = persona.Key;
            ob.GymRetries = 0;
            ob.Step = 1;
            ob.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return new OnboardingResult(persona.Questions.Count > 0 ? persona.Questions[0] : persona.EmailPrompt,
                OffScript: false, Provisioned: false);
        }

        // ── Settings activos: de la persona elegida, o del config si la app es de una sola persona ──
        var questions = persona?.Questions
            ?? (reengage && cfg.ReengageQuestions.Count > 0 ? cfg.ReengageQuestions : cfg.Questions);
        var emailPrompt = persona is null ? cfg.EmailPrompt : persona.EmailPrompt;
        var provisionUrl = persona is null ? cfg.ProvisionUrl : persona.ProvisionUrl;
        var provisionNameField = persona is null ? cfg.ProvisionNameField : persona.ProvisionNameField;
        var successMessage = persona is null ? cfg.SuccessMessage : persona.SuccessMessage;
        var provisionExtra = persona?.ProvisionExtra;
        var intro = effectiveIntro;

        // El anuncio ya dijo el rubro ("Tengo una barberia y quiero…"): no se lo volvemos a preguntar.
        var ad = lead.AdId is null ? null : await _db.MetaAds.AsNoTracking().FirstOrDefaultAsync(a => a.AdId == lead.AdId, ct);
        // Anuncio con guion propio (ej. EFCloud sistemas a medida vs web): sus preguntas y su saludo.
        var adScript = persona is null && !reengage ? ScriptFor(cfg, ad) : null;
        if (adScript is not null)
        {
            questions = adScript.Questions;
            if (!string.IsNullOrWhiteSpace(adScript.Intro)) intro = adScript.Intro;
        }
        if (adScript is null && persona is null && !reengage && questions.Count > 0 && ad?.BusinessRef is { } negocio
            && !string.IsNullOrWhiteSpace(cfg.KnownBusinessQuestion))
        {
            questions = questions.ToList();
            questions[0] = cfg.KnownBusinessQuestion.Replace("{negocio}", negocio);
        }

        // Rubro de clases (pilates, yoga…): "clases con turnos o pase libre" no tiene sentido, se cambia.
        questions = AdaptQuestionsToRubro(questions, string.Join(" ",
            ob.GymName, lead.Name, lead.AdTitle, lead.SearchCategory, ad?.BusinessRef, msg, recentBurst));

        var n = questions.Count;
        if (n == 0) return new OnboardingResult(null, OffScript: true, Provisioned: false); // sin preguntas → IA libre

        // ── Pre-calificación: contestó el saludo → reacción corta + 1ª pregunta ──────────
        if (ob.Step is StepGreeted or StepGreetedAsked)
        {
            var greetBurst = string.IsNullOrWhiteSpace(recentBurst) ? msg : recentBurst!;
            var (gKey, gConfident) = (await _intents.GetMatcherAsync(ct)).ClassifyWithConfidence(msg, "como estas?");
            // "bien y vos?" no es una pregunta para la persona; cualquier otra pregunta sí ("do you speak
            // english?", "como funciona?"), igual que lo concreto (precio, info, llamada).
            var lowerGreet = CopyStyle.Clean(greetBurst).ToLowerInvariant();
            var askedBack = ReciprocalRx.IsMatch(lowerGreet);
            // Sacamos los "y vos?" (pueden venir en el medio: "bien y vos?, se llama el tano") y vemos si queda otra pregunta.
            var realQuestion = ReciprocalRx.Replace(lowerGreet, " ").Contains('?');
            // "Como es el tema?": le explicamos y ofrecemos la demo (como lo hace la persona), sin
            // preguntarle nada antes. Precio u otra pregunta → la persona, como siempre.
            if (DemoStepEnabled(cfg) && ExplainRx.IsMatch(lowerGreet) && !PriceAskRx.IsMatch(lowerGreet))
            {
                var gp = PitchFor(cfg, ad);
                if (gp is not null)
                {
                    lead.Status = LeadStatus.Interested;
                    ob.Step = AfterDemoStep(cfg);
                    ob.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(PresentAs(Join(Spin(gp.Text, lead.Id, 95), DemoTail(cfg, lead.Id)), cfg),
                        OffScript: false, Provisioned: false, MediaAssetIds: gp.MediaAssetIds is { Count: > 0 } gm ? gm : null);
                }
            }
            if (BuyNowRx.IsMatch(lowerGreet))
            {
                // El lead más caliente: no lo hacemos esperar con preguntas.
                lead.Status = LeadStatus.Interested;
                ob.Step = StepHumanHandoff;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                var said = msg.Length > 80 ? msg[..80] + "…" : msg;
                return new OnboardingResult(null, OffScript: false, Provisioned: false, Handoff: $"quiere contratar: {said}");
            }
            if (KeywordRx.IsMatch(greetBurst.ToLowerInvariant()) || realQuestion || (gConfident && HandoffNowTypes.Contains(gKey)))
            {
                ob.Step = StepHumanHandoff;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(PresentAs(PriceReplyFor(cfg, ad, greetBurst, lead.Id), cfg), OffScript: false, Provisioned: false,
                    Handoff: KeywordRx.IsMatch(greetBurst.ToLowerInvariant()) ? "pidio precio o info"
                        : gConfident && HandoffNowTypes.Contains(gKey) ? $"señal: {gKey}"
                        : "pregunto algo en el saludo");
            }
            // Ya nos dijo cómo se llama ("bien y vos?, se llama el tano"): no se lo volvemos a preguntar.
            // Si además contó más cosas ("se llama X, 4 chicas y no uso nada"), ya respondió todo → pitch.
            if (NameInGreetRx.Match(lowerGreet) is { Success: true } nm && nm.Groups[1].Value.Trim().Length >= 2)
            {
                var name = nm.Groups[1].Value.Trim();
                ob.GymName = Trunc(name, 160);
                if (!IsBusinessNameSuspicious(name)) lead.Name = name;
                var rest = GreetWordsRx.Replace(ReciprocalRx.Replace(lowerGreet.Replace(nm.Value, " "), " "), " ");
                var restWords = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
                var np = PitchFor(cfg, ad);
                if (restWords >= 3 && np is not null && DemoStepEnabled(cfg))
                {
                    lead.Status = LeadStatus.Interested;
                    ob.Step = AfterDemoStep(cfg);
                    ob.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(
                        PresentAs(Join(Spin(np.Text, lead.Id, 95), DemoTail(cfg, lead.Id)), cfg),
                        OffScript: false, Provisioned: false, MediaAssetIds: np.MediaAssetIds is { Count: > 0 } nmm ? nmm : null,
                        FunnelStage: MetaFunnel.Qualified); // contó todo en el saludo: es como terminar las preguntas
                }
                if (n >= 2)
                {
                    ob.Step = 2;
                    ob.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(PresentAs(questions[1], cfg), OffScript: false, Provisioned: false);
                }
            }
            // Si nos devolvió el "y vos?" contestamos "bien" y seguimos; si no, directo a la pregunta
            // (nadie contesta "que bueno" a un "bien" o a un "buenas tardes").
            var ack = askedBack ? "bien" : "";
            if (ob.Step == StepGreetedAsked)
            {
                // La 1ª pregunta ya salió con el saludo. Si solo contestó el "como estas?" se la recordamos
                // corta; si dijo algo más, eso es la respuesta y sigue el guion normal desde la 1ª pregunta.
                // Con el caso original: lo que queda se guarda como nombre del negocio.
                var answer = GreetAckRx.Replace(ReciprocalAnyCaseRx.Replace(CopyStyle.Clean(msg), " "), " ").Trim();
                ob.Step = 1;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                if (GreetWordsRx.Replace(answer.ToLowerInvariant(), " ").Trim().Length == 0)
                {
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(Join(Spin(ack, lead.Id, 31), "y " + LeadInRx.Replace(LastSegment(questions[0]), "")),
                        OffScript: false, Provisioned: false);
                }
                msg = answer;
                burst = answer;
            }
            else
            {
                ob.Step = 1;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(Join(Spin(ack, lead.Id, 31), questions[0]), OffScript: false, Provisioned: false);
            }
        }

        // Hasta qué paso se juntan datos: autoservicio tiene paso de mail (n+1); asistida termina en la última pregunta (n).
        var maxCollect = cfg.SelfServe ? n + 1 : n;

        // Off-script mientras junta datos → la IA responde, no avanza.
        //  - En las preguntas (1..n): keyword de precio/info → la IA contesta y el sistema RE-PREGUNTA.
        //  - En el paso del mail (n+1): si NO viene un mail y el lead pregunta/duda → la IA contesta
        //    ORGÁNICO y NO reenvía el pedido de mail (primero la duda; el mail se pide después, sin
        //    insistir). Si el mensaje trae un mail NO es off-script aunque matchee keywords (ej.
        //    "info@migym.com") → lo dejamos provisionar.
        var atEmailStep = ob.Step == n + 1;
        var inCollect = ob.Step >= 1 && ob.Step <= maxCollect;
        // En el paso del mail: si el mail está EN LA RÁFAGA (aunque no en el último mensaje),
        // NO es duda → provisionamos. Solo es duda si NO hay mail en toda la ráfaga y pregunta.
        // OJO: la duda se busca en TODA la ráfaga, no solo el último mensaje — el lead suele
        // preguntar en 2-3 mensajes y cerrar con un "es así" corto; mirando solo el último,
        // las preguntas se ignoraban y el bot re-pedía el mail (caso real 2026-07-07).
        var burstLower = burst.ToLowerInvariant();
        // En las preguntas alcanzaba con detectar precio/info, así que cualquier otra cosa
        // que dijera el lead (una objeción, una pregunta suya, "quién sos") se ignoraba y el
        // bot seguía con el script. Ahora también son off-script las dudas (incluye cualquier
        // signo de pregunta) y los temas ajenos: la IA contesta ESO y el guion queda esperando
        // con su pregunta pendiente, que se reenvía después.
        var isDoubt = atEmailStep
            ? (!EmailRx.IsMatch(burst) && (KeywordRx.IsMatch(burstLower) || DoubtRx.IsMatch(burst)))
            : (KeywordRx.IsMatch(burstLower) || DoubtRx.IsMatch(burst) || OffTopicRx.IsMatch(burstLower));
        var handoffMode = cfg.HandoffSellerId is not null;
        // Contestando la ÚLTIMA pregunta antes del pase ("tenes experiencia con alguna app de
        // turnos?"): "ya uso agendapro" o "no, nunca" ES la respuesta, no una objeción. Solo
        // cortamos antes del pitch si pregunta algo o pide precio/info.
        var answeringLast = handoffMode && ob.Step == Math.Clamp(cfg.HandoffAfterQuestions, 1, Math.Max(n, 1));
        if (answeringLast && inCollect && !atEmailStep && !msg.Contains('?') && !KeywordRx.IsMatch(burstLower))
            isDoubt = false;
        // Si la pregunta es justo qué usa hoy ("whatsapp, planilla, algun sistema?"), "otro sistema" o
        // "ya uso X" ES la respuesta, no una objeción (caso real de la batería: PlayCrew cortaba en la 2ª).
        var currentQuestion = inCollect && !atEmailStep && ob.Step >= 1 && ob.Step <= n ? questions[ob.Step - 1] : null;
        if (currentQuestion is not null && AsksToolRx.IsMatch(IntentText.Normalize(currentQuestion))
            && !msg.Contains('?') && !KeywordRx.IsMatch(burstLower))
            isDoubt = false;
        if (handoffMode && inCollect && !atEmailStep && !(answeringLast && !isDoubt))
        {
            // Pre-calificación: cualquier cosa que no sea responder la pregunta la contesta la persona.
            var lastQuestion = ob.Step >= 1 && ob.Step <= n ? questions[ob.Step - 1] : null;
            var (key, confident) = (await _intents.GetMatcherAsync(ct)).ClassifyWithConfidence(msg, lastQuestion);
            // "pago" suelto ("efectivo y mercado pago", "con tarjeta") en la pre-calificación es cómo
            // les cobra el negocio a SUS clientes, no que quiera pagarnos: solo es señal con intención.
            if (key == "pago" && !WantsToPayRx.IsMatch(IntentText.Normalize(msg))) key = "dato_calificacion";
            // Contestar la pregunta con su situación no es una objeción: "nada todavia, abro el mes que
            // viene" (en las charlas que vendieron, "aun no abrimos" compró) o "uso fitco" cuando le
            // preguntamos qué sistema usa. Sin signo de pregunta, eso es la respuesta.
            if (!msg.Contains('?'))
            {
                var nm = IntentText.Normalize(msg);
                if (key == "mas_adelante" && OpeningSoonRx.IsMatch(nm)) key = "dato_calificacion";
                if (key == "ya_tiene" && lastQuestion is not null && AsksToolRx.IsMatch(IntentText.Normalize(lastQuestion))) key = "dato_calificacion";
            }
            if (isDoubt || (confident && HandoffNowTypes.Contains(key)))
            {
                ob.Step = StepHumanHandoff;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(PresentAs(PriceReplyFor(cfg, ad, burst, lead.Id), cfg), OffScript: false, Provisioned: false,
                    Handoff: isDoubt ? "preguntó o se salió del guion" : $"señal: {key}");
            }
        }
        if (inCollect && isDoubt)
            return new OnboardingResult(null, OffScript: true, Provisioned: false,
                PendingQuestion: atEmailStep ? null : PendingQuestion(ob.Step, n, questions, emailPrompt));

        string reply;
        var withAudio = false;
        var provisioned = false;
        string? funnel = null; // terminó las preguntas de calificación en este turno → "qualified" (aviso a Meta)
        if (ob.Step == 0)
        {
            // Solo apps de una sola persona (las multi-persona ya pasaron por la selección).
            if (hasReengageIntro)
            {
                // Cumplir la promesa del opener como la conversación real que convirtió:
                // reacción + precios (+ video/imagen si hay) y RECIÉN después la 1ª pregunta.
                ob.Step = 1;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(intro, OffScript: false, Provisioned: false,
                    MediaAssetIds: cfg.ReengageMediaAssetIds.Count > 0 ? cfg.ReengageMediaAssetIds : null,
                    PostMediaText: questions[0],
                    MediaCaptions: cfg.ReengageMediaCaptions.Count > 0 ? cfg.ReengageMediaCaptions : null);
            }
            // El lead YA tiene conversación abierta (la cadencia lo contactó y él contestó):
            // blastear el intro completo acá re-saluda como si nada y PISA lo que acaba de
            // decir (caso real 2026-08-03: "ya contraté un servicio" → "buenas! soy Eric de
            // playcrew..." → "No gracias"). En cambio va off-script: la IA le contesta el
            // mensaje real y el guion queda con la 1ª pregunta pendiente — el mismo
            // mecanismo que las dudas durante el alta.
            if (!string.IsNullOrWhiteSpace(msg) && await _db.ConversationMessages.AnyAsync(
                    m => m.LeadId == lead.Id && m.Direction == MessageDirection.Outbound, ct))
            {
                ob.Step = 1;
                ob.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                return new OnboardingResult(null, OffScript: true, Provisioned: false,
                    PendingQuestion: questions[0]);
            }
            if (cfg.HandoffSellerId is not null && !reengage && !string.IsNullOrWhiteSpace(intro))
            {
                // Pre-calificación: primero el saludo solo, la 1ª pregunta va cuando conteste. Si el anuncio
                // ya dijo qué tiene, se lo reconocemos ("vi que tenes una barberia, buenisimo").
                reply = intro;
                // Con eso el saludo queda cerrado en "buenisimo" y la charla se trababa 4 min hasta la
                // 1ª pregunta: va todo junto y recién ahí se espera (pedido de Eric 2026-10-21).
                ob.Step = StepGreeted;
                // Si el producto no tiene frase de reconocimiento (greeting vacío) igual va saludo +
                // 1ª pregunta juntos: el greeting es opcional, no la condición para no trabar la charla.
                if (ad?.PrefillText is { } prefill
                    && MetaAdsSyncService.HasPhraseFromPrefill(prefill) is { } tiene)
                {
                    reply = Join(Join(intro, cfg.KnownBusinessGreeting.Replace("{tiene}", tiene)), questions[0]);
                    ob.Step = StepGreetedAsked;
                }
            }
            else
            {
                reply = Join(intro, questions[0]);
                ob.Step = 1;
            }
        }
        else if (ob.Step >= 1 && ob.Step <= n)
        {
            var k = ob.Step; // el lead respondió la pregunta questions[k-1]
            // En pre-calificación no se crea cuenta (no hay subdominio que cuidar) y la 1ª pregunta
            // puede pedir nombre + rubro juntos: re-preguntar "solo el nombre" ahí suena a bot.
            if (k == 1 && handoffMode && EmailRx.Match(msg) is { Success: true } em && ob.GymRetries < 1)
            {
                // Mandó el mail cuando le preguntamos el nombre: lo guardamos y le re-preguntamos el nombre
                // (un "bien, perfecto" a algo que no contesta la pregunta suena a bot).
                ob.Email ??= FixEmailTypos(em.Value.Trim().TrimEnd('.', ','));
                reply = "anotado el mail" + NL + LastSegment(questions[0]);
                ob.GymRetries++;
            }
            else if (k == 1 && !handoffMode && IsBusinessNameSuspicious(msg) && ob.GymRetries < 1)
            {
                // El nombre del negocio se convierte en el subdominio del tenant (la app lo
                // auto-deriva, no lo pide). Si el lead manda una frase/oración en vez del nombre,
                // el subdominio sale impresentable → re-preguntamos por el nombre solo.
                reply = "jaja perdón 🙏 decime solo el nombre del negocio";
                ob.GymRetries++;
            }
            else
            {
                if (k == 1)
                {
                    ob.GymName = Trunc(msg, 160);
                    // Solo propagar al lead un nombre PRESENTABLE: si tras el re-ask siguió
                    // mandando "hola"/frases, el nombre viejo del lead es mejor que la basura
                    // (el renderer usa lead.Name en los mensajes: "Hola hola!" es el caso real).
                    if (!string.IsNullOrWhiteSpace(ob.GymName) && !IsBusinessNameSuspicious(ob.GymName!))
                        lead.Name = ob.GymName!; // el negocio/persona es el lead
                }
                if (handoffMode && k >= Math.Clamp(cfg.HandoffAfterQuestions, 1, n))
                {
                    // Pre-calificación completa. Con agenda y sin pitch del anuncio: reacciona a lo que contó, le dice qué le
                    // resuelve y le pregunta si quiere verlo; los horarios van recién si dice que sí.
                    if (_calendarOn && PitchFor(cfg, ad) is null)
                    {
                        var pitch = string.IsNullOrWhiteSpace(cfg.DemoPitch) ? DefaultDemoPitch : cfg.DemoPitch;
                        lead.Status = LeadStatus.Interested;
                        ob.Step = StepAwaitDemoOk;
                        ob.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        return new OnboardingResult(PresentAs(ReactTo(msg, lead.Id) + "[NUEVO_MENSAJE]" + Spin(pitch, lead.Id, 96), cfg),
                            OffScript: false, Provisioned: false, FunnelStage: MetaFunnel.Qualified);
                    }
                    // Con pitch del anuncio (o sin agenda): el bot cierra su parte (con el pitch del ángulo del anuncio, si hay)
                    // y sigue la persona en la misma línea.
                    var anglePitch = PitchFor(cfg, ad);
                    reply = Spin(anglePitch?.Text ?? cfg.HandoffMessage ?? string.Empty, lead.Id, k);
                    lead.Status = LeadStatus.Interested;
                    if (anglePitch is not null && DemoStepEnabled(cfg))
                    {
                        // Pitch con el tono de la persona + "te interesa ver una demo?"; el sí lleva al link y al cierre.
                        ob.Step = AfterDemoStep(cfg);
                        ob.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        return new OnboardingResult(PresentAs(Join(reply, DemoTail(cfg, lead.Id)), cfg),
                            OffScript: false, Provisioned: false,
                            MediaAssetIds: anglePitch.MediaAssetIds is { Count: > 0 } dm ? dm : null,
                            FunnelStage: MetaFunnel.Qualified);
                    }
                    if (!string.IsNullOrWhiteSpace(cfg.PricesMessage) && !string.IsNullOrWhiteSpace(reply))
                    {
                        // El pitch cierra con "queres que te pase los precios?": esperamos el sí.
                        ob.Step = StepAwaitPricesOk;
                        ob.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        return new OnboardingResult(PresentAs(reply, cfg), OffScript: false, Provisioned: false,
                            MediaAssetIds: anglePitch?.MediaAssetIds is { Count: > 0 } pm ? pm : null,
                            FunnelStage: MetaFunnel.Qualified);
                    }
                    if (string.IsNullOrWhiteSpace(cfg.PricesMessage) && !string.IsNullOrWhiteSpace(cfg.StartQuestion)
                        && !string.IsNullOrWhiteSpace(reply))
                    {
                        // Sin paso de precios: el pitch cierra dando la compra por hecha ("pudiste ver los precios?
                        // para cuando queres empezar?") y con esa respuesta pasa a la persona, que da el precio.
                        ob.Step = StepAwaitStart;
                        ob.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        return new OnboardingResult(PresentAs(Join(reply, Spin(cfg.StartQuestion, lead.Id, 98)), cfg),
                            OffScript: false, Provisioned: false,
                            MediaAssetIds: anglePitch?.MediaAssetIds is { Count: > 0 } sm ? sm : null,
                            FunnelStage: MetaFunnel.Qualified);
                    }
                    ob.Step = StepHumanHandoff;
                    ob.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    return new OnboardingResult(string.IsNullOrWhiteSpace(reply) ? null : PresentAs(reply, cfg),
                        OffScript: false, Provisioned: false, Handoff: $"respondió {k} preguntas",
                        MediaAssetIds: anglePitch?.MediaAssetIds is { Count: > 0 } media ? media : null,
                        FunnelStage: MetaFunnel.Qualified);
                }
                if (k < n) { reply = questions[k]; ob.Step = k + 1; }
                else if (cfg.SelfServe) // última pregunta → audio del pitch (si hay) + pide mail
                {
                    reply = emailPrompt; ob.Step = n + 1; withAudio = cfg.UsePitchAudio;
                    funnel = MetaFunnel.Qualified;
                }
                else
                {
                    // venta asistida: audio del pitch (si hay) o cierre por texto, y handoff a demo.
                    reply = cfg.ClosingMessage;
                    lead.Status = LeadStatus.Interested;
                    ob.Step = n + 2; // terminado; el vendedor coordina la demo
                    withAudio = cfg.UsePitchAudio;
                    funnel = MetaFunnel.Qualified;
                }
            }
        }
        else if (ob.Step == n + 1)
        {
            // El mail puede estar en cualquier mensaje de la ráfaga, no solo el último.
            var email = EmailRx.Match(burst);
            if (!email.Success)
            {
                // Las dudas ya se resolvieron arriba (off-script). Acá el lead no mandó mail ni
                // pregunta → recordatorio SUAVE, sin insistir ni sonar a bot. El mail sale cuando quiera.
                reply = "cuando quieras me pasás tu mail y te dejo la cuenta lista al toque 🙌";
            }
            else
            {
                ob.Email = FixEmailTypos(email.Value.Trim());
                var url = DryRunProvision ? "https://simulado.invalid/acceso" : await _provision.RegisterAsync(provisionUrl, provisionNameField,
                    PresentableBusinessName(ob.GymName, lead.Name), ob.Email, ob.ContactName, cfg.ProductKey, ct, provisionExtra, lead);
                if (string.IsNullOrWhiteSpace(url))
                {
                    reply = "Uy, no pude crear la cuenta con ese mail. ¿Me lo confirmás escribiéndolo de nuevo?";
                }
                else
                {
                    ob.AccessUrl = url;
                    ob.ProvisionedAt = DateTimeOffset.UtcNow;
                    ob.Step = n + 2;
                    provisioned = true;
                    lead.Status = LeadStatus.Closed; // cuenta creada = venta cerrada
                    lead.ClosedAt ??= DateTimeOffset.UtcNow;
                    // El link viaja SOLO por mail: WhatsApp está restringido para links (ban
                    // 2026-07-28). Si el mail no sale, el link NUNCA cae al chat — se avisa al
                    // maestro para reenviarlo a mano (queda guardado en ob.AccessUrl).
                    var appName = lead.Product?.DisplayName ?? cfg.ProductKey;
                    var mailed = DryRunProvision || await SendAccessEmailAsync(ob.Email!, appName, url, ct);
                    if (!mailed)
                    {
                        _log.LogError("Mail de acceso a {Email} falló (lead {Lead}, {Product}) — avisando al maestro", ob.Email, lead.Id, cfg.ProductKey);
                        await _alerter.AlertAsync(
                            $"fallo el mail con el acceso de {appName} para {ob.Email} (lead: {lead.Name}). reenvialo a mano: {url}", ct);
                    }
                    reply = (successMessage ?? string.Empty).Replace("{accessUrl}",
                        mailed ? "te acabo de mandar el link de acceso por mail (mirá también promociones/spam)"
                               : "en un ratito te llega el link de acceso por mail");
                    // {contacto} = " Rodri" (primer nombre presentable del CONTACTO — lead.Name ya
                    // es el negocio a esta altura) o vacío. "avisame{contacto} cuando estes adentro".
                    var contacto = MessageRenderer.FirstName(ob.ContactName);
                    reply = reply.Replace("{contacto}", contacto.Length > 0 ? " " + contacto : "");
                    _log.LogInformation("Onboarding {Product} provisionado: lead={Lead} persona={Persona}", cfg.ProductKey, lead.Id, ob.PersonaKey ?? "-");
                }
            }
        }
        else
        {
            return new OnboardingResult(null, OffScript: true, Provisioned: false); // ya terminó → IA libre
        }

        ob.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return new OnboardingResult(PresentAs(reply, cfg), OffScript: false, Provisioned: provisioned, WithPitchAudio: withAudio,
            FunnelStage: funnel);
    }

    /// <summary>
    /// SOPORTE REAL: regenera el acceso del lead contra la app (bot-register es idempotente:
    /// para cuentas existentes devuelve un link fresco de auto-login). Actualiza AccessUrl.
    /// Devuelve null si no hay config/email o si la app falló — el caller decide el fallback.
    /// Caso real que motiva esto: lead con cuenta creada pero link roto/viejo al que el bot
    /// le "inventaba" instrucciones en vez de darle un acceso que funcione.
    /// </summary>
    public async Task<string?> RegenerateAccessAsync(Lead lead, LeadOnboarding ob, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ob.Email)) return null;
        var cfg = await _db.OnboardingConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProductKey == lead.ProductKey, ct);
        if (cfg is null) return null;
        OnboardingPersona? persona = null;
        if (!string.IsNullOrWhiteSpace(ob.PersonaKey))
            persona = await _db.Set<OnboardingPersona>().AsNoTracking()
                .FirstOrDefaultAsync(p => p.ProductKey == lead.ProductKey && p.Key == ob.PersonaKey, ct);
        var provisionUrl = persona is null ? cfg.ProvisionUrl : persona.ProvisionUrl;
        var nameField = persona is null ? cfg.ProvisionNameField : persona.ProvisionNameField;
        var url = await _provision.RegisterAsync(provisionUrl, nameField,
            PresentableBusinessName(ob.GymName, lead.Name), ob.Email!, ob.ContactName, cfg.ProductKey, ct, persona?.ProvisionExtra, lead);
        if (string.IsNullOrWhiteSpace(url)) return null;
        ob.AccessUrl = url;
        ob.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Soporte: acceso regenerado para lead {Lead} ({Product})", lead.Id, cfg.ProductKey);
        return url;
    }

    private static string Join(string a, string b) =>
        string.IsNullOrWhiteSpace(a) ? b : (string.IsNullOrWhiteSpace(b) ? a : a + NL + b);

    // Rubros que son SIEMPRE clases con turno: a estos no se les pregunta "clases o pase libre".
    private static readonly Regex ClassOnlyRubroRx = new(
        @"pilates|reformer|yoga|danza|baile|barre|zumba|spinning|indoor cycling|stretching|aerobic",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ClassOrPassQuestionRx = new(@"clases grupales.*pase libre|pase libre.*clases", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const string ClassOnlyQuestion =
        "bien, perfecto[NUEVO_MENSAJE]y contame, mas o menos cuantos alumnos tenes por semana? (asi te muestro justo lo que te va a servir)";

    /// <summary>
    /// Si el negocio es de un rubro de clases (pilates, yoga, danza…), la pregunta "clases grupales con turnos o
    /// pase libre con cuotas" se reemplaza por una que sí califica (cuántos alumnos). Pedido de Eric 2026-10-13.
    /// </summary>
    public static List<string> AdaptQuestionsToRubro(List<string> questions, string? rubroText)
    {
        if (string.IsNullOrWhiteSpace(rubroText) || !ClassOnlyRubroRx.IsMatch(rubroText)) return questions;
        if (!questions.Any(q => ClassOrPassQuestionRx.IsMatch(q))) return questions;
        return questions.Select(q => ClassOrPassQuestionRx.IsMatch(q) ? ClassOnlyQuestion : q).ToList();
    }

    /// <summary>La pregunta pendiente a reenviar tras un off-script — solo la pregunta, sin el ack previo.</summary>
    private static string? PendingQuestion(int step, int n, List<string> questions, string emailPrompt)
    {
        var raw = step <= n ? questions[step - 1] : (step == n + 1 ? emailPrompt : null);
        return raw is null ? null : LastSegment(raw);
    }

    /// <summary>Detecta la persona elegida por el lead: por número ("1"/"2"), o por keywords de cada persona.</summary>
    private static OnboardingPersona? DetectPersona(List<OnboardingPersona> personas, string lower)
    {
        var t = lower.Trim();
        for (int i = 0; i < personas.Count; i++)
        {
            var num = (i + 1).ToString();
            if (t == num || t.StartsWith(num + ")") || t.StartsWith(num + ".") || t.StartsWith(num + " ") || t.StartsWith(num + "-"))
                return personas[i];
        }
        foreach (var p in personas)
            foreach (var kw in p.Keywords)
                if (!string.IsNullOrWhiteSpace(kw) && t.Contains(kw.Trim().ToLowerInvariant()))
                    return p;
        return null;
    }

    private static string LastSegment(string s)
    {
        var idx = s.LastIndexOf(NL, StringComparison.Ordinal);
        return idx >= 0 ? s[(idx + NL.Length)..] : s;
    }

    private static string? Trunc(string s, int n) => string.IsNullOrEmpty(s) ? s : (s.Length > n ? s[..n] : s);

    /// <summary>
    /// Nombre de negocio PRESENTABLE para crear la cuenta: en las apps es el nombre del tenant
    /// Y la base del subdominio. Si el lead tipeó un saludo/frase ("hola" es el caso real),
    /// caemos al nombre del lead si sirve; último recurso, un neutro que las apps renombran
    /// en su onboarding. Nunca un tenant/subdominio "hola".
    /// </summary>
    private static string PresentableBusinessName(string? gymName, string? leadName)
    {
        if (!string.IsNullOrWhiteSpace(gymName) && !IsBusinessNameSuspicious(gymName!)) return gymName!.Trim();
        if (!string.IsNullOrWhiteSpace(leadName) && !IsBusinessNameSuspicious(leadName!)) return leadName!.Trim();
        return "Mi negocio";
    }

    /// <summary>Heurística (sin IA) para detectar nombres de negocio "truchos" — réplica del nodo de n8n.</summary>
    private static bool IsBusinessNameSuspicious(string raw)
    {
        var t = (raw ?? string.Empty).Trim();
        var low = t.ToLowerInvariant();
        if (t.Length < 2) return true;
        if (!Regex.IsMatch(low, "[a-záéíóúñ0-9]", RegexOptions.IgnoreCase)) return true;
        if (Regex.IsMatch(t, @"^[\d\s.,-]+$")) return true;
        if (t.Contains('@')) return true; // mandó el mail en vez del nombre
        if (low.EndsWith("?")) return true;
        string[] saludos = { "hola", "buenas", "buen dia", "buenos dias", "buenas tardes", "buenas noches", "que tal", "hey", "holis", "ola" };
        if (saludos.Contains(low)) return true;
        string[] basura = { "no se", "no sé", "no tengo", "ninguno", "ninguna", "nada", "no quiero", "por que", "por qué",
            "para que", "para qué", "xq", "jaja", "jeje", "jajaja", "asd", "asdasd", "aaa", "xd", "xddd", "???", "cualquiera", "y vos", "y tu" };
        foreach (var b in basura)
        {
            if (low == b) return true;
            if (Regex.IsMatch(low, "(^|\\s)" + Regex.Escape(b) + "($|\\s)")) return true;
        }
        // Respuesta que es una FRASE/oración en vez de un nombre (ej. "te comento estoy por
        // abrir el lugar de estética y engrese en el links…"). Los nombres reales son cortos
        // (1-5 palabras); si el lead se pone a CONTAR en vez de NOMBRAR, el nombre se guarda
        // sucio y el subdominio del tenant sale impresentable. Re-preguntamos por el nombre solo.
        var words = low.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (words > 8 || t.Length > 60) return true;
        // Marcadores de que están describiendo/contando (no nombrando). Solo si ya es más largo
        // que un nombre corto, para no falsear con un nombre real que use una de estas palabras.
        if (words >= 4 && Regex.IsMatch(low,
            @"\b(estoy|quiero|quer[ií]a|tengo|necesito|me\s+gustar[ií]a|todav[ií]a|reci[eé]n|voy\s+a|estamos|te\s+comento|a[uú]n\s+no|no\s+tengo|abrir\s+(el|un|una)|estoy\s+por|por\s+abrir|pensando\s+en)\b"))
            return true;
        return false;
    }
}
