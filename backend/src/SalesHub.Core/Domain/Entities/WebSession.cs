namespace SalesHub.Core.Domain.Entities;

/// <summary>
/// Una visita a una web propia (hoy efcloud.tech), grabada por <c>js/visitas.js</c> del sitio. Se guardan
/// todas y no se borran solas. La grabación está en <see cref="WebSessionChunk"/> y los pasos que dio en
/// <see cref="WebSessionMark"/>. Una visita puede pasar por varias páginas y se corta a los 30 minutos sin actividad.
/// </summary>
public class WebSession
{
    /// <summary>Lo genera el navegador del visitante.</summary>
    public Guid Id { get; set; }

    public string Site { get; set; } = string.Empty;
    /// <summary>El mismo navegador en distintas visitas (localStorage).</summary>
    public Guid VisitorId { get; set; }
    /// <summary>Qué número de visita es para ese navegador (1 = primera vez).</summary>
    public int VisitNumber { get; set; } = 1;

    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastAt { get; set; } = DateTimeOffset.UtcNow;

    public string EntryPath { get; set; } = "/";
    public string LastPath { get; set; } = "/";
    public List<string> Paths { get; set; } = new();

    // De dónde vino.
    public string? Referrer { get; set; }
    public string? Source { get; set; }
    public string? Medium { get; set; }
    /// <summary>Id o nombre de la campaña, como llegó en el link.</summary>
    public string? Campaign { get; set; }
    public string? AdId { get; set; }
    /// <summary>Id del clic del anuncio (gclid, gbraid, wbraid o fbclid): permite avisarle a Google qué clic terminó en cliente.</summary>
    public string? ClickId { get; set; }
    public string? ClickIdType { get; set; }

    /// <summary>celular, tablet o computadora.</summary>
    public string Device { get; set; } = "computadora";
    public int ViewportW { get; set; }
    public int ViewportH { get; set; }
    public string? UserAgent { get; set; }
    public string? Language { get; set; }
    public string? TimeZone { get; set; }
    public bool IsBot { get; set; }

    /// <summary>Tiempo con la pestaña a la vista.</summary>
    public long VisibleMs { get; set; }
    /// <summary>Hasta dónde bajó, en % del largo de la página (el máximo entre las páginas que vio).</summary>
    public int MaxScroll { get; set; }
    public int Clicks { get; set; }
    /// <summary>El paso más lejano del formulario, ver <see cref="WebSessionSteps"/>.</summary>
    public int Step { get; set; }
    /// <summary>Último campo del formulario que tocó.</summary>
    public string? LastField { get; set; }
    /// <summary>Campos que dejó completos.</summary>
    public List<string> FilledFields { get; set; } = new();
    public int FormErrors { get; set; }

    /// <summary>El lead que quedó de esta visita, si mandó el formulario.</summary>
    public Guid? LeadId { get; set; }
    public Lead? Lead { get; set; }

    /// <summary>Lo que ocupa la grabación, comprimida.</summary>
    public long Bytes { get; set; }
    public int ChunkCount { get; set; }
}

/// <summary>Pasos del formulario de /agendar, en orden.</summary>
public static class WebSessionSteps
{
    public const int Entered = 0, TouchedForm = 1, SawSlots = 2, PickedSlot = 3, Done = 4;

    public static int Of(string mark) => mark switch
    {
        "formulario" or "campo" => TouchedForm,
        "horarios" or "sin_horarios" => SawSlots,
        "hora" => PickedSlot,
        "agendo" or "pidio_contacto" => Done,
        _ => Entered,
    };
}

/// <summary>Pedazo de la grabación (eventos de rrweb en JSON, comprimidos con gzip).</summary>
public class WebSessionChunk
{
    public long Id { get; set; }
    public Guid SessionId { get; set; }
    /// <summary>Carga de página que lo mandó: cada una numera sus pedazos desde 0.</summary>
    public Guid LoadId { get; set; }
    public int Seq { get; set; }
    /// <summary>Hora del primer evento según el navegador (ms desde 1970): ordena la grabación.</summary>
    public long StartMs { get; set; }
    public int EventCount { get; set; }
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

/// <summary>Algo que hizo el visitante: entró a una página, hizo clic, completó un campo, vio los horarios.</summary>
public class WebSessionMark
{
    public long Id { get; set; }
    public Guid SessionId { get; set; }
    public DateTimeOffset At { get; set; }
    public string Path { get; set; } = "/";
    public string Name { get; set; } = string.Empty;
    /// <summary>Detalle en JSON (posición del clic, nombre del campo, texto del error).</summary>
    public string? Detail { get; set; }
}
