// Enriquecimiento de los listados de la competencia (Eric 30/11/2026): cuánto va de cada batch que está buscando
// WhatsApp (extensión de Chrome: Instagram → web → Google; después Google Places) y qué está haciendo ahora la
// extensión de la Mac. Horas siempre en Argentina.
import { Link } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { api } from '../lib/api';

interface EnrichDay { date: string; read: number; found: number }
interface EnrichGroup { label: string; total: number; today: number }
interface EnrichBatch {
  number: number; productKey: string; displayName: string; dataset: string | null; competitor: string | null;
  /** Negocios del batch / a los que les faltaba el teléfono / números encontrados por la búsqueda. */
  total: number; toFind: number; found: number;
  /** Leídos por la extensión / faltan leer / esperan Google Places / buscados en todo y sin número. */
  read: number; pending: number; waitingPlaces: number; notFound: number;
  etaDays: number | null; daily: EnrichDay[]; sources: EnrichGroup[]; createdAt: string;
}
interface EnrichReader {
  reader: string; at: string; alive: boolean; state: string | null; current: string | null; currentApp: string | null;
  igToday: number; dailyCap: number | null; appVisitCap: number | null; appToday: Record<string, number>;
  restUntil: string | null; blockedUntil: string | null; lastError: string | null; hourStart: number | null; hourEnd: number | null;
}
interface EnrichResult { days: number; batches: EnrichBatch[]; readers: EnrichReader[]; placesToday: number; placesDailyMax: number }

const APP_NAMES: Record<string, string> = { gymhero: 'GymHero', turnospro: 'TurnosPro', playcrew: 'PlayCrew' };
const hhmm = (iso: string) =>
  new Date(iso).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hour12: false, timeZone: 'America/Argentina/Buenos_Aires' });
const dayLabel = (iso: string) => {
  const d = new Date(`${iso}T12:00:00`);
  return `${d.toLocaleDateString('es-AR', { weekday: 'short' }).replace('.', '')} ${d.getDate()}`;
};
const pct = (n: number, of: number) => (of > 0 ? Math.round((n / of) * 100) : 0);
/** "crossfy-activos" → "Crossfy activos". */
const datasetLabel = (b: EnrichBatch) => {
  const raw = (b.dataset ?? b.competitor ?? 'Listado').replace(/-/g, ' ');
  return raw.charAt(0).toUpperCase() + raw.slice(1);
};

export default function EnrichmentCard({ colorOf }: { colorOf: (k: string) => string }) {
  const { data } = useQuery({
    queryKey: ['dashboard-enrichment', 7],
    queryFn: async () => (await api.get<EnrichResult>('/dashboard/enrichment', { params: { days: 7 } })).data,
    refetchInterval: 60000,
  });
  return (
    <section className="card p-4">
      <div className="flex items-baseline justify-between gap-3">
        <h2 className="text-[11px] uppercase tracking-wide text-slate-400">Enriquecimiento · buscando WhatsApp de listados</h2>
        <Link to="/marketing?view=competencia&sub=publicos" className="text-[11px] text-brand-700 hover:underline shrink-0">Públicos →</Link>
      </div>
      {!data && <p className="text-sm text-slate-400 mt-3">Cargando enriquecimiento…</p>}
      {data && <Now data={data} />}
      {data && data.batches.length === 0 && (
        <p className="text-sm text-slate-400 mt-3">No hay ningún listado buscándose ahora.</p>
      )}
      <div className="space-y-5">
        {data?.batches.map((b) => <BatchBlock key={b.number} batch={b} color={colorOf(b.productKey)} />)}
      </div>
    </section>
  );
}

/** Qué está haciendo ahora cada copia de la extensión, y Google Places hoy. */
function Now({ data }: { data: EnrichResult }) {
  const alive = data.readers.filter((r) => r.alive);
  const last = data.readers[0];
  return (
    <div className="mt-2 rounded-lg bg-slate-50 px-3 py-2 text-sm space-y-1">
      {alive.length === 0 && (
        <p className="text-amber-700">
          {last ? <>La extensión no da señales desde las {hhmm(last.at)}: ¿la Mac está prendida y con Chrome abierto?</>
            : <>La extensión no mandó señales desde el último reinicio del servidor (avisa cada 2 min).</>}
        </p>
      )}
      {alive.map((r) => <ReaderLine key={r.reader} r={r} />)}
      <p className="text-slate-600">
        <span className="text-slate-400">Google Places: </span>
        <b className="tabular-nums text-slate-800">{data.placesToday}</b> de {data.placesDailyMax} búsquedas hoy
        <span className="text-slate-400"> · de 9 a 22 h, para los que no aparecieron en Instagram ni en la web</span>
      </p>
    </div>
  );
}

function ReaderLine({ r }: { r: EnrichReader }) {
  const account = r.reader.replace(/ \(v.*\)$/, '');
  const app = r.currentApp ? APP_NAMES[r.currentApp] ?? r.currentApp : null;
  const doing = (() => {
    switch (r.state) {
      case 'trabajando': return r.current ? <>leyendo <b>{r.current}</b>{app && <> ({app})</>}</> : <>trabajando</>;
      case 'descansando': return <>descansando{r.restUntil && <> hasta las {hhmm(r.restUntil)}</>} (trabaja en tandas, como una persona)</>;
      case 'fuera de horario': return <>fuera de horario: trabaja de {r.hourStart ?? 8} a {r.hourEnd ?? 23} h</>;
      case 'tope del día': return <>llegó al tope de perfiles de hoy: sigue mañana a las {r.hourStart ?? 8}</>;
      case 'bloqueada': return <span className="text-amber-700">Instagram la frenó{r.blockedUntil && <>: sigue a las {hhmm(r.blockedUntil)}</>}</span>;
      case 'pausada': return <span className="text-amber-700">pausada a mano desde el popup</span>;
      case 'esperando batch': return <>sin nada para leer</>;
      default: return <>{r.state ?? 'sin estado'}</>;
    }
  })();
  const perApp = Object.entries(r.appToday ?? {}).filter(([, n]) => n > 0);
  return (
    <p className="text-slate-700">
      <span className="inline-block w-2 h-2 rounded-full bg-emerald-500 mr-2 align-middle" />
      <b>@{account}</b> · {doing}
      <span className="text-slate-500">
        {' · '}<b className="tabular-nums text-slate-700">{r.igToday}</b>{r.dailyCap ? ` de ${r.dailyCap}` : ''} perfiles hoy
        {perApp.length > 0 && <> ({perApp.map(([k, n]) => `${APP_NAMES[k] ?? k} ${n}${r.appVisitCap ? `/${r.appVisitCap}` : ''}`).join(' · ')})</>}
      </span>
      {r.lastError && <span className="block text-[11px] text-amber-700 mt-0.5">Último error: {r.lastError}</span>}
    </p>
  );
}

function BatchBlock({ batch: b, color }: { batch: EnrichBatch; color: string }) {
  const readPct = pct(b.read, b.total);
  const foundPct = pct(b.found, b.toFind);
  return (
    <div className="mt-3">
      <div className="text-sm font-semibold flex items-baseline gap-2 flex-wrap">
        <span><span className="inline-block w-2 h-2 rounded-full mr-2 align-middle" style={{ background: color }} />{b.displayName} · {datasetLabel(b)}</span>
        <span className="text-[11px] font-normal text-slate-400">batch #{b.number} · {b.total.toLocaleString('es-AR')} negocios</span>
      </div>

      <div className="mt-2" title={`${b.read} de ${b.total} leídos por la extensión`}>
        <div className="h-2 rounded-full bg-slate-100 overflow-hidden">
          <div className="h-full bg-brand-600 rounded-full" style={{ width: `${readPct}%` }} />
        </div>
        <div className="text-[11px] text-slate-500 mt-1">
          Leídos <b className="tabular-nums text-slate-700">{b.read.toLocaleString('es-AR')}</b> de {b.total.toLocaleString('es-AR')} ({readPct}%)
          {b.etaDays != null && <> · faltan <b className="tabular-nums text-slate-700">{b.pending.toLocaleString('es-AR')}</b>, unos {b.etaDays} {b.etaDays === 1 ? 'día' : 'días'}</>}
          {b.pending === 0 && b.waitingPlaces === 0 && <> · <span className="text-emerald-700 font-medium">terminado</span></>}
        </div>
      </div>

      <div className="grid grid-cols-3 gap-3 mt-2">
        <div className="rounded-lg border border-slate-200 px-3 py-2">
          <div className="text-xs text-slate-500">Números encontrados</div>
          <div className="flex items-baseline gap-1.5">
            <span className={`text-3xl font-bold tabular-nums ${b.found > 0 ? 'text-slate-900' : 'text-slate-400'}`}>{b.found.toLocaleString('es-AR')}</span>
            <span className="text-sm text-slate-500 tabular-nums">de {b.toFind.toLocaleString('es-AR')}</span>
          </div>
          <div className="text-[11px] text-slate-500">{foundPct}% de los que no tenían teléfono</div>
        </div>
        <div className="rounded-lg border border-slate-200 px-3 py-2">
          <div className="text-xs text-slate-500">Esperan Google Places</div>
          <span className={`text-3xl font-bold tabular-nums ${b.waitingPlaces > 0 ? 'text-slate-900' : 'text-slate-400'}`}>{b.waitingPlaces.toLocaleString('es-AR')}</span>
          <div className="text-[11px] text-slate-500">no aparecieron en Instagram ni en la web</div>
        </div>
        <div className="rounded-lg border border-slate-200 px-3 py-2">
          <div className="text-xs text-slate-500">Sin número</div>
          <span className={`text-3xl font-bold tabular-nums ${b.notFound > 0 ? 'text-slate-900' : 'text-slate-400'}`}>{b.notFound.toLocaleString('es-AR')}</span>
          <div className="text-[11px] text-slate-500">ya buscados en todos lados</div>
        </div>
      </div>

      <div className="overflow-x-auto mt-2">
        <table className="w-full text-sm">
          <thead>
            <tr className="text-[11px] text-slate-400 border-b border-slate-100">
              <th className="py-1 text-left font-medium">Últimos {b.daily.length} días</th>
              {b.daily.map((d, i) => (
                <th key={d.date} className={`py-1 pl-2 text-right font-medium whitespace-nowrap ${i === b.daily.length - 1 ? 'text-slate-700' : ''}`}>
                  {i === b.daily.length - 1 ? 'hoy' : dayLabel(d.date)}
                </th>
              ))}
              <th className="py-1 pl-3 text-right font-medium">Total</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-slate-50">
            {([['Leídos', (d: EnrichDay) => d.read], ['Encontrados', (d: EnrichDay) => d.found]] as const).map(([label, value]) => (
              <tr key={label}>
                <td className="py-1.5 text-slate-600">{label}</td>
                {b.daily.map((d, i) => {
                  const n = value(d);
                  const last = i === b.daily.length - 1;
                  return (
                    <td key={d.date} className={`py-1.5 pl-2 text-right tabular-nums ${n === 0 ? 'text-slate-300' : last ? 'font-bold text-slate-900' : 'text-slate-700'}`}>
                      {n === 0 && !last ? '·' : n}
                    </td>
                  );
                })}
                <td className="py-1.5 pl-3 text-right tabular-nums font-medium">{b.daily.reduce((a, d) => a + value(d), 0)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {b.sources.length > 0 && (
        <p className="text-xs text-slate-500 mt-1.5">
          <span className="text-slate-400">Dónde aparecieron: </span>
          {b.sources.map((g, i) => (
            <span key={g.label}>
              {i > 0 && ' · '}
              <span className="text-slate-700">{g.label}</span> <b className="tabular-nums text-slate-900">{g.total}</b>
              {g.today > 0 && <span className="tabular-nums"> ({g.today} hoy)</span>}
            </span>
          ))}
        </p>
      )}
    </div>
  );
}
