// Dashboard → Visitas: todas las visitas grabadas de efcloud.tech (js/visitas.js del sitio). Arriba el embudo
// del formulario y dónde se van; abajo la lista, y al abrir una, la grabación con lo que fue haciendo.
// Datos: /web-sessions (ver WebSessionsController). Los filtros viven en la URL.
import { useEffect, useMemo, useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query';
import toast from 'react-hot-toast';
import clsx from 'clsx';
import type RrwebPlayer from 'rrweb-player';
import { api } from '../lib/api';

interface Row {
  id: string; startedAt: string; visitNumber: number; entryPath: string; paths: string[]; source: string | null; medium: string | null;
  campaign: string | null; clickIdType: string | null; referrer: string | null; device: string; viewportW: number; viewportH: number;
  visibleMs: number; maxScroll: number; clicks: number; step: number; lastField: string | null; filledFields: string[]; formErrors: number;
  isBot: boolean; leadId: string | null; leadName: string | null; bytes: number;
}
interface Summary {
  sessions: number; medianVisibleMs: number; medianScroll: number;
  funnel: { step: number; count: number }[];
  abandonedAt: { field: string; count: number; withErrors: number }[];
  devices: { key: string; count: number; done: number }[];
  campaigns: { source: string | null; campaign: string | null; count: number; touched: number; done: number }[];
  paths: { key: string; count: number }[];
  storageBytes: number; storageSessions: number;
}
type Detail = Record<string, unknown> | null;
interface Mark { at: string; path: string; name: string; detail: Detail }
interface Full {
  session: Row & { userAgent: string | null; language: string | null; timeZone: string | null; clickId: string | null };
  marks: Mark[]; others: { id: string; startedAt: string; step: number }[];
}
interface Heat { path: string; sessions: number; width: number; clicks: { x: number; y: number; text: string | null; el: string | null }[]; reach: { pct: number; count: number }[] }

const SITE = 'https://www.efcloud.tech';
// Las mismas que CAMPAIGNS de agendar/index.html: si se crea otra campaña de Google, sumarla en los dos lados.
const CAMPAIGNS: Record<string, string> = { '24680363987': 'Desarrollo de software', '24675626145': 'Sistema de gestión' };
const STEPS = ['No tocó el formulario', 'Tocó el formulario', 'Vio los horarios', 'Eligió un horario', 'Agendó o dejó sus datos'];
const STEP_TONE = ['bg-slate-100 text-slate-600', 'bg-amber-100 text-amber-800', 'bg-sky-100 text-sky-800', 'bg-sky-100 text-sky-800', 'bg-emerald-100 text-emerald-800'];
const FIELDS: Record<string, string> = { build: 'Qué querés construir', business: 'Empresa o web', stage: 'Etapa', name: 'Nombre', email: 'Mail', phone: 'WhatsApp' };
const PERIODS = [{ key: '1', label: 'Hoy' }, { key: '7', label: '7 días' }, { key: '30', label: '30 días' }, { key: '', label: 'Todo' }];

const field = (f: string | null) => (f ? FIELDS[f] ?? f : '');
const pageName = (p: string) => (p === '/' ? 'Inicio' : p);
const fmt = (iso: string) => new Date(iso).toLocaleString('es-AR', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', timeZone: 'America/Argentina/Buenos_Aires' });
const size = (b: number) => (b < 1024 * 1024 ? `${Math.round(b / 1024)} KB` : b < 1024 ** 3 ? `${(b / 1024 / 1024).toFixed(1)} MB` : `${(b / 1024 ** 3).toFixed(2)} GB`);
function dur(ms: number) {
  const s = Math.round(ms / 1000);
  return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min ${s % 60} s`;
}
function origin(r: { source: string | null; medium?: string | null; campaign: string | null; clickIdType?: string | null; referrer?: string | null }) {
  const camp = r.campaign ? CAMPAIGNS[r.campaign] ?? r.campaign : null;
  if (r.source === 'google' && (r.medium === undefined || r.medium === 'cpc')) return `Google Ads${camp ? ` · ${camp}` : ''}`;
  if (r.source) return `${r.source}${camp ? ` · ${camp}` : ''}`;
  if (r.referrer) { try { return new URL(r.referrer).hostname.replace(/^www\./, ''); } catch { return r.referrer; } }
  return 'Directo';
}
/** Medianoche de Argentina de hace n-1 días (1 = hoy). */
function since(days: string) {
  if (!days) return undefined;
  const today = new Date().toLocaleDateString('en-CA', { timeZone: 'America/Argentina/Buenos_Aires' });
  return new Date(new Date(`${today}T00:00:00-03:00`).getTime() - (Number(days) - 1) * 864e5).toISOString();
}

export default function Visitas() {
  const [params, setParams] = useSearchParams();
  const get = (k: string, def = '') => params.get(k) ?? def;
  const set = (k: string, v: string) => setParams((prev) => { const sp = new URLSearchParams(prev); sp.set(k, v); if (k !== 'visita') sp.delete('pag'); return sp; }, { replace: k !== 'visita' });
  const days = get('dias', '7');
  const from = useMemo(() => since(days), [days]);
  const page = Number(get('pag', '0'));
  const filters = {
    from, path: get('pagina') || undefined, device: get('equipo') || undefined, source: get('origen') || undefined,
    campaign: get('campana') || undefined, bots: get('bots') === '1',
  };
  const step = get('paso') || undefined;
  const open = get('visita');

  const summary = useQuery({
    queryKey: ['web-sessions-summary', filters], placeholderData: keepPreviousData, refetchInterval: 30000,
    queryFn: async () => (await api.get<Summary>('/web-sessions/summary', { params: filters })).data,
  });
  const list = useQuery({
    queryKey: ['web-sessions', filters, step, page], placeholderData: keepPreviousData, refetchInterval: 30000,
    queryFn: async () => (await api.get<{ total: number; rows: Row[] }>('/web-sessions', { params: { ...filters, step, skip: page * 50, take: 50 } })).data,
  });
  const s = summary.data, d = list.data;

  return (
    <div className="space-y-4">
      <div>
        <h1 className="text-xl font-bold mb-1">Visitas</h1>
        <p className="text-sm text-slate-500">
          Todas las visitas a efcloud.tech, grabadas y guardadas acá. El nombre, el mail y el teléfono se ven tapados.
          {s && <> Hay {s.storageSessions.toLocaleString('es-AR')} guardadas, que ocupan {size(s.storageBytes)}.</>}
        </p>
      </div>

      <div className="flex flex-wrap items-center gap-2">
        {PERIODS.map((p) => (
          <button key={p.key} type="button" onClick={() => set('dias', p.key)}
            className={clsx('px-3 py-1 text-xs font-medium rounded-full', days === p.key ? 'bg-brand-600 text-white' : 'bg-slate-100 text-slate-600 hover:bg-slate-200')}>{p.label}</button>
        ))}
        <select aria-label="Origen" className="input w-auto" value={get('origen')} onChange={(e) => set('origen', e.target.value)}>
          <option value="">Todos los orígenes</option><option value="google">Google Ads</option><option value="meta">Meta</option><option value="otros">Sin anuncio</option>
        </select>
        <select aria-label="Campaña" className="input w-auto" value={get('campana')} onChange={(e) => set('campana', e.target.value)}>
          <option value="">Todas las campañas</option>
          {Object.entries(CAMPAIGNS).map(([id, name]) => <option key={id} value={id}>{name}</option>)}
        </select>
        <select aria-label="Página" className="input w-auto" value={get('pagina')} onChange={(e) => set('pagina', e.target.value)}>
          <option value="">Todas las páginas</option>
          {s?.paths.map((p) => <option key={p.key} value={p.key}>{pageName(p.key)} ({p.count})</option>)}
        </select>
        <select aria-label="Dispositivo" className="input w-auto" value={get('equipo')} onChange={(e) => set('equipo', e.target.value)}>
          <option value="">Todos los dispositivos</option><option value="celular">Celular</option><option value="tablet">Tablet</option><option value="computadora">Computadora</option>
        </select>
        <label className="text-xs text-slate-600 flex items-center gap-1.5">
          <input type="checkbox" checked={filters.bots} onChange={(e) => set('bots', e.target.checked ? '1' : '')} /> Mostrar bots
        </label>
      </div>

      {(summary.isError || list.isError) && <div className="card p-6 text-sm text-rose-600">No se pudieron cargar las visitas.</div>}
      {s && <Funnel s={s} step={step} onStep={(k) => set('paso', step === k ? '' : k)} />}

      <details className="card p-4">
        <summary className="cursor-pointer font-medium text-sm">Mapa de calor</summary>
        <Heatmap filters={filters} paths={s?.paths ?? []} />
      </details>

      {step && <div className="text-sm text-slate-600">Mostrando las que quedaron en “{STEPS[Number(step)]}”. <button type="button" className="text-brand-700 hover:underline" onClick={() => set('paso', '')}>Ver todas</button></div>}
      {list.isLoading && <div className="text-sm text-slate-400">Cargando…</div>}
      {d && d.rows.length === 0 && <div className="card p-6 text-sm text-slate-500">No hay visitas con estos filtros.</div>}
      <div className="space-y-2">{d?.rows.map((r) => <VisitRow key={r.id} r={r} onOpen={() => set('visita', r.id)} />)}</div>
      {d && d.total > 50 && (
        <div className="flex items-center gap-3 text-sm">
          <button type="button" className="btn-secondary" disabled={page === 0} onClick={() => set2(setParams, page - 1)}>Anteriores</button>
          <span className="text-slate-500 tabular-nums">{page * 50 + 1} a {Math.min(d.total, (page + 1) * 50)} de {d.total.toLocaleString('es-AR')}</span>
          <button type="button" className="btn-secondary" disabled={(page + 1) * 50 >= d.total} onClick={() => set2(setParams, page + 1)}>Siguientes</button>
        </div>
      )}
      {open && <Session key={open} id={open} onOpen={(id) => set('visita', id)} onClose={() => setParams((prev) => { const sp = new URLSearchParams(prev); sp.delete('visita'); return sp; })} />}
    </div>
  );
}
function set2(setParams: ReturnType<typeof useSearchParams>[1], page: number) {
  setParams((prev) => { const sp = new URLSearchParams(prev); sp.set('pag', String(page)); return sp; });
}

function Funnel({ s, step, onStep }: { s: Summary; step?: string; onStep: (k: string) => void }) {
  const total = s.funnel[0]?.count ?? 0;
  const labels = ['Entraron a /agendar', ...STEPS.slice(1)];
  return (
    <div className="grid lg:grid-cols-3 gap-3">
      <div className="card p-4 lg:col-span-2">
        <div className="font-medium text-sm mb-3">Hasta dónde llegan</div>
        <div className="space-y-2">
          {s.funnel.map((f, i) => {
            const stay = f.count - (s.funnel[i + 1]?.count ?? 0);
            return (
              <div key={f.step} className="grid grid-cols-[150px_1fr_auto] items-center gap-3 text-sm">
                <span className="text-slate-600">{labels[i]}</span>
                <div className="h-5 rounded bg-slate-100 overflow-hidden"><div className="h-full bg-brand-600" style={{ width: `${total ? (f.count / total) * 100 : 0}%` }} /></div>
                <span className="tabular-nums text-right min-w-[110px]">
                  <b>{f.count}</b>
                  {i < 4 && stay > 0 && <button type="button" onClick={() => onStep(String(i))} className={clsx('ml-2 text-xs hover:underline', step === String(i) ? 'text-brand-700 font-semibold' : 'text-slate-500')}>{stay} se {stay === 1 ? 'quedó' : 'quedaron'} acá</button>}
                </span>
              </div>
            );
          })}
        </div>
        <div className="text-xs text-slate-500 mt-3">
          {s.sessions.toLocaleString('es-AR')} visitas en total. La mitad estuvo menos de {dur(s.medianVisibleMs)} y vio hasta el {s.medianScroll}% de la página.
        </div>
      </div>
      <div className="card p-4 text-sm space-y-4">
        <div>
          <div className="font-medium mb-1.5">Último campo antes de irse</div>
          {s.abandonedAt.length === 0 && <div className="text-slate-500">Nadie dejó el formulario por la mitad.</div>}
          {s.abandonedAt.map((a) => (
            <div key={a.field} className="flex justify-between gap-2"><span>{field(a.field) || 'Lo tocó y no completó nada'}</span><span className="tabular-nums text-slate-600">{a.count}{a.withErrors > 0 && ` (${a.withErrors} con error)`}</span></div>
          ))}
        </div>
        <div>
          <div className="font-medium mb-1.5">De dónde vienen</div>
          {s.campaigns.slice(0, 6).map((c) => (
            <div key={`${c.source}-${c.campaign}`} className="flex justify-between gap-2">
              <span className="truncate">{c.source ? origin({ source: c.source, campaign: c.campaign }) : 'Sin anuncio'}</span>
              <span className="tabular-nums text-slate-600 shrink-0">{c.count} · {c.done} agendó</span>
            </div>
          ))}
        </div>
      </div>
    </div>
  );
}

function VisitRow({ r, onOpen }: { r: Row; onOpen: () => void }) {
  return (
    <button type="button" onClick={onOpen} className="card p-3 w-full text-left flex flex-col md:flex-row md:items-center gap-2 md:gap-4 hover:border-brand-300">
      <div className="flex-1 min-w-0">
        <div className="flex flex-wrap items-center gap-2">
          <span className="font-medium tabular-nums">{fmt(r.startedAt)}</span>
          <span className="text-sm text-slate-600">{origin(r)}</span>
          <span className={clsx('text-[11px] rounded px-1.5 py-0.5', STEP_TONE[r.step])}>{r.paths.includes('/agendar') ? STEPS[r.step] : 'No entró a /agendar'}</span>
          {r.leadName && <span className="text-[11px] rounded px-1.5 py-0.5 bg-emerald-600 text-white">{r.leadName}</span>}
          {r.visitNumber > 1 && <span className="text-[11px] rounded px-1.5 py-0.5 bg-slate-100 text-slate-600">Visita n.º {r.visitNumber}</span>}
          {r.isBot && <span className="text-[11px] rounded px-1.5 py-0.5 bg-slate-200 text-slate-600">Bot</span>}
        </div>
        <div className="text-xs text-slate-500 mt-0.5">
          {[r.device, dur(r.visibleMs), `bajó al ${r.maxScroll}%`, `${r.clicks} clic${r.clicks === 1 ? '' : 's'}`, r.paths.map(pageName).join(' → ')].join(' · ')}
        </div>
        {(r.filledFields.length > 0 || r.formErrors > 0) && (
          <div className="text-xs text-slate-600 mt-0.5">
            {r.filledFields.length > 0 && <>Completó {r.filledFields.map(field).join(', ')}. </>}
            {r.formErrors > 0 && <span className="text-rose-700">Tuvo {r.formErrors} error{r.formErrors === 1 ? '' : 'es'} al enviar.</span>}
          </div>
        )}
      </div>
      <span className="text-sm text-brand-700 shrink-0">{r.bytes > 0 ? 'Ver grabación' : 'Se fue antes de grabar'}</span>
    </button>
  );
}

function Session({ id, onClose, onOpen }: { id: string; onClose: () => void; onOpen: (id: string) => void }) {
  const qc = useQueryClient();
  const box = useRef<HTMLDivElement>(null);
  const player = useRef<RrwebPlayer | null>(null);
  const [state, setState] = useState<'cargando' | 'lista' | 'vacia' | 'error'>('cargando');
  const [start, setStart] = useState(0);
  const full = useQuery({ queryKey: ['web-session', id], queryFn: async () => (await api.get<Full>(`/web-sessions/${id}`)).data });

  useEffect(() => {
    let alive = true;
    const target = box.current;
    (async () => {
      try {
        const [{ default: Player }, events] = await Promise.all([
          import('rrweb-player'), api.get<{ type: number; timestamp: number }[]>(`/web-sessions/${id}/events`).then((r) => r.data), import('rrweb-player/dist/style.css'),
        ]);
        if (!alive || !target) return;
        // Sin una foto inicial de la página (tipo 2) no hay nada para reproducir.
        if (events.length < 2 || !events.some((e) => e.type === 2)) { setState('vacia'); return; }
        events.sort((a, b) => a.timestamp - b.timestamp);
        target.innerHTML = '';
        setStart(events[0].timestamp);
        player.current = new Player({
          target,
          props: { events: events as never, width: target.clientWidth, height: Math.round(window.innerHeight * 0.62), autoPlay: true, skipInactive: true, speedOption: [1, 2, 4, 8], mouseTail: true,
            // En pausa las animaciones de entrada quedan congeladas al principio y el formulario no se vería.
            insertStyleRules: ['*, *::before, *::after { animation: none !important; transition: none !important; }'] },
        });
        setState('lista');
      } catch { if (alive) setState('error'); }
    })();
    return () => { alive = false; player.current?.pause(); player.current = null; if (target) target.innerHTML = ''; };
  }, [id]);
  useEffect(() => {
    const esc = (e: KeyboardEvent) => { if (e.key === 'Escape') onClose(); };
    window.addEventListener('keydown', esc);
    return () => window.removeEventListener('keydown', esc);
  }, [onClose]);

  const remove = async () => {
    if (!window.confirm('¿Borrar esta visita y su grabación? No se puede recuperar.')) return;
    try {
      await api.delete(`/web-sessions/${id}`);
      qc.invalidateQueries({ queryKey: ['web-sessions'] }); qc.invalidateQueries({ queryKey: ['web-sessions-summary'] });
      toast.success('Visita borrada'); onClose();
    } catch { toast.error('No se pudo borrar'); }
  };
  const s = full.data?.session;
  return (
    <div className="fixed inset-0 z-50 bg-black/50 flex items-center justify-center p-3" onClick={onClose}>
      <div role="dialog" aria-modal="true" aria-label="Grabación de la visita" className="bg-white rounded-xl shadow-xl w-full max-w-6xl max-h-[94vh] overflow-y-auto p-4 md:p-5 space-y-3" onClick={(e) => e.stopPropagation()}>
        <div className="flex items-start gap-3">
          <div className="flex-1 min-w-0">
            <h2 className="text-lg font-bold">{s ? `${fmt(s.startedAt)} · ${origin(s)}` : 'Visita'}</h2>
            {s && (
              <p className="text-sm text-slate-500">
                {[`${s.device} (${s.viewportW} × ${s.viewportH})`, dur(s.visibleMs), `bajó al ${s.maxScroll}%`, s.timeZone].filter(Boolean).join(' · ')}
                {s.leadId && <> · <Link className="text-brand-700 hover:underline" to={`/leads/${s.leadId}`}>{s.leadName ?? 'Ver lead'}</Link></>}
              </p>
            )}
          </div>
          <button type="button" className="btn-secondary text-sm" onClick={remove}>Borrar</button>
          <button type="button" className="btn-secondary text-sm" onClick={onClose}>Cerrar</button>
        </div>
        <div className="grid lg:grid-cols-[1fr_300px] gap-4">
          <div className="min-w-0">
            {state === 'cargando' && <div className="text-sm text-slate-400 p-6">Cargando la grabación…</div>}
            {state === 'vacia' && <div className="text-sm text-slate-500 p-6">Se fue antes de que empezara la grabación. Al costado está lo que se alcanzó a registrar.</div>}
            {state === 'error' && <div className="text-sm text-rose-600 p-6">No se pudo cargar la grabación.</div>}
            <div ref={box} className="w-full overflow-hidden" />
          </div>
          <div className="text-sm">
            <div className="font-medium mb-2">Qué hizo</div>
            <ol className="space-y-1.5 max-h-[62vh] overflow-y-auto pr-1">
              {full.data?.marks.map((m, i) => {
                const at = new Date(m.at).getTime(), t = Math.max(0, at - (start || new Date(full.data!.marks[0].at).getTime()));
                return (
                  <li key={i}>
                    <button type="button" disabled={state !== 'lista'} className="flex gap-2 text-left w-full enabled:hover:text-brand-700" onClick={() => player.current?.goto(t, true)}>
                      <span className="tabular-nums text-xs text-slate-400 pt-0.5 w-10 shrink-0">{Math.floor(t / 60000)}:{String(Math.floor(t / 1000) % 60).padStart(2, '0')}</span>
                      <span className={clsx('min-w-0 break-words', /^error/.test(m.name) && 'text-rose-700')}>{describe(m)}</span>
                    </button>
                  </li>
                );
              })}
            </ol>
            {full.data && full.data.others.length > 0 && (
              <div className="mt-4">
                <div className="font-medium mb-1">Otras visitas de la misma persona</div>
                {full.data.others.map((o) => <button key={o.id} type="button" className="block text-brand-700 hover:underline" onClick={() => onOpen(o.id)}>{fmt(o.startedAt)} · {STEPS[o.step]}</button>)}
              </div>
            )}
          </div>
        </div>
      </div>
    </div>
  );
}

function describe(m: Mark): string {
  const d = m.detail ?? {}, t = (k: string) => (d[k] === undefined || d[k] === null ? '' : String(d[k]));
  switch (m.name) {
    case 'pagina': return `Entró a ${pageName(m.path.replace(/\/$/, '') || '/')}`;
    case 'clic': return t('texto') ? `Clic en “${t('texto')}”` : `Clic en ${t('el') || 'la página'}`;
    case 'clics_repetidos': return `Hizo varios clics seguidos en ${t('el')}`;
    case 'bajo': return `Bajó al ${t('pct')}%`;
    case 'formulario': return `Tocó el formulario (${field(t('campo'))})`;
    case 'campo': return `${field(t('campo'))}: ${d.completo ? (t('valor') ? `eligió ${t('valor')}` : `completó ${t('largo')} letras`) : 'lo dejó vacío'}${d.ms ? ` en ${dur(Number(d.ms))}` : ''}`;
    case 'errores': return `Quiso avanzar y le faltaba ${Array.isArray(d.campos) ? d.campos.map((c) => field(String(c))).join(', ') : 'algo'}`;
    case 'horarios': return `Vio ${t('horarios')} horarios en ${t('dias')} días`;
    case 'sin_horarios': return 'No había horarios para mostrarle';
    case 'hora': return `Eligió ${t('horario') ? fmt(t('horario')) : 'un horario'}`;
    case 'volvio_al_formulario': return 'Volvió al formulario';
    case 'agendo': return `Agendó${t('horario') ? ` para el ${fmt(t('horario'))}` : ''}`;
    case 'pidio_contacto': return 'Dejó sus datos sin elegir horario';
    case 'error_envio': return `Error al enviar: ${t('texto') || t('estado')}`;
    case 'error_js': return `Error de la página: ${t('texto')}`;
    case 'whatsapp': return 'Abrió WhatsApp';
    case 'mail': return 'Abrió el mail';
    case 'telefono': return 'Tocó el teléfono';
    case 'se_fue': return 'Salió de la pestaña';
    case 'volvio': return 'Volvió a la pestaña';
    default: return m.name;
  }
}

/** Los clics sobre la página de hoy (sin sus scripts, así no cuenta como visita) y hasta dónde bajan. */
function Heatmap({ filters, paths }: { filters: { path?: string; device?: string }; paths: { key: string; count: number }[] }) {
  const [path, setPath] = useState(filters.path ?? '/agendar');
  const [device, setDevice] = useState(filters.device ?? 'celular');
  const frame = useRef<HTMLIFrameElement>(null);
  const [html, setHtml] = useState<string | null>(null);
  const [height, setHeight] = useState(900);
  const heat = useQuery({
    queryKey: ['web-sessions-heatmap', filters, path, device],
    queryFn: async () => (await api.get<Heat>('/web-sessions/heatmap', { params: { ...filters, path, device } })).data,
  });
  const width = heat.data?.width || (device === 'celular' ? 390 : device === 'tablet' ? 820 : 1280);

  useEffect(() => {
    let alive = true;
    setHtml(null);
    fetch(`${SITE}${path === '/' ? '/' : path === '/agendar' ? '/agendar/' : path}`).then((r) => (r.ok ? r.text() : Promise.reject())).then((t) => {
      if (!alive) return;
      const doc = new DOMParser().parseFromString(t, 'text/html');
      doc.querySelectorAll('script').forEach((x) => x.remove());
      doc.documentElement.classList.remove('js', 'no-js');
      const base = doc.createElement('base'); base.href = `${SITE}${path}${path === '/agendar' ? '/' : ''}`; doc.head.prepend(base);
      setHtml(`<!DOCTYPE html>${doc.documentElement.outerHTML}`);
    }).catch(() => { if (alive) setHtml(''); });
    return () => { alive = false; };
  }, [path]);
  const measure = () => { const h = frame.current?.contentDocument?.documentElement.scrollHeight; if (h) setHeight(h); };
  const scale = Math.min(1, 760 / width);
  const max = heat.data?.sessions || 1;

  return (
    <div className="mt-3 space-y-3">
      <div className="flex flex-wrap gap-2 items-center">
        <select aria-label="Página del mapa" className="input w-auto" value={path} onChange={(e) => setPath(e.target.value)}>
          {[...new Set(['/agendar', '/', ...paths.map((p) => p.key)])].map((p) => <option key={p} value={p}>{pageName(p)}</option>)}
        </select>
        <select aria-label="Dispositivo del mapa" className="input w-auto" value={device} onChange={(e) => setDevice(e.target.value)}>
          <option value="celular">Celular</option><option value="tablet">Tablet</option><option value="computadora">Computadora</option>
        </select>
        {heat.data && <span className="text-xs text-slate-500">{heat.data.clicks.length} clics de {heat.data.sessions} visitas</span>}
        {heat.isError && <span className="text-xs text-rose-600">No se pudo cargar el mapa.</span>}
      </div>
      <div className="flex gap-4 items-start overflow-x-auto">
        <div className="relative border border-slate-200 rounded overflow-hidden shrink-0" style={{ width: width * scale, height: height * scale }}>
          <div className="absolute top-0 left-0 origin-top-left" style={{ width, height, transform: `scale(${scale})` }}>
            {html ? <iframe ref={frame} title="Página" sandbox="allow-same-origin" srcDoc={html} onLoad={() => { measure(); setTimeout(measure, 1200); }} style={{ width, height, border: 0, pointerEvents: 'none' }} />
              : <div className="p-6 text-sm text-slate-500">{html === '' ? 'No se pudo cargar la página de fondo.' : 'Cargando la página…'}</div>}
            {heat.data?.clicks.map((c, i) => (
              <span key={i} title={c.text ?? c.el ?? ''} className="absolute rounded-full" style={{ left: c.x * width - 22, top: c.y * height - 22, width: 44, height: 44, background: 'radial-gradient(circle, rgba(239,68,68,.75) 0%, rgba(249,115,22,.4) 45%, rgba(249,115,22,0) 70%)' }} />
            ))}
          </div>
        </div>
        <div className="text-xs text-slate-600 shrink-0 relative" style={{ height: height * scale, width: 150 }}>
          {heat.data?.reach.map((r) => (
            <div key={r.pct} className="absolute left-0 right-0 border-b border-dashed border-slate-300 pb-0.5" style={{ bottom: `${100 - r.pct}%` }}>
              {Math.round((r.count / max) * 100)}% llegó hasta acá
            </div>
          ))}
        </div>
      </div>
    </div>
  );
}
