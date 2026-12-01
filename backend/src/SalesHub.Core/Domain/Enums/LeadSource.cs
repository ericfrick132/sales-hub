namespace SalesHub.Core.Domain.Enums;

public enum LeadSource
{
    GooglePlaces = 0,
    ApifyGoogleMaps = 1,
    ApifyMetaAdsLibrary = 2,
    ApifyInstagram = 3,
    ApifyFacebookPages = 4,
    Manual = 99,
    ManualMaps = 100,
    ManualInstagram = 101,
    ManualWhatsApp = 102,
    ManualWeb = 103,
    // Contacto que ya estaba en el WhatsApp de un teléfono nuestro: lo cargó la importación
    // del historial al escanear el QR (gente que nos escribió o a la que le escribimos hace
    // tiempo). Se laburan LLAMÁNDOLOS desde el CRM, no mandándoles WhatsApp: por eso queda
    // DEBAJO de 400 (el piso de los "calientes", que se saltean el techo de tráfico frío) y
    // OutboxEnqueueHelper no les encola cadencia — son miles de contactos viejos y blastearlos
    // es el camino más corto a un ban (ban del 30/07/2026).
    Remarketing = 104,
    // Negocio de un listado de la competencia (audience_leads) que en la llamada en frío de la tab
    // "Competencia" del CRM mostró interés o agendó demo. Igual que Remarketing se labura a mano:
    // sin cadencia, sin bot y sin DM automático de Instagram. NO pasa por el envío de Remarketing.
    Competencia = 105,
    // Seguidor de una cuenta propia de Instagram al que el celular le mandó el DM de seguidores
    // (IgOutreachCoordinator). Nace ya contactado (Sent) y sin teléfono: no lleva cadencia de
    // WhatsApp ni el DM en frío. Si contesta, la charla sigue por el webhook oficial de IG.
    InstagramFollower = 106,
    // Negocio de un listado de la competencia (audience_leads) pasado al outbound (Eric 01/12/2026: los
    // clubes de pádel y tenis de ATC para la línea de PlayCrew). El teléfono es el que publicó el negocio
    // en su ficha del competidor. Es frío como los de Maps y pasa por las mismas reglas del outbound: sale
    // solo si el lector de la Mac le encuentra el Instagram con ese número y el WhatsApp publicado.
    Listado = 107,
    BrowserCapture = 200,
    InstagramScraper = 300,
    // Tenant/demo nuevo registrado en el propio producto (TurnosPro/GymHero) que entra
    // al follow-up automático vía el endpoint de intake.
    DemoSignup = 400,
    // Lead importado/sincronizado desde otro producto propio (TurnosPro/GymHero) para
    // re-engagement centralizado: SalesHub lo trae por el endpoint de export de ese producto.
    ProductReengage = 401,
    // Lead que llegó al WhatsApp por un anuncio (click-to-WhatsApp), pusheado al Hub.
    WhatsAppAd = 402,
    // Lead que arrancó el onboarding/OTP de un producto (alta intención; incluye
    // los que pidieron OTP y NO completaron el setup → recuperación de abandono).
    ProductOnboarding = 403,
    // Lead que dejó sus datos en un formulario instantáneo de Meta (Lead Ad): teléfono +
    // respuestas de calificación, ingerido por el webhook /api/webhooks/meta-leads.
    MetaLeadAd = 404,
    // Número desconocido que escribió a una línea vinculada (vendedor o app) sin texto
    // de anuncio: se crea igual para que TODOS los chats queden centralizados en
    // Conversaciones. El bot arranca muteado (lo maneja un humano salvo que lo prendan).
    WhatsAppInbound = 405,
    // Escribió por DM a una cuenta propia de Instagram (@gymhero.fitness, @turnos.pro,
    // @playcrewpadel), recibido por el webhook oficial de Meta (Messenger Platform para IG).
    // Lo atiende el mismo bot que a los chats de anuncios; se contesta por la Graph API.
    InstagramDm = 406,
    // Completó el formulario "Pedí una demo / cotizá a medida" de la sección de precios de una
    // landing propia (gymhero.fitness, turnos-pro.com, ...), vía POST /api/public/landing-leads.
    // Caliente: pidió que lo contactemos. Si el producto no tiene cadencia "LandingForm" usa un
    // primer mensaje propio (OutboxEnqueueHelper.LandingFormDefaultSteps), nunca el opener frío.
    LandingForm = 407
}
