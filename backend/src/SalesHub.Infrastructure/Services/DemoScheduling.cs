using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Reglas del agendado de demo por WhatsApp (sin IA, sobre Google Calendar): qué horarios ofrecer (hasta 2, hoy o mañana), cómo decirlos y cómo
/// entender cuál eligió el lead. Si la respuesta no es clara, no se adivina: pasa a la persona.
/// </summary>
public static class DemoScheduling
{
    private static readonly TimeZoneInfo Ar = LeadEntryService.ArTz;
    private static readonly string[] Days = { "domingo", "lunes", "martes", "miercoles", "jueves", "viernes", "sabado" };

    /// <summary>
    /// Ventana en la que se ofrecen demos: desde ahora hasta el fin del último día (hora AR). El bot usa
    /// hoy y mañana (<paramref name="days"/> = 2); la agenda de la web mira una semana.
    /// </summary>
    public static (DateTimeOffset From, DateTimeOffset To) Window(DateTimeOffset now, int days = 2)
    {
        var end = Local(now).Date.AddDays(Math.Max(days, 1));
        return (now, AtAr(end, 0));
    }

    private static DateTimeOffset AtAr(DateTime localDate, int minutesOfDay)
    {
        var local = DateTime.SpecifyKind(localDate.Date.AddMinutes(minutesOfDay), DateTimeKind.Unspecified);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, Ar), TimeSpan.Zero);
    }

    /// <summary>
    /// Todos los horarios de un día según la config (vacío si no es día hábil), sin mirar ocupados ni la
    /// hora actual. Es la grilla completa: la usa la agenda de la web para decidir qué horarios no ofrece.
    /// </summary>
    public static List<DateTimeOffset> DaySlots(DateTime localDay, Core.Domain.Entities.GoogleCalendarSettings cfg)
    {
        var days = cfg.Days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => int.TryParse(d, out var x) ? x : -1).ToHashSet();
        var result = new List<DateTimeOffset>();
        if (!days.Contains((int)localDay.DayOfWeek)) return result;
        var len = Math.Max(cfg.SlotMinutes, 10);
        for (var m = cfg.StartHour * 60; m + len <= cfg.EndHour * 60; m += len) result.Add(AtAr(localDay, m));
        return result;
    }

    /// <summary>
    /// Si ahora es día hábil y está dentro de la franja de la config (hora AR): hay alguien para llamar
    /// ya a quien lo pide desde la web ("Quiero hablar ahora" de /agendar-demo).
    /// </summary>
    public static bool IsOpen(DateTimeOffset now, Core.Domain.Entities.GoogleCalendarSettings cfg)
    {
        var local = Local(now);
        if (DaySlots(local.Date, cfg).Count == 0) return false;
        return local.Hour >= cfg.StartHour && local.Hour < cfg.EndHour;
    }

    /// <summary>
    /// Fuera de horario, cuándo se llama a quien lo pide desde la web: "hoy desde las 10", "mañana a
    /// primera hora", "el lunes a primera hora". Lo que promete la web; no se usa con la atención abierta.
    /// </summary>
    public static string NextOpenLabel(DateTimeOffset now, Core.Domain.Entities.GoogleCalendarSettings cfg)
    {
        var local = Local(now);
        for (var i = 0; i < 8; i++)
        {
            var day = local.Date.AddDays(i);
            if (DaySlots(day, cfg).Count == 0) continue;
            if (i == 0)
            {
                if (local.Hour < cfg.StartHour) return $"hoy desde las {cfg.StartHour}";
                continue; // hoy ya cerró
            }
            return i == 1 ? "mañana a primera hora" : $"el {DaysWritten[(int)day.DayOfWeek]} a primera hora";
        }
        return "apenas abramos";
    }

    /// <summary>
    /// Horarios posibles de hoy y los días siguientes (por defecto hoy y mañana; días hábiles, franja y
    /// duración de la config) que no pisan ningún ocupado del calendario y arrancan con el margen mínimo
    /// desde ahora.
    /// </summary>
    public static List<DateTimeOffset> FreeSlots(IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> busy,
        DateTimeOffset now, Core.Domain.Entities.GoogleCalendarSettings cfg, int dayCount = 2)
    {
        var days = cfg.Days.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => int.TryParse(d, out var x) ? x : -1).ToHashSet();
        var len = Math.Max(cfg.SlotMinutes, 10);
        var earliest = now.AddMinutes(cfg.MinNoticeMinutes);
        var result = new List<DateTimeOffset>();
        var today = Local(now).Date;
        foreach (var day in Enumerable.Range(0, Math.Max(dayCount, 1)).Select(i => today.AddDays(i)))
        {
            if (!days.Contains((int)day.DayOfWeek)) continue;
            for (var m = cfg.StartHour * 60; m + len <= cfg.EndHour * 60; m += len)
            {
                var start = AtAr(day, m);
                var end = start.AddMinutes(len);
                if (start < earliest) continue;
                if (busy.Any(b => b.Start < end && b.End > start)) continue;
                result.Add(start);
            }
        }
        return result;
    }

    /// <summary>
    /// Hasta 2 horarios, solo de hoy o mañana: el primero libre, y el otro mañana si el primero es hoy
    /// (así el que no puede hoy tiene opción); si no, más tarde el mismo día, separados para que sea
    /// una opción real (mañana / tarde).
    /// </summary>
    public static List<DateTimeOffset> PickTwo(IReadOnlyList<DateTimeOffset> free, DateTimeOffset now)
    {
        var ok = free.Where(t => t > now).OrderBy(t => t).ToList();
        if (ok.Count == 0) return new();
        var today = Local(now).Date;
        ok = ok.Where(t => Local(t).Date <= today.AddDays(1)).ToList();
        if (ok.Count == 0) return new();
        var first = ok[0];
        var firstDay = Local(first).Date;
        var second = firstDay == today ? ok.FirstOrDefault(t => Local(t).Date > today) : default;
        if (second == default) second = ok.FirstOrDefault(t => Local(t).Date == firstDay && t >= first.AddHours(3));
        if (second == default) second = ok.FirstOrDefault(t => t >= first.AddHours(1));
        if (second == default) second = ok.FirstOrDefault(t => t > first);
        return second == default ? new() { first } : new() { first, second };
    }

    /// <summary>Nombre comercial de la app para el título del evento.</summary>
    /// <summary>
    /// EFCloud como agencia (software a medida). Su línea de WhatsApp es la de GymHero y su bot vende la
    /// web de USD 300: a quien agenda una llamada por un proyecto no se le escribe nada automático. Le
    /// llega la invitación de Google Calendar y el aviso a Eric.
    /// </summary>
    public const string Agency = "efcloud";

    public static string AppName(string productKey) => productKey switch
    {
        Agency => "EFCloud",
        "gymhero" => "GymHero",
        "turnospro" => "TurnosPro",
        "playcrew" => "PlayCrew",
        "construction" => "ArchiCloud",
        "bunker" => "Bunker",
        "unistock" => "DashFlow",
        _ => productKey,
    };

    public static DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, Ar);

    /// <summary>"el jueves 2 a las 10:30" (sin tildes). "mañana"/"hoy" cuando corresponde.</summary>
    public static string Say(DateTimeOffset t, DateTimeOffset now)
    {
        var l = Local(t); var n = Local(now);
        var day = l.Date == n.Date ? "hoy" : l.Date == n.Date.AddDays(1) ? "mañana" : $"el {Days[(int)l.DayOfWeek]} {l.Day}";
        return $"{day} a las {SayHour(t)}";
    }

    private static readonly string[] DaysWritten = { "domingo", "lunes", "martes", "miércoles", "jueves", "viernes", "sábado" };

    /// <summary>"jueves 27" (hora AR, con tildes): el día como se muestra en la agenda de la web.</summary>
    public static string DayLabel(DateTimeOffset t)
    {
        var l = Local(t);
        return $"{DaysWritten[(int)l.DayOfWeek]} {l.Day}";
    }

    /// <summary>
    /// "el jueves 27 a las 10:30": siempre con el día, nunca "hoy" ni "mañana". Para textos que se leen
    /// más tarde (la confirmación por WhatsApp puede salir horas después de agendar).
    /// </summary>
    public static string SayAbsolute(DateTimeOffset t) => $"el {DayLabel(t)} a las {SayHour(t)}";

    /// <summary>"10" o "10:30" (hora AR).</summary>
    public static string SayHour(DateTimeOffset t)
    {
        var l = Local(t);
        return l.Minute == 0 ? $"{l.Hour}" : $"{l.Hour}:{l.Minute:00}";
    }

    private static string Plain(string? s)
    {
        var t = (s ?? "").ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in t) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static readonly Regex First = new(@"\b(1|uno|la primera|el primero|primero|primera|la 1|el 1|opcion 1)\b", RegexOptions.Compiled);
    private static readonly Regex Second = new(@"\b(2|dos|la segunda|el segundo|segundo|segunda|la 2|el 2|opcion 2|la otra|el otro)\b", RegexOptions.Compiled);
    private static readonly Regex Hour = new(@"\b(\d{1,2})(?:[:.](\d{2}))?\s*(?:hs|h|am|pm)?\b", RegexOptions.Compiled);
    // Un "no" que no sea "no hay problema": con eso en la respuesta no se agenda nada.
    private const string No = @"\bno\b(?! (?:hay|tengo|es|hace) (?:ningun )?(?:problema|drama|inconveniente|falta))";
    private static readonly Regex CantOrOther = new(
        No + @"|\bnop\b|tampoco|ningun|imposible|complic|dificil|ocupad|trabaj|labur|viaj|otro (dia|horario|momento)|otra (hora|fecha)|mas tarde|mas temprano|mas adelante|despues|\?",
        RegexOptions.Compiled);
    // El lead propone otro momento (un día que no ofrecimos, una hora): lo coordina la persona.
    private static readonly Regex OtherWhen = new(@"\d|\b(lunes|martes|miercoles|jueves|viernes|sabado|domingo|pasado|semana|finde)\b", RegexOptions.Compiled);

    private const string DayWords = "hoy|manana|lunes|martes|miercoles|jueves|viernes|sabado|domingo";
    private const string Negation = "(?:" + No + @"|\btampoco\b|\bimposible\b|\bcomplic\w*|\bdificil\b|\bocupad\w*|\btrabaj\w*|\blabur\w*|\bviaj\w*)";
    // Palabras entre el día y la negación ("hoy a las 15 no", "no voy a poder el dia de hoy"), sin saltar a otro día ni a un "si".
    private const string Filler = @"(?:(?!(?:" + DayWords + @"|si|pero|mejor|prefiero)\b)\w+ ){0,6}?";

    /// <summary>
    /// Por cada día nombrable, las dos formas de decir que ese día NO: "hoy no podre" (After) y
    /// "no puedo hoy", "no puedo hoy a las 15" (Before). "mañana" es el día salvo cuando es la franja
    /// ("a la mañana", "de mañana").
    /// </summary>
    private static readonly (string Day, Regex After, Regex Before)[] DayRejections = DayWords.Split('|').Select(d =>
    {
        var day = d == "manana" ? @"(?<!\b(?:la|esta|de) )\bmanana\b" : $@"\b{d}\b";
        return (d, new Regex($"{day} {Filler}{Negation}", RegexOptions.Compiled),
                   new Regex($@"{Negation} {Filler}{day}(?: a las? \d{{1,2}}(?:[:.]\d{{2}})?(?: ?hs)?\b)?", RegexOptions.Compiled));
    }).ToArray();

    /// <summary>
    /// Qué contestó a los horarios: <see cref="Pick"/> = el que eligió; <see cref="Alternative"/> = dijo que
    /// un día no puede y queda un solo horario de otro día (se le pregunta por ese, no se agenda solo).
    /// Los dos null = no queda claro, pasa a la persona.
    /// </summary>
    public readonly record struct SlotReply(int? Pick, int? Alternative);

    /// <summary>
    /// Índice del horario elegido (0 o 1), o null si no queda claro (entonces pasa a la persona).
    /// Entiende "la primera", "el jueves", "10:30", "a las 11", "mañana".
    /// </summary>
    public static int? ParseChoice(string? text, IReadOnlyList<DateTimeOffset> offered, DateTimeOffset now) =>
        ParseReply(text, offered, now).Pick;

    /// <summary>
    /// Lee la respuesta a los horarios ofrecidos. Nombrar un día no alcanza para agendarlo: "hoy no podre"
    /// nombra hoy para decir que NO. Los días negados se descartan y el resto se lee sin ellos
    /// ("hoy no puedo, mañana si" = mañana).
    /// </summary>
    public static SlotReply ParseReply(string? text, IReadOnlyList<DateTimeOffset> offered, DateTimeOffset now)
    {
        if (offered.Count == 0) return default;
        var t = Plain(text);
        if (t.Length == 0) return default;

        // Días que dijo que no puede. Primero "hoy no ..." en todos los días y después "no ... hoy" sobre lo
        // que queda, así en "hoy no puedo mañana si" el "no" es de hoy y no de mañana.
        var rejected = new HashSet<int>();
        foreach (var after in new[] { true, false })
            foreach (var (day, afterRx, beforeRx) in DayRejections)
            {
                var rx = after ? afterRx : beforeRx;
                if (!rx.IsMatch(t)) continue;
                t = rx.Replace(t, " ");
                for (var i = 0; i < offered.Count; i++)
                    if (IsDay(offered[i], day, now)) rejected.Add(i);
            }
        t = Regex.Replace(t, @"\s+", " ").Trim();
        if (CantOrOther.IsMatch(t)) return default;

        var hits = new HashSet<int>();
        if (First.IsMatch(t) && !Hour.Matches(t).Any(m => int.Parse(m.Groups[1].Value) > 2)) hits.Add(0);
        if (Second.IsMatch(t) && offered.Count > 1 && !Hour.Matches(t).Any(m => int.Parse(m.Groups[1].Value) > 2)) hits.Add(1);

        for (var i = 0; i < offered.Count; i++)
        {
            var l = Local(offered[i]); var n = Local(now);
            var dayName = Days[(int)l.DayOfWeek];
            if (Regex.IsMatch(t, $@"\b{dayName}\b")) hits.Add(i);
            if (l.Date == n.Date.AddDays(1) && Regex.IsMatch(t, @"\bmanana\b")) hits.Add(i);
            if (l.Date == n.Date && Regex.IsMatch(t, @"\bhoy\b")) hits.Add(i);
            foreach (Match m in Hour.Matches(t))
            {
                var h = int.Parse(m.Groups[1].Value);
                var min = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 0;
                if (h < 7 && h + 12 == l.Hour) h += 12; // "a las 4" = 16 h
                if (h == l.Hour && min == l.Minute) hits.Add(i);
            }
        }
        // "si"/"dale" sueltos: solo si se ofreció un único horario.
        if (hits.Count == 0 && offered.Count == 1
            && Regex.IsMatch(t, @"^(hola )?(si+|sisi|dale+|ok|oka|okey|perfecto|genial|joya|de una|va|bueno|buenisimo|listo|claro|obvio|me sirve|me queda bien|esta bien)\b")) hits.Add(0);

        hits.ExceptWith(rejected); // un horario del día que dijo que no puede no se agenda nunca
        if (hits.Count == 1) return new SlotReply(hits.First(), null);
        if (hits.Count > 1 || rejected.Count == 0) return default;

        // Dijo que un día no y no eligió otro: si queda un solo horario y no propuso otro momento, se le ofrece ese.
        var left = Enumerable.Range(0, offered.Count).Where(i => !rejected.Contains(i)).ToList();
        return left.Count == 1 && !OtherWhen.IsMatch(t) ? new SlotReply(null, left[0]) : default;
    }

    private static bool IsDay(DateTimeOffset slot, string day, DateTimeOffset now)
    {
        var l = Local(slot).Date; var n = Local(now).Date;
        return day switch
        {
            "hoy" => l == n,
            "manana" => l == n.AddDays(1),
            _ => Days[(int)l.DayOfWeek] == day,
        };
    }
}
