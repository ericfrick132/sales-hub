// Todos los mensajes que abrió la línea outbound (Eric 01/12/2026: "mostrá en el dashboard todos los outbounds que se
// están enviando"): arriba cada línea prendida (cuántos lleva hoy, por qué espera, a quién le toca), abajo uno por
// contacto, el último primero, con el estado y el texto que salió. Horas siempre en Argentina.
import { useState } from 'react';
import { Link } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { api } from '../lib/api';

interface NextLead { leadId: string; name: string; score: number }
interface LineNow {
  instanceName: string; label: string; productKey: string | null; phone: string | null;
  cap: number; used: number; canSend: boolean; reason: string; nextAt: string | null;
  /** El primero de la fila (si no tiene WhatsApp, al mandar se saltea). */
  next: NextLead | null;
  ready: number;
}
interface Send {
  /** line = nombre de la línea; null si la línea hoy es de otra app (mensaje de cuando era de la anterior). */
  id: string; leadId: string; name: string; productKey: string | null; line: string | null; phone: string | null;
  city: string | null; rubro: string | null; source: string; score: number;
  /** reserved = mandando / sent / failed. */
  status: string; createdAt: string; sentAt: string | null; repliedAt: string | null; message: string; error: string | null;
}
interface SendsResult { days: number; total: number; lines: LineNow[]; sends: Send[] }

const TZ = 'America/Argentina/Buenos_Aires';
const arDay = (d: Date) => d.toLocaleDateString('en-CA', { timeZone: TZ });
const hhmm = (iso: string) => new Date(iso).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hour12: false, timeZone: TZ });
/** "10:32" si es hoy, "mañana 10:00" o "lun 30 10:02" si no. */
const when = (iso: string) => {
  const d = new Date(iso);
  const now = new Date();
  if (arDay(d) === arDay(now)) return hhmm(iso);
  if (arDay(d) === arDay(new Date(now.getTime() + 86400000))) return `mañana ${hhmm(iso)}`;
  const wd = d.toLocaleDateString('es-AR', { weekday: 'short', day: 'numeric', timeZone: TZ }).replace('.', '').replace(',', '');
  return `${wd} ${hhmm(iso)}`;
};
const phoneLabel = (p: string | null) => (p ? `+${p.replace(/\D/g, '')}` : '—');

const PERIODS = [
  { days: 1, label: 'Hoy' },
  { days: 7, label: '7 días' },
  { days: 30, label: '30 días' },
];

type Filter = 'all' | 'sending' | 'sent' | 'replied' | 'failed';
const FILTERS: { key: Filter; label: string; match: (s: Send) => boolean }[] = [
  { key: 'all', label: 'Todos', match: () => true },
  { key: 'sending', label: 'Mandando', match: (s) => s.status === 'reserved' },
  { key: 'sent', label: 'Enviados', match: (s) => s.status === 'sent' },
  { key: 'replied', label: 'Contestaron', match: (s) => s.repliedAt != null },
  { key: 'failed', label: 'Fallaron', match: (s) => s.status === 'failed' },
];

export default function OutboundSendsCard({ colorOf, nameOf }: { colorOf: (k: string) => string; nameOf: (k: string) => string }) {
  const [days, setDays] = useState(7);
  const [filter, setFilter] = useState<Filter>('all');
  const { data } = useQuery({
    queryKey: ['dashboard-outbound-sends', days],
    queryFn: async () => (await api.get<SendsResult>('/dashboard/outbound-sends', { params: { days } })).data,
    refetchInterval: 30000,
  });
  const sends = data?.sends ?? [];
  const shown = sends.filter(FILTERS.find((f) => f.key === filter)!.match);

  return (
    <section className="card p-4">
      <div className="flex items-baseline justify-between gap-3 flex-wrap">
        <h2 className="text-[11px] uppercase tracking-wide text-slate-400">Mensajes outbound · lo que se está mandando</h2>
        <div className="flex items-center gap-3">
          <div className="flex gap-1">
            {PERIODS.map((p) => (
              <button key={p.days} type="button" onClick={() => setDays(p.days)}
                className={`px-2.5 py-0.5 text-[11px] font-medium rounded-full ${days === p.days ? 'bg-brand-600 text-white' : 'bg-slate-100 text-slate-600 hover:bg-slate-200'}`}>
                {p.label}
              </button>
            ))}
          </div>
          <Link to="/leads?view=outbound" className="text-[11px] text-brand-700 hover:underline shrink-0">Línea outbound →</Link>
        </div>
      </div>

      {!data && <p className="text-sm text-slate-400 mt-3">Cargando mensajes…</p>}

      {data && data.lines.length > 0 && (
        <ul className="mt-3 space-y-1.5">
          {data.lines.map((l) => <LineRow key={l.instanceName} line={l} color={l.productKey ? colorOf(l.productKey) : '#a3a29c'}
            appName={l.productKey ? nameOf(l.productKey) : 'Sin app'} />)}
        </ul>
      )}
      {data && data.lines.length === 0 && (
        <p className="text-sm text-slate-500 mt-3">No hay ninguna línea outbound prendida.</p>
      )}

      {data && (
        <div className="flex gap-1 mt-4 flex-wrap">
          {FILTERS.map((f) => {
            const n = sends.filter(f.match).length;
            if (f.key !== 'all' && n === 0) return null;
            return (
              <button key={f.key} type="button" onClick={() => setFilter(f.key)}
                className={`px-2.5 py-0.5 text-[11px] font-medium rounded-full ${filter === f.key ? 'bg-slate-800 text-white' : 'bg-slate-100 text-slate-600 hover:bg-slate-200'}`}>
                {f.label} <span className="tabular-nums">{n}</span>
              </button>
            );
          })}
        </div>
      )}

      {data && sends.length === 0 && (
        <p className="text-sm text-slate-400 mt-3">
          {days === 1 ? 'Hoy no salió ningún mensaje todavía.' : `No salió ningún mensaje en los últimos ${days} días.`}
        </p>
      )}
      {data && data.total > sends.length && (
        <p className="text-[11px] text-slate-400 mt-2">Se muestran los últimos {sends.length} de {data.total}.</p>
      )}

      {shown.length > 0 && (
        <div className="overflow-x-auto mt-2">
          <table className="w-full text-sm">
            <thead>
              <tr className="text-[11px] uppercase tracking-wide text-slate-400 border-b border-slate-100">
                <th className="py-1.5 pr-3 text-left font-medium">Hora</th>
                <th className="py-1.5 pr-3 text-left font-medium">Negocio</th>
                <th className="py-1.5 pr-3 text-left font-medium">Número</th>
                <th className="py-1.5 pr-3 text-right font-medium">Puntaje</th>
                <th className="py-1.5 pr-3 text-left font-medium">Estado</th>
                <th className="py-1.5 text-left font-medium">Mensaje</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-50">
              {shown.map((s) => <SendRow key={s.id} send={s} color={s.productKey ? colorOf(s.productKey) : '#a3a29c'}
                appName={s.productKey ? nameOf(s.productKey) : 'Sin app'} />)}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}

/** "● playcrew-eric · PlayCrew   3 de 10 hoy   Espaciando entre contactos · próximo 10:32 → Predio Nito (88)". */
function LineRow({ line, color, appName }: { line: LineNow; color: string; appName: string }) {
  const sending = line.reason.startsWith('Mandando');
  // "Lista para mandar" sin nadie en la fila no es "manda ahora": no tiene a quién.
  const idle = line.canSend && !line.next;
  const status = idle ? 'lista, pero no tiene a nadie para mandar' : line.canSend ? 'manda ahora' : line.reason;
  return (
    <li className="flex items-baseline gap-x-3 gap-y-0.5 flex-wrap text-sm">
      <span className="font-semibold">
        <span className="inline-block w-2 h-2 rounded-full mr-2 align-middle" style={{ background: color }} />
        {line.label}
        <span className="font-normal text-slate-500"> · {appName}</span>
      </span>
      <span className="tabular-nums text-slate-700"><b>{line.used}</b> de {line.cap} hoy</span>
      <span className={`text-xs ${idle ? 'text-amber-700 font-medium' : line.canSend || sending ? 'text-emerald-700 font-medium' : 'text-slate-500'}`}>
        {status}
        {!line.canSend && line.nextAt && <> · próximo <b className="tabular-nums text-slate-700">{when(line.nextAt)}</b></>}
        {line.next ? (
          <> → <Link to={`/conversations?lead=${line.next.leadId}`} className="text-slate-700 hover:underline">{line.next.name}</Link>
            <span className="tabular-nums text-slate-400"> ({line.next.score})</span></>
        ) : !idle && <> · no tiene a nadie listo</>}
      </span>
      <span className="text-[11px] text-slate-400 tabular-nums">{line.ready.toLocaleString('es-AR')} listos</span>
    </li>
  );
}

function SendRow({ send: s, color, appName }: { send: Send; color: string; appName: string }) {
  const [open, setOpen] = useState(false);
  const detail = [s.line, s.rubro, s.city, s.source].filter(Boolean).join(' · ');
  return (
    <tr className="align-top hover:bg-slate-50/60 cursor-pointer" onClick={() => setOpen((o) => !o)}>
      <td className="py-2 pr-3 whitespace-nowrap tabular-nums text-slate-600">{when(s.sentAt ?? s.createdAt)}</td>
      <td className="py-2 pr-3 min-w-[12rem]">
        <Link to={`/conversations?lead=${s.leadId}`} onClick={(e) => e.stopPropagation()} className="font-medium text-slate-900 hover:underline">
          {s.name}
        </Link>
        <div className="text-[11px] text-slate-500">
          <span className="inline-block w-1.5 h-1.5 rounded-full mr-1 align-middle" style={{ background: color }} />
          {appName}{detail && <> · {detail}</>}
        </div>
      </td>
      <td className="py-2 pr-3 whitespace-nowrap tabular-nums text-slate-600">{phoneLabel(s.phone)}</td>
      <td className="py-2 pr-3 text-right tabular-nums text-slate-700">{s.score}</td>
      <td className="py-2 pr-3 whitespace-nowrap"><StatusChip send={s} /></td>
      <td className="py-2 text-slate-600 min-w-[16rem]">
        <p className={open ? 'whitespace-pre-wrap' : 'line-clamp-1'}>{s.message || <span className="text-slate-400">(sin texto)</span>}</p>
        {open && s.error && <p className="text-[11px] text-red-600 mt-1">{s.error}</p>}
      </td>
    </tr>
  );
}

function StatusChip({ send: s }: { send: Send }) {
  const chip = 'inline-block px-2 py-0.5 rounded-full text-[11px] font-medium';
  if (s.repliedAt) return <span className={`${chip} bg-emerald-50 text-emerald-700`}>Contestó {when(s.repliedAt)}</span>;
  if (s.status === 'failed') return <span className={`${chip} bg-red-50 text-red-700`} title={s.error ?? undefined}>Falló</span>;
  if (s.status === 'reserved') return <span className={`${chip} bg-amber-50 text-amber-700`}>Mandando…</span>;
  return <span className={`${chip} bg-slate-100 text-slate-600`}>Enviado</span>;
}
