import { Fragment, useEffect, useMemo, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import toast from 'react-hot-toast';
import { api } from '../lib/api';
import Switch from '../components/Switch';
import QrConnectModal from '../components/QrConnectModal';

// Menú Leads (Eric 19/11/2026): ranking de prospectos con puntaje, búsqueda en Places por rubro × zona y
// la línea outbound, que le escribe sola a los mejores con un tope de contactos nuevos por día.

type Rubro = { key: string; label: string; searchTerms: string[]; productKey: string };
/** Teléfono ya cargado en SalesHub (de una app, sin vendedor) que todavía no es línea outbound. */
type OtherLine = { id: string; instanceName: string; label: string; productKey: string | null; status: string; listenOnly: boolean };
/** amba = zonas de plata (suman ubicación en TurnosPro/GymHero); ciudad = otras ciudades donde se puede buscar. */
type Zone = { key: string; label: string; group?: 'amba' | 'ciudad' };
type Part = { key: string; label: string; points: number; max: number; why: string };
type Detail = { rubro: string | null; zona: string | null; parts: Part[] };

type Contact = {
  leadId: string; name: string; score: number; status: string; createdAt: string;
  sentAt: string | null; repliedAt: string | null; message: string; error: string | null; followupSentAt: string | null;
};

type Line = {
  id: string; instanceName: string; label: string; phone: string | null; status: string; listenOnly: boolean;
  productKey: string | null; cap: number; used: number; total: number; minScore: number; rubros: string[];
  senderName: string | null; senderNameEffective: string | null; template: string | null; followupTemplate: string | null; paused: boolean;
  requireWhatsapp: boolean;
  canSend: boolean; reason: string; nextAt: string | null; eligible: number; contacts: Contact[];
};

type Reader = {
  account: string; at: string;
  state: { version?: string; state?: string; queue?: number; igToday?: number; lastError?: string | null; restUntil?: string | null; blockedUntil?: string | null;
    dmStatus?: string | null; dmToday?: number };
};

type IgDm = {
  productKey: string; enabled: boolean; account: string | null; fromHour: number; toHour: number; cap: number;
  sentToday: number; sentTotal: number; lastSentAt: string | null; queue: number; pausedUntil: string | null; pausedReason: string | null;
};

type Info = {
  igDm: IgDm[];
  lines: Line[];
  readers: Reader[];
  products: { productKey: string; displayName: string }[];
  rubros: Rubro[];
  zones: Zone[];
  defaultTemplate: string;
  /** Apertura por defecto de cada app con rubros propios (TurnosPro, GymHero). */
  defaultTemplates?: Record<string, string>;
  otherLines?: OtherLine[];
};

/** Los rubros con los que se califica a esa app. */
const rubrosOf = (info: Info | undefined, productKey: string | null) => (info?.rubros ?? []).filter((r) => r.productKey === productKey);

type Row = {
  leadId: string; name: string; rubro: string | null; city: string | null; address: string | null;
  rating: number | null; reviews: number | null; website: string | null; instagram: string | null;
  phone: string | null; phoneOrigin: string | null; bookingPlatform: string | null; score: number | null;
  instagramFollowers: number | null; instagramBioLink: string | null; instagramCheckedAt: string | null; igDmSentAt: string | null;
  detail: Detail | null; status: string; excluded: boolean; reserved: boolean; eligible: boolean;
  blocked: string | null; mapsUrl: string | null; createdAt: string;
  /** EFCloud: el rubro es un código ARCA y esto es su actividad en el nomenclador. */
  rubroLabel?: string | null;
};

type Ranking = {
  rows: Row[];
  counts: {
    eligible: number; eligibleOver50: number; reserved: number; pendingEnrich: number; verified: number; igPending: number; igChecked: number; ready: number; igSearchPending: number;
    byRubro: { rubro: string | null; label?: string | null; count: number; over50: number }[];
  };
};

const ar = (iso: string | null) =>
  iso ? new Date(iso).toLocaleString('es-AR', { timeZone: 'America/Argentina/Buenos_Aires', day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' }) : '—';

const ORIGIN: Record<string, string> = {
  'whatsapp-publicado': 'WhatsApp (en su web)',
  'whatsapp-instagram': 'WhatsApp (en su Instagram)',
  'maps-celular': 'celular (Maps)',
  'maps-fijo': 'fijo (Maps)',
  instagram: 'del Instagram',
  web: 'de la web',
};

function useInfo() {
  return useQuery({
    queryKey: ['outbound'],
    queryFn: async () => (await api.get<Info>('/outbound')).data,
    refetchInterval: 30_000,
  });
}

function ScoreBadge({ score }: { score: number | null }) {
  const s = score ?? 0;
  const cls = s >= 70 ? 'bg-emerald-600 text-white' : s >= 50 ? 'bg-emerald-100 text-emerald-800' : s >= 35 ? 'bg-amber-100 text-amber-800' : 'bg-slate-100 text-slate-500';
  return <span className={`inline-flex w-10 justify-center rounded-md px-1.5 py-0.5 text-sm font-semibold tabular-nums ${cls}`}>{score ?? '—'}</span>;
}

/**
 * El lector de Instagram: la extensión de Chrome de la Mac de Eric. Arranca sola cuando se prende la Mac (Chrome
 * abre al iniciar sesión), le manda un latido a sales-hub cada 2 minutos y pide de a un perfil: los leads del
 * outbound con Instagram sin leer van primero. Sin latido en 6 minutos = Mac apagada o Chrome cerrado.
 */
const vnum = (v?: string) => (v ?? '0').split('.').map((x) => x.padStart(4, '0')).join('.');

function ReaderStatus({ readers }: { readers: Reader[] }) {
  const isOn = (r: Reader) => Date.now() - new Date(r.at).getTime() < 6 * 60_000;
  // La copia con la versión más nueva es la de la Mac (la extensión se actualiza sola desde el repo).
  const newest = readers.reduce((m, r) => (vnum(r.state.version) > m ? vnum(r.state.version) : m), '');
  const anyOn = readers.some(isOn);
  return (
    <div className={`rounded-lg border px-3 py-2 text-xs space-y-1 ${anyOn ? 'border-emerald-200 bg-emerald-50 text-emerald-900' : 'border-slate-200 bg-slate-50 text-slate-600'}`}>
      <div><b>Lector de Instagram</b> (extensión de Chrome; un latido cada 2 minutos mientras la compu está prendida)</div>
      {readers.length === 0 && <div>Nunca se conectó. Abrí Chrome en el perfil efcloud.tech.</div>}
      {readers.map((r) => {
        const on = isOn(r);
        const old = vnum(r.state.version) < newest;
        return (
          <div key={r.account} className="flex flex-wrap items-center gap-x-2">
            <span className={`inline-block h-2 w-2 rounded-full ${on ? 'bg-emerald-500' : 'bg-slate-400'}`} />
            <b>@{r.account}</b>
            {on
              ? <span>prendido · {r.state.state ?? '—'}{r.state.igToday != null && <> · {r.state.igToday} perfiles hoy</>}
                  {!!r.state.dmToday && <> · {r.state.dmToday} DMs hoy</>}{r.state.dmStatus && <> · DMs: {r.state.dmStatus}</>} · último latido {ar(r.at)}</span>
              : <span>apagado desde {ar(r.at)} (compu apagada o Chrome cerrado; retoma solo al prenderse)</span>}
            {old && <span className="rounded bg-amber-100 px-1.5 text-amber-800">versión vieja: actualizala o sacala</span>}
            {r.state.lastError && <span className="text-rose-700">{r.state.lastError}</span>}
          </div>
        );
      })}
    </div>
  );
}

// ─── Ranking ──────────────────────────────────────────────────────────────────────────

export function RankingProspectos() {
  const qc = useQueryClient();
  const info = useInfo();
  const [productKey, setProductKey] = useState('turnospro');
  const [rubro, setRubro] = useState('');
  const [all, setAll] = useState(false);
  const [open, setOpen] = useState<string | null>(null);

  const q = useQuery({
    queryKey: ['outbound-ranking', productKey, rubro, all],
    queryFn: async () => (await api.get<Ranking>('/outbound/ranking', { params: { productKey, rubro: rubro || undefined, all, take: 200 } })).data,
    refetchInterval: 60_000,
  });

  const rescore = useMutation({
    mutationFn: async () => (await api.post<{ rescored: number }>('/outbound/rescore', null, { params: { productKey } })).data,
    onSuccess: (r) => { toast.success(`${r.rescored} leads recalculados`); qc.invalidateQueries({ queryKey: ['outbound-ranking'] }); },
    onError: (e: any) => toast.error(e?.response?.data?.error ?? 'No se pudo recalcular'),
  });

  const exclude = useMutation({
    mutationFn: async ({ id, excluded }: { id: string; excluded: boolean }) => (await api.post(`/outbound/leads/${id}/exclude`, { excluded })).data,
    onSuccess: () => qc.invalidateQueries({ queryKey: ['outbound-ranking'] }),
    onError: () => toast.error('No se pudo cambiar'),
  });

  const rubroLabel = (k: string | null) => info.data?.rubros.find((r) => r.key === k)?.label ?? (k ?? 'otro');
  const c = q.data?.counts;
  // Apps con rubros propios: sus chips. EFCloud (rubros del nomenclador de ARCA): los que ya tienen leads.
  const chips = rubrosOf(info.data, productKey).length > 0
    ? rubrosOf(info.data, productKey).map((r) => ({ key: r.key, label: r.label }))
    : (c?.byRubro ?? []).filter((b) => b.rubro).sort((a, b) => b.count - a.count)
        .map((b) => ({ key: b.rubro!, label: b.label ?? b.rubro! }));

  return (
    <div className="space-y-4 max-w-6xl">
      <div>
        <h1 className="text-xl md:text-2xl font-bold">Ranking de prospectos</h1>
        <p className="text-sm text-slate-500 mt-1">
          Qué tan buen cliente puede ser cada negocio, antes de hablarle. Suman: zona (25), reseñas de Maps (25), que el
          número sea WhatsApp (20), web e Instagram (15) y rubro (15). Desde 150 reseñas suma menos: suelen tener sistema.
          No se le escribe a quien ya usa otro sistema, ya tiene cuenta, es de una cadena o es una tienda. La línea outbound
          le escribe a los de arriba. Tocá una fila para ver el desglose.
        </p>
      </div>

      <div className="flex flex-wrap items-center gap-2 text-sm">
        <select className="input" value={productKey} onChange={(e) => { setProductKey(e.target.value); setRubro(''); }}>
          {(info.data?.products ?? [{ productKey: 'turnospro', displayName: 'TurnosPro' }]).map((p) => (
            <option key={p.productKey} value={p.productKey}>{p.displayName}</option>
          ))}
        </select>
        <button className={`rounded-full border px-3 py-1 ${rubro === '' ? 'bg-slate-800 text-white' : 'bg-white'}`} onClick={() => setRubro('')}>
          Todos
        </button>
        {chips.map((r) => {
          const n = c?.byRubro.find((b) => b.rubro === r.key);
          return (
            <button key={r.key} title={r.label}
              className={`max-w-[16rem] truncate rounded-full border px-3 py-1 ${rubro === r.key ? 'bg-slate-800 text-white' : 'bg-white'}`} onClick={() => setRubro(r.key)}>
              {r.label} <span className="opacity-60">{n ? `${n.over50}/${n.count}` : 0}</span>
            </button>
          );
        })}
        <label className="ml-auto flex items-center gap-2 text-slate-600">
          <Switch on={all} onClick={() => setAll(!all)} /> ver también los que no se pueden contactar
        </label>
        <button className="btn-secondary" disabled={rescore.isPending} onClick={() => rescore.mutate()}>
          {rescore.isPending ? 'Recalculando…' : 'Recalcular'}
        </button>
      </div>

      {info.data && <ReaderStatus readers={info.data.readers ?? []} />}

      {c && (
        <div className="text-sm text-slate-600">
          <b className="text-emerald-700">{c.ready}</b> listos para la línea (analizados por el lector: web + Instagram, y WhatsApp verificado) ·{' '}
          {c.eligible} contactables · {c.verified} con WhatsApp verificado ·{' '}
          {c.eligibleOver50} con 50 o más · {c.reserved} traídos para el outbound
          <div className="mt-1 text-xs text-slate-500">
            Instagram: <b>{c.igChecked}</b> analizados · <b className="text-amber-700">{c.igPending}</b> sin leer ·{' '}
            <b className="text-amber-700">{c.igSearchPending}</b> sin Instagram conocido (el lector lo busca por nombre y solo lo
            acepta si coincide el teléfono o la web). Los sin leer tienen
            puntaje provisorio: al leerlos puede subir (WhatsApp en la bio, seguidores) o bajar (link a AgendaPro/Fresha, cadena).
          </div>
          {c.pendingEnrich > 0 && <> · {c.pendingEnrich} todavía sin nutrir (se lee su web de a 20 por minuto)</>}
        </div>
      )}

      <div className="rounded-xl border bg-white overflow-x-auto">
        <table className="w-full text-sm">
          <thead className="bg-slate-50 text-left text-xs text-slate-500">
            <tr>
              <th className="px-3 py-2">#</th>
              <th className="px-3 py-2">Puntaje</th>
              <th className="px-3 py-2">Negocio</th>
              <th className="px-3 py-2">Rubro</th>
              <th className="px-3 py-2">Maps</th>
              <th className="px-3 py-2">Número</th>
              <th className="px-3 py-2">Web / IG</th>
              <th className="px-3 py-2"></th>
            </tr>
          </thead>
          <tbody>
            {q.isLoading && <tr><td colSpan={8} className="px-3 py-6 text-center text-slate-400">Cargando…</td></tr>}
            {q.data?.rows.length === 0 && (
              <tr><td colSpan={8} className="px-3 py-6 text-center text-slate-400">No hay prospectos todavía. Traé con la pestaña Buscar.</td></tr>
            )}
            {q.data?.rows.map((r, i) => (
              <Fragment key={r.leadId}>
                <tr className={`border-t cursor-pointer hover:bg-slate-50 ${r.eligible ? '' : 'opacity-60'}`} onClick={() => setOpen(open === r.leadId ? null : r.leadId)}>
                  <td className="px-3 py-2 text-slate-400 tabular-nums">{i + 1}</td>
                  <td className="px-3 py-2"><ScoreBadge score={r.score} /></td>
                  <td className="px-3 py-2">
                    <Link to={`/leads/${r.leadId}`} className="font-medium hover:underline" onClick={(e) => e.stopPropagation()}>{r.name}</Link>
                    <div className="text-xs text-slate-500">
                      {r.detail?.zona ?? r.city ?? ''}{r.blocked && <span className="text-rose-600"> · {r.blocked}</span>}
                      {r.eligible && r.instagramCheckedAt && r.phoneOrigin?.startsWith('whatsapp-') &&
                        <span className="ml-1 rounded bg-emerald-100 px-1.5 py-0.5 text-[10px] font-medium text-emerald-800">listo para la línea</span>}
                      {r.igDmSentAt && <span className="ml-1 rounded bg-sky-100 px-1.5 py-0.5 text-[10px] font-medium text-sky-800">DM de Instagram {ar(r.igDmSentAt)}</span>}
                      {r.instagram && !r.instagramCheckedAt && <span className="ml-1 rounded bg-amber-100 px-1.5 py-0.5 text-[10px] font-medium text-amber-800">Instagram sin leer · puntaje provisorio</span>}
                      {!r.instagram && !r.instagramCheckedAt && <span className="ml-1 rounded bg-amber-100 px-1.5 py-0.5 text-[10px] font-medium text-amber-800">sin Instagram: el lector lo busca por nombre</span>}
                      {!r.instagram && r.instagramCheckedAt && <span className="ml-1 rounded bg-slate-100 px-1.5 py-0.5 text-[10px] font-medium text-slate-600">no tiene Instagram (buscado)</span>}
                    </div>
                  </td>
                  <td className="px-3 py-2 whitespace-nowrap max-w-[16rem] truncate" title={r.rubroLabel ?? undefined}>
                    {r.rubroLabel ?? rubroLabel(r.rubro)}
                  </td>
                  <td className="px-3 py-2 whitespace-nowrap">
                    {r.rating != null ? <>★ {r.rating.toFixed(1)}</> : '—'} <span className="text-slate-400">({r.reviews ?? 0})</span>
                  </td>
                  <td className={`px-3 py-2 whitespace-nowrap text-xs ${r.phoneOrigin?.startsWith('whatsapp-') ? 'text-emerald-700 font-medium' : ''}`}>
                    {r.phoneOrigin ? ORIGIN[r.phoneOrigin] ?? r.phoneOrigin : '—'}
                  </td>
                  <td className="px-3 py-2 text-xs">
                    {r.website && <a href={r.website} target="_blank" rel="noreferrer" className="text-sky-700 hover:underline" onClick={(e) => e.stopPropagation()}>web</a>}
                    {r.instagram && <> {r.website && '· '}<a href={`https://instagram.com/${r.instagram}`} target="_blank" rel="noreferrer" className="text-sky-700 hover:underline" onClick={(e) => e.stopPropagation()}>@{r.instagram}</a></>}
                    {r.instagramCheckedAt && <div className="text-slate-400">IG leído{r.instagramFollowers != null && <> · {r.instagramFollowers.toLocaleString('es-AR')} seg.</>}</div>}
                    {r.bookingPlatform && <div className="text-rose-600">usa {r.bookingPlatform}</div>}
                  </td>
                  <td className="px-3 py-2 text-right whitespace-nowrap">
                    <button className="text-xs text-slate-500 hover:text-slate-900 underline"
                      onClick={(e) => { e.stopPropagation(); exclude.mutate({ id: r.leadId, excluded: !r.excluded }); }}>
                      {r.excluded ? 'volver a incluir' : 'excluir'}
                    </button>
                  </td>
                </tr>
                {open === r.leadId && (
                  <tr className="bg-slate-50">
                    <td></td>
                    <td colSpan={7} className="px-3 py-3">
                      <div className="grid gap-1 sm:grid-cols-2 text-xs">
                        {(r.detail?.parts ?? []).map((p) => (
                          <div key={p.key} className="flex gap-2">
                            <span className={`w-14 text-right tabular-nums font-semibold ${p.points < 0 ? 'text-rose-600' : ''}`}>
                              {p.points}{p.max > 0 && <span className="font-normal text-slate-400">/{p.max}</span>}
                            </span>
                            <span className="text-slate-600">{p.label}:</span>
                            <span>{p.why}</span>
                          </div>
                        ))}
                      </div>
                      <div className="mt-2 text-xs text-slate-500">
                        {r.address} {r.mapsUrl && <> · <a href={r.mapsUrl} target="_blank" rel="noreferrer" className="text-sky-700 underline">ver en Maps</a></>}
                        {r.instagramBioLink && <> · link de la bio: {r.instagramBioLink}</>}
                        {r.phone && <> · {r.phone}</>}
                      </div>
                    </td>
                  </tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}

// ─── Buscar ───────────────────────────────────────────────────────────────────────────

type SearchResult = { queries: number; found: number; created: number; duplicates: number; discarded: number };

/** Una actividad del nomenclador de ARCA (CLAE F.883) con lo que se busca en Maps (GET /arca/catalog). */
type ArcaItem = {
  code: string; description: string; groupCode: string; groupDescription: string;
  divisionCode: string; divisionDescription: string; section: string; sectionDescription: string;
  terms: string[]; suggestedProduct: string | null; leads: number;
  /** Idea para EFCloud: 3 fuerte · 2 buena · 1 posible · 0 poco probable · −1 no va. why = qué le armaríamos. */
  fit: number; why: string | null;
  /** Resultado real de la línea outbound en ese rubro. */
  contacted: number; replied: number;
};

const FIT: Record<number, { label: string; cls: string }> = {
  3: { label: 'idea fuerte', cls: 'bg-emerald-600 text-white' },
  2: { label: 'buena idea', cls: 'bg-emerald-100 text-emerald-800' },
  1: { label: 'posible', cls: 'bg-slate-100 text-slate-600' },
  0: { label: 'poco probable', cls: 'bg-slate-100 text-slate-400' },
  [-1]: { label: 'no va', cls: 'bg-rose-50 text-rose-600' },
};

/** Apps que buscan por rubro del nomenclador de ARCA en vez de rubros propios (Eric 30/11/2026). */
const ARCA_APPS = ['efcloud'];

const APP_NAMES: Record<string, string> = {
  gymhero: 'GymHero', turnospro: 'TurnosPro', playcrew: 'PlayCrew', construction: 'ArchiCloud', unistock: 'DashFlow', bunker: 'Bunker',
};

const fold = (s: string) => s.toLowerCase().normalize('NFD').replace(/[̀-ͯ]/g, '');
const sentence = (s: string) => (s ? s.charAt(0) + s.slice(1).toLowerCase() : s);

/** Buscador sobre el nomenclador entero: por texto (descripción, grupo, términos) o por código. */
function ArcaPicker({ items, selected, onChange, overrides, onOverride }: {
  items: ArcaItem[]; selected: string[]; onChange: (codes: string[]) => void;
  /** Lo que se escribe en Maps por código, cuando se reescribió (separado por comas). */
  overrides: Record<string, string>; onOverride: (code: string, value: string) => void;
}) {
  const [q, setQ] = useState('');
  const [section, setSection] = useState('');
  // Por defecto, solo las ideas (buenas y fuertes): las mejores arriba, las que ya cubre otra app al final.
  const [onlyIdeas, setOnlyIdeas] = useState(true);
  const sections = useMemo(() => Array.from(new Map(items.map((i) => [i.section, i.sectionDescription])).entries()), [items]);
  const byCode = useMemo(() => new Map(items.map((i) => [i.code, i])), [items]);
  const results = useMemo(() => {
    const words = fold(q).split(/\s+/).filter(Boolean);
    return items
      .filter((i) => (!section || i.section === section) && (!onlyIdeas || i.fit >= 2) && words.every((w) => (/^\d+$/.test(w)
        ? i.code.startsWith(w)
        : fold(`${i.description} ${i.groupDescription} ${i.divisionDescription} ${i.terms.join(' ')} ${i.why ?? ''}`).includes(w))))
      .sort((a, b) => b.fit - a.fit
        || Number(a.suggestedProduct != null) - Number(b.suggestedProduct != null)
        || b.replied - a.replied
        || a.code.localeCompare(b.code));
  }, [items, q, section, onlyIdeas]);
  const shown = results.slice(0, 80);
  const toggle = (code: string) => onChange(selected.includes(code) ? selected.filter((c) => c !== code) : [...selected, code]);

  return (
    <div className="space-y-2">
      {selected.length > 0 && (
        <div className="rounded-lg border bg-slate-50 p-2 space-y-1.5">
          <div className="flex items-center justify-between gap-2 text-xs text-slate-500">
            <span>Elegidos ({selected.length}). A la derecha, lo que se escribe en Maps: se puede reescribir (con comas, varias búsquedas).</span>
            <button type="button" className="underline whitespace-nowrap" onClick={() => onChange([])}>sacar todos</button>
          </div>
          {selected.map((code) => {
            const it = byCode.get(code);
            return (
              <div key={code} className="flex flex-wrap items-center gap-2">
                <button type="button" onClick={() => toggle(code)} className="text-slate-400 hover:text-rose-600" title="Sacar">×</button>
                <span className="w-64 truncate text-xs" title={it?.description}>
                  <span className="font-mono text-slate-400">{code}</span> {it?.description}
                </span>
                <input className="input flex-1 min-w-[12rem] py-1 text-xs" value={overrides[code] ?? (it?.terms ?? []).join(', ')}
                  onChange={(e) => onOverride(code, e.target.value)} />
              </div>
            );
          })}
        </div>
      )}
      <div className="flex flex-wrap gap-2">
        <input className="input flex-1 min-w-[14rem]" placeholder="Buscar rubro: distribuidora, taller, feedlot, 4690…"
          value={q} onChange={(e) => setQ(e.target.value)} />
        <select className="input" value={section} onChange={(e) => setSection(e.target.value)}>
          <option value="">Todas las secciones</option>
          {sections.map(([s, d]) => <option key={s} value={s}>{s} · {sentence(d)}</option>)}
        </select>
        <label className="flex items-center gap-2 text-xs text-slate-600">
          <Switch on={onlyIdeas} onClick={() => setOnlyIdeas(!onlyIdeas)} /> solo ideas para EFCloud
        </label>
      </div>
      <div className="max-h-96 overflow-y-auto rounded-lg border divide-y">
        {shown.map((i) => (
          <label key={i.code} className={`flex items-start gap-2 px-2 py-1.5 ${i.terms.length ? 'cursor-pointer hover:bg-slate-50' : 'opacity-50'}`}>
            <input type="checkbox" className="mt-1" disabled={i.terms.length === 0}
              checked={selected.includes(i.code)} onChange={() => toggle(i.code)} />
            <div className="min-w-0">
              <div>
                <span className={`mr-1.5 rounded px-1.5 py-0.5 text-[10px] font-medium ${(FIT[i.fit] ?? FIT[1]).cls}`}>{(FIT[i.fit] ?? FIT[1]).label}</span>
                <span className="font-mono text-xs text-slate-400">{i.code}</span> {i.description}
              </div>
              {i.why && <div className="text-xs text-slate-700">{i.why}</div>}
              {i.contacted > 0 && (
                <div className="text-xs font-medium text-sky-700">
                  outbound: {i.contacted} contactados · {i.replied} contestaron ({Math.round((100 * i.replied) / i.contacted)}%)
                </div>
              )}
              <div className="text-xs text-slate-500">
                {i.terms.length > 0 ? <>se busca: {i.terms.join(', ')}</> : 'no hay qué buscar en Maps'}
                {i.suggestedProduct && (
                  <span className="ml-1.5 rounded bg-amber-100 px-1.5 py-0.5 text-[10px] font-medium text-amber-800">
                    ya hay app: {APP_NAMES[i.suggestedProduct] ?? i.suggestedProduct}
                  </span>
                )}
                {i.leads > 0 && <span className="ml-1.5 text-slate-400">· {i.leads} leads ya traídos</span>}
              </div>
            </div>
          </label>
        ))}
        {results.length > shown.length && (
          <div className="px-2 py-1.5 text-xs text-slate-400">{results.length - shown.length} más: afiná la búsqueda o elegí una sección.</div>
        )}
        {results.length === 0 && <div className="px-2 py-3 text-xs text-slate-400">Ningún rubro coincide.</div>}
      </div>
    </div>
  );
}

// ─── Piloto automático (EFCloud) ──────────────────────────────────────────────────────

type PilotSettings = {
  productKey: string; enabled: boolean; source: 'extension' | 'places'; dailySearches: number; perQuery: number; minFit: number;
  skipOtherApps: boolean; zones: string[]; fromHour: number; toHour: number; lastRunAt: string | null; lastNote: string | null; saved: boolean;
};
type PilotView = {
  settings: PilotSettings;
  status: { searchesToday: number; foundToday: number; waiting: number; dailyCap: number; minScore: number; requireWhatsapp: boolean; lines: number };
  next: { code: string; description: string; fit: number; zoneKey: string; zoneLabel: string; term: string } | null;
  rubros: {
    code: string; description: string | null; fit: number; searches: number; found: number; leads: number; reachable: number;
    contacted: number; replied: number; estimatedRate: number; lastSearch: string | null;
  }[];
  recent: {
    arcaCode: string | null; source: string; status: string; note: string | null; description: string | null; zone: string;
    term: string; found: number; created: number; duplicates: number; discarded: number; auto: boolean; createdAt: string;
  }[];
  learnedTotal: { contacted: number; replied: number };
  zones: { key: string; label: string }[];
  readers: Reader[];
};

/**
 * Piloto automático del outbound (Eric 30/11/2026: "que corra en automático, que se auto-mejore y que empiece a
 * enviar"; "primero busca y después califica"): busca solo en Places todos los días hasta el tope, eligiendo rubro
 * del nomenclador y ciudad por lo que viene rindiendo; el puntaje ordena y la línea outbound les escribe a los mejores.
 */
function PilotoAutomatico({ productKey }: { productKey: string }) {
  const qc = useQueryClient();
  const q = useQuery({
    queryKey: ['autopilot', productKey],
    queryFn: async () => (await api.get<PilotView>(`/outbound/autopilot/${productKey}`)).data,
    refetchInterval: 60_000,
  });
  const [form, setForm] = useState<PilotSettings | null>(null);
  useEffect(() => { if (q.data) setForm((f) => f ?? q.data.settings); }, [q.data]);

  const save = useMutation({
    mutationFn: async (f: PilotSettings) => (await api.put<PilotView>(`/outbound/autopilot/${productKey}`, f)).data,
    onSuccess: (v) => { qc.setQueryData(['autopilot', productKey], v); setForm(v.settings); toast.success('Piloto guardado'); },
    onError: (e: any) => toast.error(e?.response?.data?.error ?? 'No se pudo guardar'),
  });
  const run = useMutation({
    mutationFn: async () => (await api.post<{ note: string | null; view: PilotView }>(`/outbound/autopilot/${productKey}/run`)).data,
    onSuccess: (r) => {
      qc.setQueryData(['autopilot', productKey], r.view);
      toast(r.note ?? 'Listo', { duration: 6000 });
      qc.invalidateQueries({ queryKey: ['outbound-ranking'] });
      qc.invalidateQueries({ queryKey: ['arca-catalog'] });
    },
    onError: (e: any) => toast.error(e?.response?.data?.error ?? 'No se pudo buscar'),
  });

  if (!q.data || !form) return <section className="rounded-xl border bg-white p-4 text-sm text-slate-400">Cargando el piloto…</section>;
  const v = q.data;
  const st = v.status;
  const extension = form.source !== 'places';
  // La extensión que busca en Maps: la última que mandó latido (cada 2 min mientras la Mac está prendida).
  const reader = (v.readers ?? [])[0] as (Reader & { state: Reader['state'] & { mapsToday?: number; mapsStatus?: string | null; mapsBlockedUntil?: string | null } }) | undefined;
  const readerAlive = !!reader && Date.now() - new Date(reader.at).getTime() < 10 * 60_000;
  const num = (k: keyof PilotSettings, min: number, max: number) => (
    <input type="number" min={min} max={max} className="input w-20" value={form[k] as number}
      onChange={(e) => setForm({ ...form, [k]: Number(e.target.value) })} />
  );

  return (
    <section className="rounded-xl border bg-white p-4 space-y-3 text-sm">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="font-semibold">Piloto automático</div>
        <label className="flex items-center gap-2 text-slate-600">
          <Switch on={form.enabled} onClick={() => save.mutate({ ...form, enabled: !form.enabled })} />
          {form.enabled ? 'prendido' : 'apagado'}
        </label>
      </div>
      <p className="text-xs text-slate-500">
        Primero busca, después califica: todos los días hace hasta {form.dailySearches} búsquedas en Google Maps, eligiendo el rubro del
        nomenclador y la ciudad por lo que viene rindiendo (negocios con WhatsApp y respuestas a la línea) y probando ideas nuevas, sin
        repetir rubro × ciudad × término en 4 meses. {extension
          ? 'Las hace la extensión de Chrome de la Mac (gratis): abre la búsqueda en Maps, recorre la lista y lee la ficha de cada negocio.'
          : 'Las hace el servidor con la API de Google Places (paga por cada ficha).'} Los negocios se analizan y puntúan solos y la
        línea outbound de la app les escribe a los mejores.
      </p>
      {extension && (
        <div className={`rounded-md px-2 py-1 text-xs ${readerAlive ? 'bg-emerald-50 text-emerald-800' : 'bg-amber-50 text-amber-800'}`}>
          {readerAlive
            ? <>Extensión {reader!.account} prendida · último latido {ar(reader!.at)} · hoy {reader!.state.mapsToday ?? 0} búsquedas en Maps
                {reader!.state.mapsStatus ? <> · {reader!.state.mapsStatus}</> : null}
                {reader!.state.mapsBlockedUntil ? <> · Google pidió captcha: frenada hasta {ar(reader!.state.mapsBlockedUntil)}</> : null}</>
            : <>La extensión no da señales hace más de 10 minutos (Mac apagada o Chrome cerrado): mientras tanto no busca.</>}
        </div>
      )}

      <div className="grid gap-1 text-xs text-slate-700">
        <div>
          Esperando a la línea: <b>{st.waiting}</b> leads
          (listos o analizándose, puntaje ≥ {st.minScore}{st.requireWhatsapp ? ', WhatsApp verificado' : ''}) ·
          hoy <b>{st.searchesToday}/{form.dailySearches}</b> búsquedas ({st.foundToday} fichas de Places) ·{' '}
          {st.lines > 0 ? <>línea: {st.dailyCap} por día</> : <span className="text-amber-700">sin línea outbound de la app todavía: busca y califica, pero no manda</span>}
        </div>
        {form.lastNote && <div>Última pasada {ar(form.lastRunAt)}: {form.lastNote}</div>}
        {v.next && (
          <div>
            Próxima idea: <b>"{v.next.term}"</b> en {v.next.zoneLabel} · <span className="font-mono text-slate-400">{v.next.code}</span>{' '}
            {v.next.description} <span className={`rounded px-1.5 py-0.5 text-[10px] font-medium ${(FIT[v.next.fit] ?? FIT[1]).cls}`}>{(FIT[v.next.fit] ?? FIT[1]).label}</span>
          </div>
        )}
        <div>Aprendido: la línea le escribió a {v.learnedTotal.contacted} y contestaron {v.learnedTotal.replied}.</div>
      </div>

      <div className="flex flex-wrap items-center gap-x-5 gap-y-2">
        <label className="flex items-center gap-2">
          <span className="text-slate-600">Busca</span>
          <select className="input" value={form.source} onChange={(e) => setForm({ ...form, source: e.target.value as PilotSettings['source'] })}>
            <option value="extension">la extensión de Chrome (gratis)</option>
            <option value="places">el servidor con Google Places (pago)</option>
          </select>
        </label>
        <label className="flex items-center gap-2"><span className="text-slate-600">Búsquedas por día</span>{num('dailySearches', 0, extension ? 300 : 40)}</label>
        <label className="flex items-center gap-2"><span className="text-slate-600">Negocios por búsqueda</span>{num('perQuery', 1, extension ? 60 : 20)}</label>
        <label className="flex items-center gap-2">
          <span className="text-slate-600">Rubros</span>
          <select className="input" value={form.minFit} onChange={(e) => setForm({ ...form, minFit: Number(e.target.value) })}>
            <option value={3}>solo ideas fuertes</option>
            <option value={2}>ideas buenas y fuertes</option>
            <option value={1}>también las posibles</option>
          </select>
        </label>
        <label className="flex items-center gap-2 text-slate-600">
          <Switch on={form.skipOtherApps} onClick={() => setForm({ ...form, skipOtherApps: !form.skipOtherApps })} /> saltear rubros de otras apps
        </label>
        <label className="flex items-center gap-2">
          <span className="text-slate-600">Horario</span>{num('fromHour', 0, 23)}<span>a</span>{num('toHour', 1, 24)}<span className="text-slate-500">h</span>
        </label>
      </div>
      <div>
        <div className="text-slate-600 mb-1">Ciudades <span className="text-xs text-slate-400">(ninguna marcada = todas)</span></div>
        <div className="flex flex-wrap gap-1.5">
          {v.zones.map((z) => (
            <button key={z.key} type="button"
              onClick={() => setForm({ ...form, zones: form.zones.includes(z.key) ? form.zones.filter((x) => x !== z.key) : [...form.zones, z.key] })}
              className={`rounded-full border px-2.5 py-0.5 text-xs ${form.zones.includes(z.key) ? 'bg-slate-800 text-white' : 'bg-white'}`}>
              {z.label}
            </button>
          ))}
        </div>
      </div>
      <div className="flex flex-wrap gap-2">
        <button className="btn-primary" disabled={save.isPending} onClick={() => save.mutate(form)}>{save.isPending ? 'Guardando…' : 'Guardar'}</button>
        {!extension && (
          <button className="btn-secondary" disabled={run.isPending || !form.saved} onClick={() => run.mutate()}
            title={form.saved ? 'Hace una búsqueda ya con Places (respeta el tope del día)' : 'Primero guardá'}>
            {run.isPending ? 'Buscando…' : 'Buscar ahora'}
          </button>
        )}
      </div>

      {v.rubros.length > 0 && (
        <div className="overflow-x-auto rounded-lg border">
          <table className="w-full text-xs">
            <thead className="bg-slate-50 text-left text-slate-500">
              <tr>
                <th className="px-2 py-1.5">Rubro</th><th className="px-2 py-1.5">Búsquedas</th><th className="px-2 py-1.5">Leads</th>
                <th className="px-2 py-1.5">Con WhatsApp</th><th className="px-2 py-1.5">Contactados</th><th className="px-2 py-1.5">Contestaron</th>
                <th className="px-2 py-1.5">Tasa estimada</th>
              </tr>
            </thead>
            <tbody>
              {v.rubros.map((r) => (
                <tr key={r.code} className="border-t">
                  <td className="px-2 py-1.5 max-w-[22rem] truncate" title={r.description ?? ''}>
                    <span className="font-mono text-slate-400">{r.code}</span> {r.description}
                  </td>
                  <td className="px-2 py-1.5 tabular-nums">{r.searches}</td>
                  <td className="px-2 py-1.5 tabular-nums">{r.leads}</td>
                  <td className="px-2 py-1.5 tabular-nums">{r.reachable}</td>
                  <td className="px-2 py-1.5 tabular-nums">{r.contacted}</td>
                  <td className="px-2 py-1.5 tabular-nums">{r.replied}</td>
                  <td className="px-2 py-1.5 tabular-nums">{Math.round(r.estimatedRate * 100)}%</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}

      {v.recent.length > 0 && (
        <details>
          <summary className="cursor-pointer text-xs text-slate-500">Últimas búsquedas</summary>
          <div className="mt-1 space-y-0.5 text-xs text-slate-600">
            {v.recent.map((r, i) => (
              <div key={i}>
                {ar(r.createdAt)} · {r.auto ? (r.source === 'extension' ? 'extensión' : 'piloto (Places)') : 'a mano'} · "{r.term}" en {r.zone}
                {r.arcaCode && <> · <span className="font-mono text-slate-400">{r.arcaCode}</span></>}{' '}
                {r.status === 'pending' ? <span className="text-sky-700">→ buscando…</span>
                  : r.status === 'failed' ? <span className="text-rose-600">→ falló{r.note ? `: ${r.note}` : ''}</span>
                  : <>→ {r.created} nuevos de {r.found} ({r.duplicates} repetidos, {r.discarded} descartados)</>}
              </div>
            ))}
          </div>
        </details>
      )}
    </section>
  );
}

export function BuscarProspectos() {
  const qc = useQueryClient();
  const info = useInfo();
  const [productKey, setProductKey] = useState('turnospro');
  const [rubros, setRubros] = useState<string[]>([]);
  const [arcaCodes, setArcaCodes] = useState<string[]>([]);
  const [termOverrides, setTermOverrides] = useState<Record<string, string>>({});
  const [zones, setZones] = useState<string[]>([]);
  const [perQuery, setPerQuery] = useState(10);
  const [running, setRunning] = useState(false);
  const [progress, setProgress] = useState<{ done: number; total: number; now: string; totals: SearchResult } | null>(null);

  const isArca = ARCA_APPS.includes(productKey);
  const catalog = useQuery({
    queryKey: ['arca-catalog', productKey],
    queryFn: async () => (await api.get<ArcaItem[]>('/arca/catalog', { params: { product: productKey } })).data,
    enabled: isArca,
    staleTime: 60_000,
  });
  const arcaByCode = useMemo(() => new Map((catalog.data ?? []).map((i) => [i.code, i])), [catalog.data]);
  /** Lo que se busca en Maps para un código: lo reescrito (hasta 5, separado por comas) o lo del nomenclador. */
  const termsFor = (code: string) => {
    const o = termOverrides[code];
    return o !== undefined
      ? o.split(',').map((t) => t.trim()).filter((t) => t.length > 1).slice(0, 5)
      : arcaByCode.get(code)?.terms ?? [];
  };

  useEffect(() => {
    if (info.data && rubros.length === 0 && zones.length === 0) {
      setRubros(rubrosOf(info.data, productKey).map((r) => r.key));
      setZones(info.data.zones.filter((z) => z.group !== 'ciudad').map((z) => z.key));
    }
  }, [info.data]);
  // Cada app tiene sus rubros: al cambiar de app se marcan todos los de esa app.
  const changeProduct = (k: string) => { setProductKey(k); setRubros(rubrosOf(info.data, k).map((r) => r.key)); };

  const toggle = (list: string[], v: string) => (list.includes(v) ? list.filter((x) => x !== v) : [...list, v]);
  const terms = useMemo(
    () => (isArca
      ? arcaCodes.reduce((n, c) => n + termsFor(c).length, 0)
      : (info.data?.rubros ?? []).filter((r) => rubros.includes(r.key)).reduce((n, r) => n + r.searchTerms.length, 0)),
    [isArca, arcaCodes, arcaByCode, termOverrides, info.data, rubros],
  );
  const queries = terms * zones.length;

  async function run() {
    if (!info.data) return;
    // Un código con el término borrado no se busca.
    const picked = isArca ? arcaCodes.filter((c) => termsFor(c).length > 0) : rubros;
    const combos = picked.flatMap((r) => zones.map((z) => ({ r, z })));
    const totals: SearchResult = { queries: 0, found: 0, created: 0, duplicates: 0, discarded: 0 };
    setRunning(true);
    try {
      for (let i = 0; i < combos.length; i++) {
        const { r, z } = combos[i];
        const rubroName = isArca ? `${r} ${arcaByCode.get(r)?.description ?? ''}` : info.data.rubros.find((x) => x.key === r)?.label;
        const label = `${rubroName} en ${info.data.zones.find((x) => x.key === z)?.label}`;
        setProgress({ done: i, total: combos.length, now: label, totals: { ...totals } });
        try {
          const body = isArca
            ? { productKey, arcaCode: r, zone: z, perQuery, terms: termOverrides[r] !== undefined ? termsFor(r) : undefined }
            : { productKey, rubro: r, zone: z, perQuery };
          const res = (await api.post<SearchResult>('/outbound/search', body)).data;
          (Object.keys(totals) as (keyof SearchResult)[]).forEach((k) => { totals[k] += res[k]; });
        } catch (e: any) {
          toast.error(`${label}: ${e?.response?.data?.error ?? 'falló'}`);
        }
      }
      setProgress({ done: combos.length, total: combos.length, now: 'listo', totals });
      toast.success(`${totals.created} leads nuevos`);
      qc.invalidateQueries({ queryKey: ['outbound-ranking'] });
      qc.invalidateQueries({ queryKey: ['arca-catalog'] });
    } finally {
      setRunning(false);
    }
  }

  if (!info.data) return <div className="text-sm text-slate-400">Cargando…</div>;

  return (
    <div className="space-y-4 max-w-4xl">
      <div>
        <h1 className="text-xl md:text-2xl font-bold">Traer leads nuevos</h1>
        <p className="text-sm text-slate-500 mt-1">
          Busca en Google Places cada rubro en cada zona. Los nuevos entran reservados para la línea outbound (el reparto
          automático no los toca y no les sale la cadencia de siempre) y se puntúan solos. Los repetidos se saltean.
        </p>
      </div>

      {isArca && <PilotoAutomatico productKey={productKey} />}

      <section className="rounded-xl border bg-white p-4 space-y-4 text-sm">
        <label className="flex items-center gap-2">
          <span className="w-16 text-slate-600">App</span>
          <select className="input" value={productKey} onChange={(e) => changeProduct(e.target.value)}>
            {info.data.products.map((p) => <option key={p.productKey} value={p.productKey}>{p.displayName}</option>)}
          </select>
        </label>
        {isArca ? (
          <div>
            <div className="text-slate-600 mb-1">Rubros del nomenclador de ARCA</div>
            <p className="mb-2 text-xs text-slate-500">
              Cualquier actividad del CLAE F.883. Cada lead entra con ese código ARCA y se puntúa con él. Un negocio que ya
              está en otra app se saltea (no le llegan dos propuestas en frío). "Ya hay app" avisa que ese rubro lo cubre otra app.
            </p>
            {catalog.isLoading ? <div className="text-xs text-slate-400">Cargando el nomenclador…</div>
              : <ArcaPicker items={catalog.data ?? []} selected={arcaCodes} onChange={setArcaCodes}
                  overrides={termOverrides} onOverride={(code, v) => setTermOverrides({ ...termOverrides, [code]: v })} />}
          </div>
        ) : (
          <div>
            <div className="text-slate-600 mb-1">Rubros</div>
            <div className="flex flex-wrap gap-2">
              {rubrosOf(info.data, productKey).length === 0 && <span className="text-xs text-slate-500">Esa app todavía no tiene rubros para el outbound.</span>}
              {rubrosOf(info.data, productKey).map((r) => (
                <button key={r.key} type="button" onClick={() => setRubros(toggle(rubros, r.key))}
                  className={`rounded-full border px-3 py-1 ${rubros.includes(r.key) ? 'bg-slate-800 text-white' : 'bg-white'}`}
                  title={`Se busca: ${r.searchTerms.join(', ')}`}>
                  {r.label}
                </button>
              ))}
            </div>
          </div>
        )}
        {([['amba', 'Zonas (AMBA de plata)'], ['ciudad', 'Otras ciudades']] as const).map(([group, title]) => (
          <div key={group}>
            <div className="text-slate-600 mb-1">{title}</div>
            <div className="flex flex-wrap gap-2">
              {info.data.zones.filter((z) => (z.group ?? 'amba') === group).map((z) => (
                <button key={z.key} type="button" onClick={() => setZones(toggle(zones, z.key))}
                  className={`rounded-full border px-3 py-1 ${zones.includes(z.key) ? 'bg-slate-800 text-white' : 'bg-white'}`}>
                  {z.label}
                </button>
              ))}
            </div>
          </div>
        ))}
        <label className="flex items-center gap-2">
          <span className="text-slate-600">Resultados por búsqueda</span>
          <input type="number" min={1} max={20} className="input w-20" value={perQuery} onChange={(e) => setPerQuery(Number(e.target.value))} />
        </label>
        <div className="text-xs text-slate-500">
          {queries} búsquedas · hasta {queries * perQuery} fichas de detalle de Google (cada ficha es una consulta paga de Places).
        </div>
        <button className="btn-primary" disabled={running || queries === 0} onClick={run}>
          {running ? 'Buscando…' : `Buscar ${queries}`}
        </button>
        {progress && (
          <div className="space-y-1">
            <div className="h-2.5 rounded-full bg-slate-100 overflow-hidden">
              <div className="h-full bg-slate-800" style={{ width: `${(100 * progress.done) / Math.max(1, progress.total)}%` }} />
            </div>
            <div className="text-xs text-slate-500">
              {progress.done}/{progress.total} · {progress.now} · {progress.totals.created} nuevos, {progress.totals.duplicates} repetidos,{' '}
              {progress.totals.discarded} descartados (sin teléfono ni web, cerrados o mal puntuados)
            </div>
          </div>
        )}
      </section>
    </div>
  );
}

// ─── Línea outbound ───────────────────────────────────────────────────────────────────

export function LineaOutbound() {
  const qc = useQueryClient();
  const info = useInfo();
  const [qrFor, setQrFor] = useState<Line | null>(null);
  const [creating, setCreating] = useState(false);
  const [form, setForm] = useState({ label: '', productKey: 'turnospro', senderName: '' });

  async function create() {
    if (!form.label.trim()) return toast.error('Poné un nombre para el teléfono');
    if (!form.senderName.trim()) return toast.error('Poné con qué nombre se presenta');
    setCreating(true);
    try {
      const line = (await api.post<{ id: string }>('/phone-lines', {
        label: form.label.trim(), productKey: form.productKey, extraProductKeys: [], listenOnly: false, importHistory: false,
      })).data;
      const saved = (await api.put<Line>(`/outbound/lines/${line.id}`, {
        cap: 10, minScore: 50, rubros: rubrosOf(info.data, form.productKey).map((r) => r.key), senderName: form.senderName.trim(), template: null, paused: false,
        requireWhatsapp: true,
      })).data;
      qc.invalidateQueries({ queryKey: ['outbound'] });
      setForm({ ...form, label: '', senderName: '' });
      setQrFor(saved);
    } catch (e: any) {
      toast.error(e?.response?.data?.error ?? 'No se pudo crear');
    } finally {
      setCreating(false);
    }
  }

  if (!info.data) return <div className="text-sm text-slate-400">Cargando…</div>;

  return (
    <div className="space-y-6 max-w-5xl">
      <div>
        <h1 className="text-xl md:text-2xl font-bold">Línea outbound</h1>
        <p className="text-sm text-slate-500 mt-1">
          Escaneás el QR y la línea le escribe sola a los mejores del ranking, de a uno: lunes a viernes de 10 a 19 y
          sábados de 10 a 13, unos 30 minutos entre uno y otro. Tiene un <b>tope por día</b>: con 10 abre 10 charlas
          nuevas por día, todos los días. <b>Solo le escribe a los analizados a fondo</b>: web leída, Instagram leído por el
          lector de la Mac y WhatsApp verificado. Antes de cada envío verifica que el número tenga WhatsApp. Cuando contestan,
          el bot no se mete: le llega el pase a la persona de la app (con copia al maestro) y sigue ella. El que dice que
          no o que ya tiene sistema queda Perdido con una nota, sin aviso. Al que no contesta no se le insiste.
        </p>
      </div>

      <ReaderStatus readers={info.data.readers ?? []} />

      {(info.data.igDm ?? []).map((d) => {
        const paused = d.pausedUntil != null;
        return (
          <section key={d.productKey} className="rounded-xl border bg-white p-4 space-y-2 text-sm">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div className="font-semibold">DMs por Instagram · @{d.account ?? '—'}</div>
              <span className={`text-xs ${d.enabled && !paused ? 'text-emerald-700' : 'text-slate-500'}`}>
                {!d.enabled ? 'apagado' : paused ? `en pausa hasta ${ar(d.pausedUntil)} (${d.pausedReason ?? 'aviso de Instagram'})` : `prendido · de ${d.fromHour} a ${d.toHour} h`}
              </span>
            </div>
            <div className="h-3 rounded-full bg-slate-100 overflow-hidden">
              <div className="h-full bg-sky-600" style={{ width: `${(100 * d.sentToday) / Math.max(1, d.cap)}%` }} />
            </div>
            <div className="text-xs text-slate-500">
              {d.sentToday} de {d.cap} hoy · {d.sentTotal} en total · {d.queue} en cola (los mejores analizados; si ya les llegó
              el WhatsApp, el DM sale 20 h después) {d.lastSentAt && <>· último {ar(d.lastSentAt)}</>}
            </div>
            <div className="text-[11px] text-slate-400">
              Los manda la extensión de Chrome (el lector) en el perfil de Chrome logueado con @{d.account}: arranca sola con la Mac.
              Si contestan, le llega el pase a la persona de la app. Texto y horario: Apps → Automatizaciones → DMs por Instagram.
            </div>
          </section>
        );
      })}

      {info.data.lines.map((l) => <LineCard key={l.id} line={l} info={info.data!} onQr={() => setQrFor(l)} />)}

      <section className="rounded-xl border bg-white p-4 space-y-3 text-sm">
        <div className="font-semibold">Nueva línea outbound</div>
        <div className="grid gap-3 sm:grid-cols-3">
          <label className="space-y-1">
            <div className="text-slate-600">Nombre del teléfono</div>
            <input className="input w-full" placeholder="Celu outbound 1" value={form.label} onChange={(e) => setForm({ ...form, label: e.target.value })} />
          </label>
          <label className="space-y-1">
            <div className="text-slate-600">App</div>
            <select className="input w-full" value={form.productKey} onChange={(e) => setForm({ ...form, productKey: e.target.value })}>
              {info.data.products.map((p) => <option key={p.productKey} value={p.productKey}>{p.displayName}</option>)}
            </select>
          </label>
          <label className="space-y-1">
            <div className="text-slate-600">Se presenta como</div>
            <input className="input w-full" placeholder="mateo" value={form.senderName} onChange={(e) => setForm({ ...form, senderName: e.target.value })} />
          </label>
        </div>
        <button className="btn-primary" disabled={creating} onClick={create}>{creating ? 'Creando…' : 'Crear y mostrar QR'}</button>
        <div className="text-xs text-slate-500">Arranca con 10 por día, puntaje mínimo 50, todos los rubros de la app y solo WhatsApp verificado. Se cambia después.</div>
      </section>

      <ExistingPhoneToOutbound info={info.data} />

      {qrFor && (
        <QrConnectModal
          title={`Vincular ${qrFor.label}`}
          fetchUrl={`/phone-lines/${qrFor.id}/qr`}
          onClose={() => setQrFor(null)}
          onConnected={() => qc.invalidateQueries({ queryKey: ['outbound'] })}
        />
      )}
    </div>
  );
}

/**
 * Pasa a outbound un teléfono que ya está en SalesHub (por ejemplo la línea de la app, ya conectada): no hay que
 * escanear nada. Arranca igual que una línea nueva: 10 por día, puntaje mínimo 50, los rubros de su app.
 */
function ExistingPhoneToOutbound({ info }: { info: Info }) {
  const qc = useQueryClient();
  const phones = (info.otherLines ?? []).filter((l) => l.productKey && rubrosOf(info, l.productKey).length > 0);
  const [id, setId] = useState('');
  const [senderName, setSenderName] = useState('');
  const [saving, setSaving] = useState(false);
  if (phones.length === 0) return null;
  const chosen = phones.find((l) => l.id === id);
  const appName = (k: string | null) => info.products.find((p) => p.productKey === k)?.displayName ?? k ?? '';

  async function turnOn() {
    if (!chosen) return toast.error('Elegí el teléfono');
    setSaving(true);
    try {
      await api.put(`/outbound/lines/${chosen.id}`, {
        cap: 10, minScore: 50, rubros: rubrosOf(info, chosen.productKey).map((r) => r.key),
        senderName: senderName.trim() || null, template: null, paused: false, requireWhatsapp: true,
      });
      qc.invalidateQueries({ queryKey: ['outbound'] });
      setId('');
      toast.success(`${chosen.label} ya es línea outbound de ${appName(chosen.productKey)}`);
    } catch (e: any) {
      toast.error(e?.response?.data?.error ?? 'No se pudo prender');
    } finally {
      setSaving(false);
    }
  }

  return (
    <section className="rounded-xl border bg-white p-4 space-y-3 text-sm">
      <div className="font-semibold">Usar un teléfono que ya está cargado</div>
      <div className="grid gap-3 sm:grid-cols-3">
        <label className="space-y-1 sm:col-span-2">
          <div className="text-slate-600">Teléfono</div>
          <select className="input w-full" value={id} onChange={(e) => setId(e.target.value)}>
            <option value="">Elegí…</option>
            {phones.map((l) => (
              <option key={l.id} value={l.id}>
                {l.label} · {appName(l.productKey)} · {l.status === 'Connected' ? 'conectado' : 'sin conectar'}{l.listenOnly ? ' · solo escucha' : ''}
              </option>
            ))}
          </select>
        </label>
        <label className="space-y-1">
          <div className="text-slate-600">Se presenta como</div>
          <input className="input w-full" placeholder="el de la persona de la app" value={senderName} onChange={(e) => setSenderName(e.target.value)} />
        </label>
      </div>
      <button className="btn-primary" disabled={saving || !chosen} onClick={turnOn}>{saving ? 'Prendiendo…' : 'Prender outbound en este teléfono'}</button>
      <div className="text-xs text-slate-500">
        Empieza a escribir apenas haya leads de su app analizados a fondo. Si es la línea donde entran los anuncios de la app,
        los mensajes en frío salen del mismo número: un freno de WhatsApp la deja sin atender.
      </div>
    </section>
  );
}

function LineCard({ line, info, onQr }: { line: Line; info: Info; onQr: () => void }) {
  const qc = useQueryClient();
  const initial = () => ({
    cap: line.cap, minScore: line.minScore, rubros: line.rubros, senderName: line.senderName ?? '',
    template: line.template ?? info.defaultTemplates?.[line.productKey ?? ''] ?? info.defaultTemplate, followupTemplate: line.followupTemplate ?? '',
    paused: line.paused, requireWhatsapp: line.requireWhatsapp,
  });
  const [form, setForm] = useState(initial);
  const [preview, setPreview] = useState<{ leadId: string; name: string; score: number; message: string; followup: string | null }[] | null>(null);
  useEffect(() => { setForm(initial()); }, [line.id, line.cap, line.minScore, line.senderName, line.template, line.followupTemplate, line.paused, line.requireWhatsapp, line.rubros.join(',')]);

  const save = useMutation({
    mutationFn: async (f: typeof form) => (await api.put<Line>(`/outbound/lines/${line.id}`, f)).data,
    onSuccess: () => { toast.success('Guardado'); qc.invalidateQueries({ queryKey: ['outbound'] }); },
    onError: (e: any) => toast.error(e?.response?.data?.error ?? 'No se pudo guardar'),
  });

  async function loadPreview() {
    try { setPreview((await api.get(`/outbound/lines/${line.id}/preview`)).data); }
    catch (e: any) { toast.error(e?.response?.data?.error ?? 'No se pudo armar la vista previa'); }
  }

  const connected = line.status === 'Connected';
  const toggle = (v: string) => setForm({ ...form, rubros: form.rubros.includes(v) ? form.rubros.filter((x) => x !== v) : [...form.rubros, v] });
  const dirty = JSON.stringify(form) !== JSON.stringify(initial());

  return (
    <section className="rounded-xl border bg-white p-4 space-y-4 text-sm">
      <div className="flex flex-wrap items-start justify-between gap-3">
        <div>
          <div className="font-semibold">{line.label} <span className="font-normal text-slate-400">{line.phone ? `+${line.phone}` : 'sin vincular'}</span></div>
          <div className={`text-xs ${line.canSend ? 'text-emerald-600' : 'text-slate-500'}`}>
            {line.reason}{line.nextAt && !line.canSend && <> · próximo {ar(line.nextAt)}</>} · {line.eligible} leads en condiciones
          </div>
        </div>
        <div className="flex items-center gap-2">
          {!connected && <button className="btn-primary" onClick={onQr}>Escanear QR</button>}
          <label className="flex items-center gap-2 text-slate-600">
            <Switch on={!form.paused} onClick={() => setForm({ ...form, paused: !form.paused })} title="Pausar o reanudar" />
            {form.paused ? 'en pausa' : 'activa'}
          </label>
        </div>
      </div>

      <div>
        <div className="h-3 rounded-full bg-slate-100 overflow-hidden">
          <div className="h-full bg-slate-800" style={{ width: `${(100 * line.used) / Math.max(1, line.cap)}%` }} />
        </div>
        <div className="mt-1 text-xs text-slate-500">{line.used} de {line.cap} contactos hoy · {line.total} en total</div>
      </div>

      <div className="grid gap-3 sm:grid-cols-3">
        <label className="space-y-1">
          <div className="text-slate-600">Contactos nuevos por día</div>
          <input type="number" min={0} max={50} className="input w-full" value={form.cap} onChange={(e) => setForm({ ...form, cap: Number(e.target.value) })} />
        </label>
        <label className="space-y-1">
          <div className="text-slate-600">Puntaje mínimo</div>
          <input type="number" min={0} max={100} className="input w-full" value={form.minScore} onChange={(e) => setForm({ ...form, minScore: Number(e.target.value) })} />
        </label>
        <label className="space-y-1">
          <div className="text-slate-600">Se presenta como</div>
          <input className="input w-full" placeholder={line.senderNameEffective ?? 'nombre de pila'} value={form.senderName} onChange={(e) => setForm({ ...form, senderName: e.target.value })} />
        </label>
      </div>

      <div>
        <div className="text-slate-600 mb-1">Rubros a los que les escribe</div>
        <div className="flex flex-wrap gap-2">
          {rubrosOf(info, line.productKey).map((r) => (
            <button key={r.key} type="button" onClick={() => toggle(r.key)}
              className={`rounded-full border px-3 py-1 ${form.rubros.includes(r.key) ? 'bg-slate-800 text-white' : 'bg-white'}`}>
              {r.label}
            </button>
          ))}
        </div>
      </div>

      <label className="flex items-center gap-2 text-slate-600">
        <Switch on={form.requireWhatsapp} onClick={() => setForm({ ...form, requireWhatsapp: !form.requireWhatsapp })} />
        Solo a los que tienen verificado que toman turnos por WhatsApp (wa.me en su web o su Instagram)
      </label>

      <label className="block space-y-1">
        <div className="text-slate-600">Mensaje</div>
        <textarea className="input w-full font-mono text-xs" rows={4} value={form.template} onChange={(e) => setForm({ ...form, template: e.target.value })} />
        <div className="text-[11px] text-slate-400">
          {'{negocio}'} nombre del negocio (si es muy largo se saca "hablo con ...?") · {'{vendedor}'} · {'{app}'} · {'{rubros}'} "salones de uñas" ·
          {' {clientes}'} "tus clientas/pacientes" · {'{cobro}'} · {'{toman}'} · {'{visto}'} "vi su instagram" o "vi su pagina" · {'{link}'} la página de su rubro en la web de la app (o la home) · {'{que}'} (EFCloud) qué le armamos a su rubro ARCA,
          ej. "pedidos de clientes, listas de precios, stock, reparto y cuenta corriente". Sale sin tildes ni ¿.
        </div>
      </label>

      <label className="block space-y-1">
        <div className="text-slate-600">Segundo mensaje (sale solo cuando contesta)</div>
        <textarea className="input w-full font-mono text-xs" rows={3} placeholder="Vacío = sin segundo mensaje: te pasa la charla con la primera respuesta"
          value={form.followupTemplate} onChange={(e) => setForm({ ...form, followupTemplate: e.target.value })} />
        <div className="text-[11px] text-slate-400">
          Sale un minuto después de que deja de escribir. No sale si dice que no, que es otro número o que ya tiene sistema, ni si ya le
          escribiste a mano: ahí te pasa la charla directo. Si sale, te la pasa cuando contesta este. Mismos {'{placeholders}'} que el primero.
        </div>
      </label>

      <div className="flex flex-wrap gap-2">
        <button className="btn-primary" disabled={!dirty || save.isPending} onClick={() => save.mutate(form)}>Guardar</button>
        <button className="btn-secondary" onClick={loadPreview}>Ver a quién le escribe y qué</button>
        <Link to={`/leads?view=cola&line=${line.id}`} className="btn-secondary">Ver la cola entera y sacar ({line.eligible})</Link>
      </div>

      {preview && (
        <div className="space-y-2">
          {preview.length === 0 && <div className="text-xs text-slate-500">No hay leads con ese puntaje y esos rubros.</div>}
          {preview.map((p, i) => (
            <div key={p.leadId} className="rounded-lg border bg-slate-50 p-3">
              <div className="text-xs text-slate-500 mb-1">{i + 1}º · {p.name} · puntaje {p.score}</div>
              <div className="whitespace-pre-wrap">{p.message}</div>
              {p.followup && <div className="whitespace-pre-wrap mt-2 border-t pt-2 text-slate-600"><span className="text-xs text-slate-400">si contesta: </span>{p.followup}</div>}
            </div>
          ))}
        </div>
      )}

      {line.contacts.length > 0 && (
        <div className="overflow-x-auto">
          <table className="w-full text-xs">
            <thead className="text-left text-slate-500">
              <tr><th className="py-1 pr-3">Negocio</th><th className="py-1 pr-3">Puntaje</th><th className="py-1 pr-3">Enviado</th><th className="py-1 pr-3">Contestó</th><th className="py-1 pr-3">2º mensaje</th></tr>
            </thead>
            <tbody>
              {line.contacts.map((c) => (
                <tr key={c.leadId} className="border-t" title={c.message}>
                  <td className="py-1 pr-3"><Link to={`/leads/${c.leadId}`} className="hover:underline">{c.name}</Link></td>
                  <td className="py-1 pr-3">{c.score}</td>
                  <td className="py-1 pr-3">{c.status === 'failed' ? <span className="text-rose-600">falló{c.error ? `: ${c.error}` : ''}</span> : ar(c.sentAt ?? c.createdAt)}</td>
                  <td className="py-1 pr-3">{c.repliedAt ? <span className="text-emerald-700 font-medium">{ar(c.repliedAt)}</span> : '—'}</td>
                  <td className="py-1 pr-3">{c.followupSentAt ? ar(c.followupSentAt) : '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}

// ─── Cola outbound ────────────────────────────────────────────────────────────────────

type QueueRow = {
  leadId: string; name: string; city: string | null; address: string | null; rubro: string | null; score: number | null;
  rating: number | null; reviews: number | null; website: string | null; instagram: string | null; instagramFollowers: number | null;
  phone: string | null; phoneOrigin: string | null; bookingPlatform: string | null; mapsUrl: string; message: string; followup: string | null;
};

type Queue = {
  line: { id: string; label: string; productKey: string; cap: number; used: number; canSend: boolean; reason: string; nextAt: string | null };
  rows: QueueRow[];
  excluded: { leadId: string; name: string; city: string | null; instagram: string | null; updatedAt: string }[];
};

type ExcludeVars = { id: string; name: string; excluded: boolean };

/**
 * La cola de cada línea outbound (Eric 02/12/2026: "quiero ver el outbound list en un lado y poder sacar los que no me
 * parecen"): a quién le va a escribir, en el orden en que salen, con el mensaje de cada uno. "Sacar" le pone el tag
 * outbound-no: no le escribe ninguna línea de esa app. Los sacados quedan abajo para volver a meterlos.
 */
export function ColaOutbound() {
  const qc = useQueryClient();
  const info = useInfo();
  const [params, setParams] = useSearchParams();
  const [open, setOpen] = useState<string | null>(null);
  const [showExcluded, setShowExcluded] = useState(false);
  const lines = (info.data?.lines ?? []).filter((l) => l.productKey);
  const lineId = params.get('line') ?? lines[0]?.id ?? null;

  const q = useQuery({
    queryKey: ['outbound-queue', lineId],
    queryFn: async () => (await api.get<Queue>(`/outbound/lines/${lineId}/queue`)).data,
    enabled: !!lineId,
    refetchInterval: 60_000,
  });

  const exclude = useMutation({
    mutationFn: async (v: ExcludeVars) => (await api.post(`/outbound/leads/${v.id}/exclude`, { excluded: v.excluded })).data,
    onMutate: (v) => {
      // Sale de la lista al toque; el refetch trae la cola real.
      if (v.excluded) qc.setQueryData<Queue>(['outbound-queue', lineId], (d) => d && { ...d, rows: d.rows.filter((r) => r.leadId !== v.id) });
    },
    onSuccess: (_r, v) => {
      if (!v.excluded) { toast.success(`${v.name} vuelve a la cola`); return; }
      toast((t) => (
        <span>
          Sacado: <b>{v.name}</b>
          <button className="ml-3 underline" onClick={() => { toast.dismiss(t.id); undo(v.id, v.name); }}>deshacer</button>
        </span>
      ));
    },
    onError: () => toast.error('No se pudo cambiar'),
    onSettled: () => {
      qc.invalidateQueries({ queryKey: ['outbound-queue'] });
      qc.invalidateQueries({ queryKey: ['outbound'] });
      qc.invalidateQueries({ queryKey: ['outbound-ranking'] });
    },
  });

  function undo(id: string, name: string): void {
    exclude.mutate({ id, name, excluded: false });
  }

  function pick(id: string) {
    const sp = new URLSearchParams(params);
    sp.set('line', id);
    setParams(sp);
    setOpen(null);
  }

  if (!info.data) return <div className="text-sm text-slate-400">Cargando…</div>;
  if (lines.length === 0) return <div className="text-sm text-slate-500">No hay ninguna línea outbound. Se arma en la pestaña Línea outbound.</div>;

  const appName = (k: string | null) => info.data?.products.find((p) => p.productKey === k)?.displayName ?? k ?? '';
  const rubroLabel = (k: string | null) => info.data?.rubros.find((r) => r.key === k)?.label ?? k ?? '';
  const d = q.data;
  const left = d ? Math.max(0, d.line.cap - d.line.used) : 0;
  const goesToday = !!d && d.line.canSend && left > 0;
  const next = goesToday ? left : d?.line.cap ?? 0;

  return (
    <div className="space-y-4 max-w-6xl">
      <div>
        <h1 className="text-xl md:text-2xl font-bold">Cola outbound</h1>
        <p className="text-sm text-slate-500 mt-1">
          A quién le va a escribir cada línea, en el orden en que salen (de a uno y con el tope por día). Tocá una fila para
          ver el mensaje. <b>Sacar</b> lo saca del outbound de esa app: no le escribe ninguna línea. Si te equivocás, está
          abajo en "Sacados" para volver a meterlo.
        </p>
      </div>

      <div className="flex flex-wrap gap-2 text-sm">
        {lines.map((l) => (
          <button key={l.id} onClick={() => pick(l.id)}
            className={`rounded-full border px-3 py-1 ${l.id === lineId ? 'bg-slate-800 text-white' : 'bg-white'}`}>
            {l.label} <span className="opacity-60">{appName(l.productKey)} · {l.eligible}</span>
          </button>
        ))}
      </div>

      {d && (
        <div className="text-sm text-slate-600">
          <b>{d.rows.length}</b> en cola · hoy salieron {d.line.used} de {d.line.cap} ·{' '}
          <span className={d.line.canSend ? 'text-emerald-700' : ''}>{d.line.reason}</span>
          {d.line.nextAt && !d.line.canSend && <> · próximo {ar(d.line.nextAt)}</>}
        </div>
      )}

      <div className="rounded-xl border bg-white overflow-x-auto">
        <table className="w-full text-sm">
          <thead className="bg-slate-50 text-left text-xs text-slate-500">
            <tr>
              <th className="px-3 py-2">#</th>
              <th className="px-3 py-2">Negocio</th>
              <th className="px-3 py-2">Instagram</th>
              <th className="px-3 py-2">WhatsApp</th>
              <th className="px-3 py-2">Puntaje</th>
              <th className="px-3 py-2"></th>
            </tr>
          </thead>
          <tbody>
            {q.isLoading && <tr><td colSpan={6} className="px-3 py-6 text-center text-slate-400">Cargando…</td></tr>}
            {d?.rows.length === 0 && (
              <tr><td colSpan={6} className="px-3 py-6 text-center text-slate-400">
                No hay nadie en cola: entran a medida que el lector de la Mac lee sus Instagram.
              </td></tr>
            )}
            {d?.rows.map((r, i) => (
              <Fragment key={r.leadId}>
                <tr className="border-t cursor-pointer hover:bg-slate-50" onClick={() => setOpen(open === r.leadId ? null : r.leadId)}>
                  <td className="px-3 py-2 text-slate-400 tabular-nums whitespace-nowrap">
                    {i + 1}
                    {i < next && (
                      <span className="ml-1 rounded bg-emerald-100 px-1.5 py-0.5 text-[10px] font-medium text-emerald-800">
                        {goesToday ? 'hoy' : 'próximo'}
                      </span>
                    )}
                  </td>
                  <td className="px-3 py-2">
                    <Link to={`/leads/${r.leadId}`} className="font-medium hover:underline" onClick={(e) => e.stopPropagation()}>{r.name}</Link>
                    <div className="text-xs text-slate-500">
                      {[r.city, rubroLabel(r.rubro)].filter(Boolean).join(' · ')}
                      {r.reviews != null && r.reviews > 0 && <> · ★ {r.rating?.toFixed(1)} ({r.reviews})</>}
                      {r.bookingPlatform && <span className="text-rose-600"> · usa {r.bookingPlatform}</span>}
                    </div>
                  </td>
                  <td className="px-3 py-2 text-xs whitespace-nowrap">
                    {r.instagram
                      ? <a href={`https://instagram.com/${r.instagram}`} target="_blank" rel="noreferrer" className="text-sky-700 hover:underline"
                          onClick={(e) => e.stopPropagation()}>@{r.instagram}</a>
                      : '—'}
                    {r.instagramFollowers != null && <div className="text-slate-400">{r.instagramFollowers.toLocaleString('es-AR')} seguidores</div>}
                  </td>
                  <td className="px-3 py-2 text-xs whitespace-nowrap">
                    {r.phone ? `+${r.phone}` : '—'}
                    {r.phoneOrigin && <div className="text-slate-400">{ORIGIN[r.phoneOrigin] ?? r.phoneOrigin}</div>}
                  </td>
                  <td className="px-3 py-2"><ScoreBadge score={r.score} /></td>
                  <td className="px-3 py-2 text-right">
                    <button className="rounded-md border border-rose-200 px-2 py-1 text-xs text-rose-700 hover:bg-rose-50"
                      disabled={exclude.isPending}
                      onClick={(e) => { e.stopPropagation(); exclude.mutate({ id: r.leadId, name: r.name, excluded: true }); }}>
                      Sacar
                    </button>
                  </td>
                </tr>
                {open === r.leadId && (
                  <tr className="bg-slate-50">
                    <td></td>
                    <td colSpan={5} className="px-3 py-3 space-y-2">
                      <div className="whitespace-pre-wrap rounded-lg border bg-white p-3">{r.message}</div>
                      {r.followup && (
                        <div className="whitespace-pre-wrap rounded-lg border bg-white p-3 text-slate-600">
                          <span className="text-xs text-slate-400">si contesta: </span>{r.followup}
                        </div>
                      )}
                      <div className="text-xs text-slate-500 space-x-3">
                        {r.address && <span>{r.address}</span>}
                        <a href={r.mapsUrl} target="_blank" rel="noreferrer" className="text-sky-700 hover:underline">Maps</a>
                        {r.website && !r.website.includes('instagram.com/') && (
                          <a href={r.website} target="_blank" rel="noreferrer" className="text-sky-700 hover:underline">web</a>
                        )}
                      </div>
                    </td>
                  </tr>
                )}
              </Fragment>
            ))}
          </tbody>
        </table>
      </div>

      {d && d.excluded.length > 0 && (
        <div className="rounded-xl border bg-white p-4 text-sm space-y-2">
          <button className="font-medium text-slate-700 hover:underline" onClick={() => setShowExcluded(!showExcluded)}>
            {showExcluded ? '▾' : '▸'} Sacados de {appName(d.line.productKey)} ({d.excluded.length})
          </button>
          {showExcluded && (
            <ul className="divide-y">
              {d.excluded.map((x) => (
                <li key={x.leadId} className="flex items-center justify-between gap-3 py-1.5">
                  <span>
                    <Link to={`/leads/${x.leadId}`} className="hover:underline">{x.name}</Link>
                    <span className="text-xs text-slate-500">
                      {x.city && <> · {x.city}</>}{x.instagram && <> · @{x.instagram}</>} · {ar(x.updatedAt)}
                    </span>
                  </span>
                  <button className="text-xs text-slate-500 hover:text-slate-900 underline" disabled={exclude.isPending}
                    onClick={() => exclude.mutate({ id: x.leadId, name: x.name, excluded: false })}>
                    volver a meter
                  </button>
                </li>
              ))}
            </ul>
          )}
        </div>
      )}
    </div>
  );
}
