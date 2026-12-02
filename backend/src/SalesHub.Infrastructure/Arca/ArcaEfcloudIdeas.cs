namespace SalesHub.Infrastructure.Arca;

/// <summary>
/// Ideas de rubros para el outbound de EFCloud (sistemas a medida), sacadas del nomenclador de ARCA (Eric
/// 30/11/2026: "obtener ideas de rubros del nomenclador y a partir de eso buscar negocios para hacer outbound").
/// Cada regla va sobre la jerarquía del CLAE (división de 2 dígitos, grupo de 3, o código entero; gana el prefijo
/// más largo) y dice qué tan bien le calza un sistema a medida y POR QUÉ: qué le armaríamos (pedidos, stock,
/// cuenta corriente, órdenes de trabajo, flota, cuotas...). Sin IA: es criterio cargado a mano.
///
/// Nivel: 3 idea fuerte · 2 buena · 1 posible (lo que no tiene regla) · 0 poco probable · −1 no va (empresas
/// enormes, reguladas o públicas; se ocultan por defecto).
///
/// Revisión del 02/12/2026 por capacidad de pago (Eric: "hay rubros de mierda que no necesitan aplicaciones";
/// "analizalo según posibilidad de pago de una app, recordá que estás en LATAM"): un sistema a medida lo paga una
/// empresa con personal, capital (flota, maquinaria, hacienda), producción con reparto o una cartera grande de
/// clientes que pagan todos los meses. Van a 0 los oficios de una persona, los talleres y comercios de barrio y los
/// rubros que ya resuelven con un sistema de nicho barato; también los que en Maps traen otra cosa (ej. "fábrica de
/// pastas" = comercio de barrio, "jardinería" = parques). Con nivel menor a 2 el piloto no busca el rubro y el
/// puntaje del lead queda en 0 (<see cref="Services.Outbound.ProspectScorer"/>): el outbound no le escribe.
///
/// Lo que ya cubre otra app de efcloud lo marca
/// <see cref="ArcaSearchTerms.SuggestedProduct"/> aparte. La señal real viene después: cuántos se contactaron y
/// cuántos contestaron por rubro (lo muestra el catálogo).
/// </summary>
public static class ArcaEfcloudIdeas
{
    public sealed record Idea(int Fit, string? Why);

    private static readonly (string Prefix, int Fit, string Why)[] Rules =
    {
        // ── Agro ─────────────────────────────────────────────────────────────────────────
        // Cultivos: casi no figuran en Maps (los campos no tienen ficha); hacienda y contratistas sí.
        ("01", 1, "campo: lotes, insumos, gastos y cosechas por campo"),
        ("014", 3, "hacienda: caravanas, pesadas, sanidad, compras y ventas (de los primeros leads de EFCloud: un feedlot y una cría)"),
        ("0146", 3, "tambos: litros por día, vacas en ordeñe, sanidad y liquidación de la usina"),
        ("0148", 3, "granjas: lotes de aves, mortandad, alimento y ventas de huevos o pollos"),
        ("016", 3, "contratistas rurales: partes de trabajo, hectáreas hechas, máquinas, gasoil y cobros por campo"),
        ("016112", 0, "fumigación: en Maps salen fumigadoras y control de plagas urbano, chicos"),
        ("016292", 0, "pensionados de animales: chicos"),
        ("02", 1, "forestal"),
        ("03", 1, "pesca y acuicultura"),

        // ── Minería, energía, petróleo: empresas grandes ─────────────────────────────────
        ("05", -1, "minería: empresas grandes con sistemas propios"),
        ("06", -1, "petróleo y gas: empresas grandes"),
        ("07", -1, "minería metalífera"),
        ("08", 0, "canteras: pocas y grandes"),
        ("09", -1, "servicios petroleros"),
        ("35", -1, "energía: empresas grandes o públicas"),
        ("36", -1, "agua: empresas públicas o cooperativas grandes"),
        ("37", -1, "cloacas"),
        ("39", 0, "descontaminación"),

        // ── Industria ────────────────────────────────────────────────────────────────────
        ("10", 2, "fábrica de alimentos: producción por lote, pedidos de clientes, reparto y cuenta corriente"),
        ("101030", 3, "fábricas de fiambres: producción por lote, pedidos de carnicerías y almacenes, reparto y cuenta corriente"),
        ("103012", 3, "dulces y conservas: producción por lote, pedidos de comercios, reparto y cuenta corriente"),
        ("105", 3, "lácteos: producción por lote, pedidos de comercios, reparto y cuenta corriente"),
        ("1071", 0, "panificación: en Maps salen panaderías de barrio"),
        ("107309", 3, "alfajores y golosinas: producción por lote, pedidos de kioscos y distribuidores, reparto y cuenta corriente"),
        ("1074", 0, "pastas: en Maps salen fábricas de pastas de barrio (comercio al público)"),
        ("107500", 0, "comidas preparadas: en Maps salen comercios al público (congelados, pescaderías, heladerías)"),
        ("101011", 1, "frigoríficos: grandes, con sistema"),
        ("104", 0, "aceiteras: empresas grandes"),
        ("106", 1, "molinos"),
        ("107200", -1, "ingenios azucareros"),
        ("11", 2, "bebidas: producción, reparto y envases"),
        ("110300", 0, "cervecerías artesanales: chicas; en Maps salen bares"),
        ("110411", 3, "agua en bidones: reparto por recorrido, bidones prestados y cuenta corriente"),
        ("110412", 0, "soderías: sodero con uno o dos camiones, no paga un sistema"),
        ("12", -1, "tabaco"),
        ("13", 2, "textiles: producción por pedido, stock de hilado y tela"),
        ("14", 0, "talleres de confección: talleristas chicos e informales"),
        ("15", 2, "cuero y calzado: producción por pedido, talles y entregas"),
        ("152031", 0, "calzado deportivo: en Maps salen zapaterías"),
        ("16", 1, "madera y aberturas: los aserraderos pueden, las carpinterías no"),
        ("17", 2, "papel y cartón: pedidos recurrentes, stock y cuenta corriente"),
        ("18", 0, "imprentas: chicas, de barrio"),
        ("19", -1, "refinerías"),
        ("20", 1, "químicos"),
        ("202", 2, "químicos de limpieza, pinturas y otros: producción y pedidos de distribuidores"),
        ("21", 0, "laboratorios farmacéuticos: regulados y grandes"),
        ("22", 2, "plásticos y caucho: producción por pedido, matrices y stock"),
        ("23", 2, "materiales (premoldeados, ladrillos, marmolerías): pedidos de obra, entregas y cuenta corriente"),
        ("2394", 0, "cemento y cal: empresas grandes"),
        ("239600", 0, "marmolerías: taller familiar"),
        ("24", -1, "siderurgia"),
        ("25", 2, "metalúrgicas: presupuestos, órdenes de trabajo, materiales y entregas"),
        ("251101", 0, "carpintería metálica y aberturas: talleres chicos"),
        ("252", -1, "armas"),
        ("26", 1, "electrónica"),
        ("27", 1, "equipos eléctricos"),
        ("28", 2, "fábricas de máquinas (agrícolas y otras): pedidos, producción, repuestos y garantías"),
        ("291", -1, "automotrices"),
        ("292", 2, "carrocerías y acoplados: pedidos a medida, producción y entregas"),
        ("293", 2, "autopartes: producción, pedidos de distribuidores"),
        ("30", 0, "equipos de transporte"),
        ("31", 0, "muebles: en Maps salen mueblerías y carpinterías chicas"),
        ("32", 1, "otras industrias"),
        ("33", 2, "reparación e instalación de máquinas: órdenes de trabajo, técnicos, repuestos y abonos de mantenimiento"),
        ("38", 2, "residuos y reciclado: pesadas, recorridos, compras y ventas de material"),

        // ── Construcción ─────────────────────────────────────────────────────────────────
        ("41", 1, "constructoras (las cubre ArchiCloud)"),
        ("42", 1, "obras públicas"),
        ("43", 0, "oficios de obra (electricistas, gasistas, durlock, pintura, herrería): una persona o una cuadrilla chica"),
        ("431", 2, "movimiento de suelos: máquinas, horas por obra y cobros"),
        ("431220", 0, "perforaciones: chicas"),
        ("439", 2, "alquiler de equipos con operario: qué máquina está en qué obra, horas y cobros"),
        ("439990", 0, "construcción n.c.p.: en Maps sale cualquier cosa"),

        // ── Comercio ─────────────────────────────────────────────────────────────────────
        ("45", 2, "autos y motos"),
        ("451", 2, "agencias de autos: stock de unidades, gastos por auto, señas y financiación"),
        ("452", 0, "talleres del auto (mecánica, gomería, chapa, GNC, parabrisas): chicos, usan sistemas de taller baratos"),
        ("452101", 0, "lavaderos de autos: chicos"),
        ("453", 2, "repuestos: stock por código, pedidos y cuenta corriente de talleres"),
        ("454", 1, "motos: ventas, service y repuestos"),
        ("46", 3, "mayoristas y distribuidoras: pedidos de clientes, listas de precios, stock, reparto y cuenta corriente"),
        ("47", 1, "comercios minoristas: en general les alcanza un sistema de caja"),

        // ── Transporte y logística ───────────────────────────────────────────────────────
        ("49", 2, "transporte"),
        ("491", -1, "ferrocarriles"),
        ("493", -1, "ductos"),
        ("4921", 1, "transporte de pasajeros"),
        ("492120", 0, "remiserías: chicas, compiten con las apps"),
        ("492130", 0, "transporte escolar: transportista con una o dos combis"),
        ("492180", 2, "turismo en micro: viajes, pasajeros y pagos"),
        ("4922", 3, "transporte de cargas: viajes, choferes, camiones, gasoil y cobros por viaje"),
        ("492210", 0, "mudanzas: un camión y una cuadrilla"),
        ("492280", 0, "fletes: fletero con una camioneta"),
        ("50", 0, "transporte por agua"),
        ("51", -1, "aerolíneas"),
        ("52", 2, "logística"),
        ("521", 2, "carga y descarga: cuadrillas, horas y cobros por operación"),
        ("522", 3, "depósitos: mercadería de terceros, entradas y salidas, cobro por pallet"),
        ("522099", 0, "almacenamiento n.c.p.: en Maps salen almacenes de barrio"),
        ("523", 3, "despachantes y operadores logísticos: operaciones, documentos, vencimientos y facturación por operación"),
        ("524", 1, "servicios al transporte"),
        ("524120", 0, "playas de estacionamiento: chicas, con caja les alcanza"),
        ("53", 0, "mensajería y cadetería: las chicas no pagan y las grandes (Vía Cargo) tienen sistema"),
        ("530010", -1, "correo postal"),

        // ── Alojamiento y comida ─────────────────────────────────────────────────────────
        ("55", 1, "alojamiento: ya hay sistemas de reservas"),
        ("56", 1, "gastronomía: ya hay sistemas de comandas"),
        ("562", 0, "viandas y catering: cocinas chicas y catering de eventos"),

        // ── Información, finanzas, inmobiliario ──────────────────────────────────────────
        ("58", 1, "editoriales"),
        ("59", 1, "audiovisual"),
        ("60", 0, "radio y TV"),
        ("61", 1, "telecomunicaciones"),
        ("614010", 3, "proveedores de internet chicos: abonados, cobros mensuales, cortes e instalaciones"),
        ("611", -1, "telefonía fija"),
        ("612", -1, "telefonía móvil"),
        ("62", 0, "software: ya lo hacen ellos"),
        ("63", 0, "procesamiento de datos"),
        ("64", 1, "financieras"),
        ("641", -1, "bancos"),
        ("642", -1, "sociedades de cartera"),
        ("643", -1, "fondos de inversión"),
        ("649290", 3, "prestamistas y financieras chicas: préstamos, cuotas, mora y cobranza"),
        ("65", 0, "aseguradoras: empresas grandes"),
        ("652", -1, "reaseguros"),
        ("653", -1, "AFJP"),
        ("66", 1, "servicios financieros"),
        ("662020", 3, "productores de seguros: pólizas, vencimientos, cobranzas y siniestros por cliente (hay un cliente de EFCloud del rubro)"),
        ("68", 2, "inmobiliario"),
        ("681", 2, "alquileres propios: contratos, ajustes y cobros"),
        ("681010", 0, "salones de fiestas: un salón y el dueño; usan sistemas de reservas baratos"),
        ("682010", 0, "administración de consorcios: estudios chicos con sistemas de expensas baratos"),
        ("682091", 0, "inmobiliarias: chicas, usan sistemas inmobiliarios baratos"),

        // ── Servicios profesionales y empresariales ─────────────────────────────────────
        // Eric 02/12/2026: "estudios jurídicos y contables sí pueden ir".
        ("69", 2, "estudios: clientes, vencimientos, expedientes y honorarios"),
        ("70", 1, "consultoras"),
        ("71", 1, "arquitectura e ingeniería (las cubre ArchiCloud)"),
        ("712", 2, "laboratorios de ensayos: muestras, resultados e informes por cliente"),
        ("72", 0, "investigación"),
        ("73", 1, "publicidad"),
        ("74", 1, "otros profesionales"),
        ("77", 2, "alquileres"),
        ("771", 3, "alquiler de autos y camionetas: flota, reservas, contratos, kilómetros y daños"),
        ("772", 0, "alquiler de vajilla, ropa y otros: chicos"),
        ("773", 3, "alquiler de máquinas y equipos: qué está alquilado, a quién, hasta cuándo y cobros"),
        ("773020", -1, "maquinaria minera"),
        ("774", 0, "marcas y patentes"),
        ("78", 2, "agencias de personal: personal por cliente, horas y liquidaciones"),
        ("79", 0, "agencias de viaje: las chicas no pagan y las cadenas tienen sistema"),
        ("80", 3, "seguridad: guardias por objetivo, turnos, horas y novedades"),
        ("801010", 0, "transporte de caudales"),
        ("801020", 3, "alarmas y monitoreo: abonados, equipos instalados, cobros y service"),
        ("81", 2, "empresas de limpieza: personal por objetivo, horas, clientes con abono y cobros"),
        ("812020", 0, "control de plagas: fumigadores chicos"),
        ("813", 0, "jardinería: jardineros chicos; en Maps salen parques y viveros"),
        ("82", 1, "servicios a empresas"),
        ("823", 2, "organización de eventos: proveedores, señas, cronograma y pagos (hay un cliente de EFCloud de eventos)"),

        // ── Público, educación, salud ────────────────────────────────────────────────────
        ("84", -1, "administración pública"),
        ("85", 2, "educación"),
        ("851", 3, "jardines y colegios privados: alumnos, cuotas, legajos y avisos a las familias"),
        ("852", 3, "colegios secundarios privados: alumnos, cuotas, legajos y avisos a las familias"),
        ("853", 0, "universidades"),
        ("854", 0, "institutos de idiomas, cursos y arte: chicos"),
        ("855", 1, "apoyo a la educación"),
        ("861", 2, "clínicas chicas: internaciones y prestaciones por obra social"),
        ("863", 2, "laboratorios y centros de diagnóstico: órdenes, resultados y obras sociales"),
        ("864", 3, "emergencias y traslados: afiliados, cuotas, servicios y móviles"),
        ("87", 3, "geriátricos y residencias: residentes, medicación, cuotas y familias"),
        ("88", 1, "atención social: ONG y fundaciones, poco presupuesto"),

        // ── Cultura, asociaciones, servicios personales ─────────────────────────────────
        ("90", 2, "productoras y espectáculos: fechas, artistas, entradas y pagos"),
        ("91", 1, "cultura"),
        ("92", -1, "juegos de azar"),
        ("939", 1, "entretenimiento: reservas, señas y eventos"),
        ("94", 2, "asociaciones, mutuales y sindicatos: socios, cuotas, padrones y beneficios"),
        ("95", 0, "servicio técnico: locales de reparación chicos"),
        ("952", 0, "reparaciones (tapicería, cerrajería, relojería): oficios de una persona"),
        ("96", 1, "servicios personales"),
        ("9601", 1, "lavanderías: las industriales pueden, los lavaderos de barrio no"),
        ("960300", 3, "casas velatorias: servicios, planes de previsión y cuotas mensuales"),
    };

    public static Idea For(string code)
    {
        var best = Rules.Where(r => code.StartsWith(r.Prefix, StringComparison.Ordinal))
            .OrderByDescending(r => r.Prefix.Length)
            .Select(r => new Idea(r.Fit, r.Why))
            .FirstOrDefault();
        return best ?? new Idea(1, null);
    }

    /// <summary>
    /// Qué le armaríamos a ese rubro, para el mensaje del outbound ({que}): lo que va después de los dos puntos en
    /// la idea, sin los paréntesis ("pedidos de clientes, listas de precios, stock, reparto y cuenta corriente").
    /// Null si el rubro no es una idea (nivel menor a 2) o no dice qué.
    /// </summary>
    public static string? WhatWeBuild(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        var idea = For(code);
        if (idea.Fit < 2 || idea.Why is null) return null;
        var colon = idea.Why.IndexOf(':');
        if (colon < 0) return null;
        var what = System.Text.RegularExpressions.Regex.Replace(idea.Why[(colon + 1)..], @"\s*\([^)]*\)", "").Trim();
        return what.Length == 0 ? null : what;
    }
}
