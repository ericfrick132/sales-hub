using Microsoft.EntityFrameworkCore;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services.Outbound;

/// <summary>
/// Lo que aprendió el outbound de una app de sus envíos: por rubro ARCA (y por su grupo de 3 dígitos) a cuántos
/// les escribió la línea y cuántos contestaron. Lo usan el puntaje de EFCloud ("cómo responde el rubro") y el
/// piloto automático (a qué rubro darle más búsquedas). Es una estimación bayesiana: cada rubro arranca con la tasa
/// que se espera para su nivel de idea (<see cref="PriorMean"/>) y los datos la van corriendo; el grupo le presta
/// un poco de lo suyo, así un rubro nuevo de un grupo que contesta bien ya arranca mejor parado.
/// </summary>
public sealed class ProspectLearning
{
    public sealed record Stats(int Contacted, int Replied);

    public IReadOnlyDictionary<string, Stats> ByCode { get; init; } = new Dictionary<string, Stats>();
    public IReadOnlyDictionary<string, Stats> ByGroup { get; init; } = new Dictionary<string, Stats>();
    public Stats Total { get; init; } = new(0, 0);

    public static readonly ProspectLearning Empty = new();

    /// <summary>Cuánto pesa lo esperado frente a los datos (equivale a 8 envíos).</summary>
    private const double PriorStrength = 8;
    /// <summary>Cuánto de lo del grupo (sin el propio código) se le suma a cada código.</summary>
    private const double GroupWeight = 0.3;

    /// <summary>Tasa de respuesta esperada antes de tener datos, según el nivel de idea (ArcaEfcloudIdeas).</summary>
    public static double PriorMean(int fit) => fit >= 3 ? 0.12 : fit == 2 ? 0.08 : 0.05;

    /// <summary>Parámetros Beta(α, β) de la tasa de respuesta del rubro.</summary>
    public (double Alpha, double Beta) Posterior(string code, int fit)
    {
        var m = PriorMean(fit);
        double a = m * PriorStrength, b = (1 - m) * PriorStrength;
        var own = ByCode.GetValueOrDefault(code) ?? new Stats(0, 0);
        a += own.Replied;
        b += own.Contacted - own.Replied;
        if (code.Length >= 3 && ByGroup.TryGetValue(code[..3], out var g))
        {
            a += GroupWeight * (g.Replied - own.Replied);
            b += GroupWeight * ((g.Contacted - g.Replied) - (own.Contacted - own.Replied));
        }
        return (Math.Max(a, 0.01), Math.Max(b, 0.01));
    }

    /// <summary>Tasa de respuesta estimada (media de la Beta).</summary>
    public double ReplyRate(string code, int fit)
    {
        var (a, b) = Posterior(code, fit);
        return a / (a + b);
    }

    public static async Task<ProspectLearning> LoadAsync(ApplicationDbContext db, string productKey, CancellationToken ct)
    {
        var rows = await db.OutboundContacts.AsNoTracking()
            .Where(c => c.SentAt != null && c.Lead!.ProductKey == productKey && c.Lead.ArcaActivityCode != null)
            .GroupBy(c => c.Lead!.ArcaActivityCode!)
            .Select(g => new { Code = g.Key, Contacted = g.Count(), Replied = g.Count(c => c.RepliedAt != null) })
            .ToListAsync(ct);
        return new ProspectLearning
        {
            ByCode = rows.ToDictionary(r => r.Code, r => new Stats(r.Contacted, r.Replied)),
            ByGroup = rows.Where(r => r.Code.Length >= 3).GroupBy(r => r.Code[..3])
                .ToDictionary(g => g.Key, g => new Stats(g.Sum(x => x.Contacted), g.Sum(x => x.Replied))),
            Total = new Stats(rows.Sum(r => r.Contacted), rows.Sum(r => r.Replied)),
        };
    }

    // ── Muestreo (Thompson): para que el piloto explore rubros con pocos datos ───────────

    /// <summary>Una muestra de Beta(α, β).</summary>
    public static double SampleBeta(double a, double b, Random rng)
    {
        var x = SampleGamma(a, rng);
        var y = SampleGamma(b, rng);
        return x + y <= 0 ? a / (a + b) : x / (x + y);
    }

    /// <summary>Una muestra de Gamma(forma, 1) (Marsaglia-Tsang; para forma &lt; 1 con el truco de la potencia).</summary>
    public static double SampleGamma(double shape, Random rng)
    {
        if (shape < 1) return SampleGamma(shape + 1, rng) * Math.Pow(rng.NextDouble(), 1 / shape);
        var d = shape - 1.0 / 3;
        var c = 1 / Math.Sqrt(9 * d);
        while (true)
        {
            double x, v;
            do
            {
                // Normal estándar por Box-Muller.
                x = Math.Sqrt(-2 * Math.Log(1 - rng.NextDouble())) * Math.Cos(2 * Math.PI * rng.NextDouble());
                v = 1 + c * x;
            } while (v <= 0);
            v = v * v * v;
            var u = rng.NextDouble();
            if (u < 1 - 0.0331 * x * x * x * x) return d * v;
            if (Math.Log(u) < 0.5 * x * x + d * (1 - v + Math.Log(v))) return d * v;
        }
    }
}
