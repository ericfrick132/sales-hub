// CRM → Demos: cómo terminó cada demo y el recorrido del contacto, del anuncio al pago (GET /demos). Lo que el sistema
// pudo deducir del chat o de la cuenta ya viene marcado; el resto lo marca quien dio la demo. De acá salen "Vinieron"
// y los motivos de Marketing → Rendimiento de anuncios.
import { useMemo, useState } from 'react';
import { useSearchParams } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import clsx from 'clsx';
import { api } from '../lib/api';

type Outcome = 'vino' | 'no_vino' | 'reprogramo';
type Step = { kind: string; label: string; detail: string | null; at: string | null };
type Demo = {
  id: string; productKey: string; name: string | null; phone: string | null; at: string; past: boolean; fromAd: boolean; ad: string | null;
  outcome: Outcome | null; objection: string | null; note: string | null; by: string | null;
  account: string | null; paid: boolean; totalPaid: number; currency: string | null;
  lastReply: { text: string; at: string } | null; steps: Step[];
};
type Data = { objections: { key: string; label: string }[]; pending: number; rows: Demo[] };

const TZ = 'America/Argentina/Buenos_Aires';
const when = (iso: string) => new Date(iso).toLocaleString('es-AR', { timeZone: TZ, day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false });
const day = (iso: string) => new Date(iso).toLocaleDateString('es-AR', { timeZone: TZ, day: '2-digit', month: '2-digit' });
// Los pagos por transferencia se guardan sin hora (medianoche UTC): van solo con el día, si no salen el día anterior.
const stepWhen = (iso: string) => (/T00:00:00/.test(iso) ? `${iso.slice(8, 10)}/${iso.slice(5, 7)}` : when(iso));
const OUTCOMES: { key: Outcome; label: string; on: string }[] = [
  { key: 'vino', label: 'Vino', on: 'bg-emerald-600 text-white' },
  { key: 'no_vino', label: 'No vino', on: 'bg-red-600 text-white' },
  { key: 'reprogramo', label: 'Cambió el horario', on: 'bg-amber-500 text-white' },
];
const noName = (n: string | null) => !n || /^(lead|contacto whatsapp)$/i.test(n.trim());

export default function Demos() {
  const [params, setParams] = useSearchParams();
  const filter = params.get('ver') ?? 'pendientes';
  const [open, setOpen] = useState<string | null>(null);
  const qc = useQueryClient();
  const demos = useQuery({ queryKey: ['demos'], queryFn: async () => (await api.get<Data>('/demos?days=60')).data });
  const save = useMutation({
    mutationFn: async (v: { id: string; outcome: Outcome | null; objection?: string | null }) =>
      (await api.patch(`/demos/${v.id}`, { outcome: v.outcome, objection: v.objection ?? null })).data,
    onSuccess: () => qc.invalidateQueries({ queryKey: ['demos'] }),
  });

  const rows = demos.data?.rows ?? [];
  const past = rows.filter((r) => r.past);
  const shown = filter === 'todas' ? rows : filter === 'proximas' ? rows.filter((r) => !r.past).reverse() : past.filter((r) => !r.outcome);
  const came = past.filter((r) => r.outcome === 'vino');
  const reasons = useMemo(() => {
    const label = new Map((demos.data?.objections ?? []).map((o) => [o.key, o.label]));
    const n = new Map<string, number>();
    rows.forEach((r) => { if (r.objection && !r.paid) n.set(r.objection, (n.get(r.objection) ?? 0) + 1); });
    return [...n].sort((a, b) => b[1] - a[1]).map(([k, c]) => ({ label: label.get(k) ?? k, count: c }));
  }, [demos.data, rows]);
  const go = (v: string) => setParams((sp) => { const n = new URLSearchParams(sp); if (v === 'pendientes') n.delete('ver'); else n.set('ver', v); return n; }, { replace: true });

  if (demos.isLoading) return <div className="text-slate-500">Cargando…</div>;
  if (demos.isError) return <div className="text-sm text-red-700">No se pudieron cargar las demos.</div>;

  return (
    <div className="space-y-4">
      <div className="grid grid-cols-2 sm:grid-cols-5 gap-2">
        <Stat label="Sin resultado" value={demos.data?.pending ?? 0} />
        <Stat label="Vinieron" value={came.length} />
        <Stat label="No vinieron" value={past.filter((r) => r.outcome === 'no_vino').length} />
        <Stat label="Cambiaron el horario" value={past.filter((r) => r.outcome === 'reprogramo').length} />
        <Stat label="Pagaron" value={past.filter((r) => r.paid).length} />
      </div>
      {reasons.length > 0 && (
        <div className="card p-3 text-sm text-slate-700">
          <span className="text-slate-500">Por qué no compraron los que vinieron: </span>
          {reasons.map((r) => `${r.label} (${r.count})`).join(' · ')}
        </div>
      )}
      <div className="flex flex-wrap gap-1.5">
        {[['pendientes', `Sin resultado (${demos.data?.pending ?? 0})`], ['proximas', 'Próximas'], ['todas', 'Todas, 60 días']].map(([k, l]) => (
          <button key={k} type="button" onClick={() => go(k)}
            className={clsx('px-3 py-1 text-xs font-medium rounded-full', filter === k ? 'bg-slate-800 text-white' : 'bg-slate-100 text-slate-600 hover:bg-slate-200')}>{l}</button>
        ))}
      </div>

      {shown.length === 0 && (
        <div className="card p-6 text-sm text-slate-500 text-center">
          {filter === 'pendientes' ? 'No queda ninguna demo sin resultado.' : 'No hay demos para mostrar.'}
        </div>
      )}
      <div className="space-y-2">
        {shown.map((d) => (
          <div key={d.id} className="card p-3">
            <div className="flex flex-wrap items-start gap-x-4 gap-y-2">
              <div className="min-w-0 flex-1 basis-72">
                <div className="flex flex-wrap items-baseline gap-x-2">
                  <span className="font-medium text-slate-900">{d.account ?? (noName(d.name) ? 'Sin nombre' : d.name)}</span>
                  <a className="text-xs text-slate-500 hover:underline" href={`/leads/${d.id}`}>{d.phone ? `+${d.phone}` : 'sin teléfono'}</a>
                  {d.paid && <span className="text-xs font-medium text-emerald-700">Pagó {d.currency} {Math.round(d.totalPaid).toLocaleString('es-AR')}</span>}
                </div>
                <div className="text-xs text-slate-500">{when(d.at)} · {d.ad ?? 'Sin anuncio'}</div>
                {d.note && <div className="text-xs text-slate-600 mt-1">{d.note}{d.by === 'auto' ? ' (lo dedujo el sistema)' : ''}</div>}
                {!d.outcome && d.past && (
                  <div className="text-xs text-slate-600 mt-1">
                    {d.lastReply ? <>Lo último que escribió, el {day(d.lastReply.at)}: "{d.lastReply.text}"</> : 'Nunca contestó un mensaje.'}
                  </div>
                )}
              </div>
              {d.past && (
                <div className="flex flex-wrap items-center gap-1.5">
                  {OUTCOMES.map((o) => (
                    <button key={o.key} type="button" disabled={save.isPending} aria-pressed={d.outcome === o.key}
                      onClick={() => save.mutate({ id: d.id, outcome: d.outcome === o.key ? null : o.key })}
                      className={clsx('px-3 py-1.5 text-xs font-medium rounded-md', d.outcome === o.key ? o.on : 'bg-slate-100 text-slate-700 hover:bg-slate-200')}>{o.label}</button>
                  ))}
                  {d.outcome === 'vino' && !d.paid && (
                    <select value={d.objection ?? ''} disabled={save.isPending} aria-label="Por qué no compró"
                      onChange={(e) => save.mutate({ id: d.id, outcome: 'vino', objection: e.target.value || null })}
                      className="text-xs border border-slate-300 rounded-md px-2 py-1.5 bg-white">
                      <option value="">¿Por qué no compró?</option>
                      {demos.data?.objections.map((o) => <option key={o.key} value={o.key}>{o.label}</option>)}
                    </select>
                  )}
                </div>
              )}
              <button type="button" onClick={() => setOpen(open === d.id ? null : d.id)} aria-expanded={open === d.id}
                className="text-xs text-blue-700 hover:underline py-1.5">{open === d.id ? 'Cerrar' : 'Ver recorrido'}</button>
            </div>
            {open === d.id && (
              <ol className="mt-3 border-t border-slate-100 pt-3 space-y-2">
                {d.steps.map((s, i) => (
                  <li key={i} className="flex gap-3 text-sm">
                    <span className="w-24 shrink-0 text-xs text-slate-400 tabular-nums pt-0.5">{s.at ? stepWhen(s.at) : ''}</span>
                    <span className={clsx('min-w-0', s.kind === 'paid' ? 'text-emerald-700 font-medium' : 'text-slate-800')}>
                      {s.label}{s.detail && <span className="block text-xs text-slate-500 font-normal">{s.detail}</span>}
                    </span>
                  </li>
                ))}
              </ol>
            )}
          </div>
        ))}
      </div>
      {save.isError && <div className="text-sm text-red-700">No se pudo guardar. Probá de nuevo.</div>}
    </div>
  );
}

function Stat({ label, value }: { label: string; value: number }) {
  return (
    <div className="card p-3">
      <div className="text-xs text-slate-500">{label}</div>
      <div className="text-xl font-bold tabular-nums mt-0.5">{value}</div>
    </div>
  );
}
