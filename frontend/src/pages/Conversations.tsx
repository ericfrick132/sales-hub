import { useEffect, useMemo, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { useQuery, useQueryClient, useMutation } from '@tanstack/react-query';
import { Link, useSearchParams } from 'react-router-dom';
import { api } from '../lib/api';
import toast from 'react-hot-toast';
import clsx from 'clsx';
import type { Product } from '../lib/types';
import { isAdmin, useAuthStore } from '../lib/auth';

type ListItem = {
  leadId: string;
  leadName: string;
  city?: string;
  productKey: string;
  status: string;
  sellerId?: string;
  sellerName?: string;
  deviceId?: string;
  deviceName?: string;
  lastMessageText?: string;
  lastDirection?: 'Outbound' | 'Inbound';
  lastTimestamp?: string;
  unreadCount: number;
  source: string;
  tags: string[];
  adTitle?: string | null;
  lastInboundAt?: string | null;
  windowExpiresAt?: string | null;
  closedAt?: string | null;
  botMutedAt?: string | null;
  pitchName?: string | null;
  pitchStep?: number | null;
  pitchSteps?: number | null;
  pitchActive: boolean;
  whatsappPhone?: string | null;
};

type SendLine = { instanceName: string; label: string; phone?: string | null; productKey?: string | null; sellerName?: string | null };

/** "5491169370050" → "+54 9 11 6937-0050" (si no es AR, tal cual). */
function formatPhone(p?: string | null): string {
  if (!p) return '';
  const d = p.replace(/\D/g, '');
  const m = d.match(/^549(\d{10})$/);
  if (!m) return p;
  // Área de 2 dígitos solo en CABA/AMBA (11); el resto, 3 (381, 351, 341…) que es lo más común.
  const area = m[1].startsWith('11') ? 2 : 3;
  const rest = m[1].slice(area);
  return `+54 9 ${m[1].slice(0, area)} ${rest.slice(0, rest.length - 4)}-${rest.slice(-4)}`;
}

type Device = { id: string; name: string; sellerId?: string; sellerName?: string; status: string };

type Message = {
  id: string;
  direction: 'Outbound' | 'Inbound';
  text: string;
  timestamp: string;
  status: string;
  isRead: boolean;
  /** Audio, imagen, video o documento con el archivo recuperable: muestra la flechita de reenviar. */
  canForward?: boolean;
  /** "image" | "video" | "document" si trae ese archivo; null en audios y textos. */
  mediaKind?: 'image' | 'video' | 'document' | null;
  /** Tamaño original de la imagen/video: reserva el lugar en el globo antes de bajarlo. */
  mediaWidth?: number | null;
  mediaHeight?: number | null;
};

type Thread = {
  leadId: string;
  leadName: string;
  whatsappPhone?: string;
  renderedInitialMessage?: string;
  productKey: string;
  status: string;
  sellerId?: string;
  sellerName?: string;
  aiSuggestedReply?: string;
  botMutedAt?: string | null;
  messages: Message[];
  source: string;
  tags: string[];
  adId?: string | null;
  adTitle?: string | null;
  adSourceUrl?: string | null;
  lastInboundAt?: string | null;
  windowExpiresAt?: string | null;
  closedAt?: string | null;
  createdAt: string;
  firstMessageAt?: string | null;
  messagesCount: number;
  lastActiveAt?: string | null;
  pitch?: { pitchId: string; name: string; stepIndex: number; stepsTotal: number; followupsSent: number; completed: boolean; gaveUp: boolean; nextStepDueAt?: string | null } | null;
  feedback: { id: string; rating: number; note?: string | null; ratedMessage?: string | null; sellerName?: string | null; createdAt: string }[];
  city?: string | null;
  score: number;
  /** Línea por la que sale la respuesta si no se elige otra en "Enviar por" (null = ninguna conectada). */
  sendLine?: string | null;
  sendViaInstagram?: boolean;
};

type WindowFilter = '' | '12h+' | '6-12h' | '<6h' | 'expired' | 'new';
const WINDOW_CHIPS: { key: WindowFilter; label: string; dot?: string }[] = [
  { key: '', label: 'Todas' },
  { key: '12h+', label: '12h+', dot: 'bg-emerald-500' },
  { key: '6-12h', label: '6-12h', dot: 'bg-amber-400' },
  { key: '<6h', label: '<6h', dot: 'bg-rose-500' },
  { key: 'expired', label: 'Vencidas', dot: 'bg-slate-300' },
  { key: 'new', label: 'Nuevas' }
];

const SOURCE_LABEL: Record<string, string> = {
  WhatsAppAd: 'Anuncio WhatsApp', WhatsAppInbound: 'Escribió solo', MetaLeadAd: 'Form de Meta', DemoSignup: 'Se registró en la app',
  ProductReengage: 'Re-enganche', ProductOnboarding: 'Onboarding app', GooglePlaces: 'Google Maps', ApifyGoogleMaps: 'Google Maps',
  InstagramScraper: 'Instagram', ManualWhatsApp: 'Manual', Remarketing: 'Remarketing', InstagramDm: 'DM de Instagram',
  Competencia: 'Competencia (llamada)', Listado: 'Listado de la competencia'
};

const AUDIO_EXT = /\.(opus|ogg|oga|mp3|m4a|aac|wav|amr|weba)$/i;
/** Audio por mime o por extensión (los .opus exportados de WhatsApp a veces llegan sin mime). */
function isAudioFile(f: File): boolean {
  return f.type.startsWith('audio/') || (!f.type.startsWith('video/') && !f.type.startsWith('image/') && AUDIO_EXT.test(f.name));
}

/** Cuánto queda de la ventana de 24 h. */
function windowInfo(lastInboundAt?: string | null): { label: string; dot: string; cls: string } {
  if (!lastInboundAt) return { label: 'sin mensajes del lead', dot: 'bg-slate-300', cls: 'text-slate-400' };
  const left = new Date(lastInboundAt).getTime() + 24 * 3600_000 - Date.now();
  if (left <= 0) return { label: 'ventana vencida', dot: 'bg-slate-300', cls: 'text-slate-400' };
  const h = Math.floor(left / 3600_000); const m = Math.floor((left % 3600_000) / 60_000);
  const label = `${h}h ${m.toString().padStart(2, '0')}m`;
  if (h >= 12) return { label, dot: 'bg-emerald-500', cls: 'text-emerald-700' };
  if (h >= 6) return { label, dot: 'bg-amber-400', cls: 'text-amber-700' };
  return { label, dot: 'bg-rose-500', cls: 'text-rose-700' };
}

export default function Conversations() {
  const qc = useQueryClient();
  const user = useAuthStore((s) => s.user);
  const admin = isAdmin(user);
  const [params, setParams] = useSearchParams();
  const selected = params.get('lead');
  const [reply, setReply] = useState('');
  const [hideSuggestionFor, setHideSuggestionFor] = useState<string | null>(null);
  // Prellenado del mini-form "Promover a FAQ" (pregunta = último inbound, respuesta = sugerencia IA).
  const [promoteDraft, setPromoteDraft] = useState<{ productKey: string; question: string; answer: string } | null>(null);
  const scrollRef = useRef<HTMLDivElement>(null);
  const replyRef = useRef<HTMLTextAreaElement>(null);
  const fileRef = useRef<HTMLInputElement>(null);
  const [attachment, setAttachment] = useState<File | null>(null);

  const [productFilter, setProductFilter] = useState('');
  const [deviceFilter, setDeviceFilter] = useState('');
  const [statusFilter, setStatusFilter] = useState('');
  const [days, setDays] = useState(30);
  const [windowFilter, setWindowFilter] = useState<WindowFilter>('');
  const [includeClosed, setIncludeClosed] = useState(false);
  const [tagFilter, setTagFilter] = useState('');
  const [search, setSearch] = useState('');
  const [searchDebounced, setSearchDebounced] = useState('');
  const [showNew, setShowNew] = useState(false);
  useEffect(() => {
    const t = setTimeout(() => setSearchDebounced(search.trim()), 300);
    return () => clearTimeout(t);
  }, [search]);
  const [showInfo, setShowInfo] = useState(true);
  // Mobile: los filtros van plegados (si no, tapan la lista) y la info del lead abre en una hoja aparte.
  const [filtersOpen, setFiltersOpen] = useState(false);
  const [infoSheet, setInfoSheet] = useState(false);
  const activeFilters = [productFilter, deviceFilter, statusFilter, days !== 30 ? 'p' : ''].filter(Boolean).length;
  const fromTs = useMemo(() => {
    if (!days) return undefined;
    return new Date(Date.now() - days * 86400_000).toISOString();
  }, [days]);

  const list = useQuery({
    queryKey: ['conversations', productFilter, deviceFilter, statusFilter, days, windowFilter, includeClosed, tagFilter, searchDebounced],
    queryFn: async () => (await api.get<ListItem[]>('/conversations', {
      params: {
        productKey: productFilter || undefined,
        deviceId: deviceFilter || undefined,
        status: statusFilter || undefined,
        // Buscando, se busca en todo el historial (sin el período).
        from: searchDebounced ? undefined : fromTs,
        q: searchDebounced || undefined,
        window: windowFilter || undefined,
        includeClosed: includeClosed || undefined,
        tag: tagFilter || undefined
      }
    })).data,
    refetchInterval: 15000
  });

  const productsQ = useQuery({
    queryKey: ['products-min'],
    queryFn: async () => (await api.get<Product[]>('/products')).data,
    staleTime: 5 * 60_000
  });

  const devicesQ = useQuery({
    queryKey: ['devices-for-conv-filter'],
    queryFn: async () => (await api.get<Device[]>('/devices')).data,
    staleTime: 60_000
  });

  const thread = useQuery({
    queryKey: ['conv-thread', selected],
    enabled: !!selected,
    queryFn: async () => (await api.get<Thread>(`/conversations/${selected}`)).data,
    refetchInterval: 10000
  });

  /** Celular que atiende el chat abierto (por la línea a la que está asignado). */
  const threadDevice = useMemo(() => {
    const sid = thread.data?.sellerId;
    if (!sid) return null;
    const dev = (devicesQ.data ?? []).find((d) => d.sellerId === sid);
    return dev?.name ?? (thread.data?.sellerName ? `${thread.data.sellerName} (sin celu)` : null);
  }, [thread.data?.sellerId, thread.data?.sellerName, devicesQ.data]);

  // Scrollea solo el hilo (scrollIntoView en mobile arrastraba la página entera).
  useEffect(() => {
    const el = scrollRef.current;
    if (el) el.scrollTop = el.scrollHeight;
  }, [thread.data?.messages.length, selected]);

  // El composer crece con el texto hasta ~6 líneas.
  useEffect(() => {
    const el = replyRef.current;
    if (!el) return;
    el.style.height = 'auto';
    el.style.height = `${Math.min(el.scrollHeight + el.offsetHeight - el.clientHeight, 160)}px`;
  }, [reply]);

  // "Enviar por": líneas conectadas que pueden mandar. '' = la automática (la del chat).
  const [sendVia, setSendVia] = useState('');
  useEffect(() => { setInfoSheet(false); setSendVia(''); }, [selected]);
  const sendLinesQ = useQuery({
    queryKey: ['conv-send-lines'],
    queryFn: async () => (await api.get<SendLine[]>('/conversations/lines')).data,
    staleTime: 30_000
  });
  const sendLines = sendLinesQ.data ?? [];
  const lineText = (l: SendLine) => (l.phone ? `${l.label} · ${formatPhone(l.phone)}` : l.label);
  const autoLine = sendLines.find((l) => l.instanceName === thread.data?.sendLine);
  const autoText = thread.data?.sendViaInstagram ? 'Instagram' : autoLine ? lineText(autoLine) : null;

  const sendMut = useMutation({
    mutationFn: async () => (await api.post(`/conversations/${selected}/reply`, { text: reply, instanceName: sendVia || null })).data,
    onSuccess: () => {
      setReply('');
      qc.invalidateQueries({ queryKey: ['conv-thread', selected] });
      qc.invalidateQueries({ queryKey: ['conversations'] });
      qc.invalidateQueries({ queryKey: ['unread-count'] });
    },
    onError: (err: any) => toast.error(err.response?.data?.error ?? 'No se pudo enviar')
  });

  // Imagen o video: el texto del input viaja como caption.
  const mediaMut = useMutation({
    mutationFn: async () => {
      const fd = new FormData();
      fd.append('file', attachment!);
      if (reply.trim()) fd.append('caption', reply.trim());
      if (sendVia) fd.append('instanceName', sendVia);
      return (await api.post(`/conversations/${selected}/reply-media`, fd)).data;
    },
    onSuccess: () => {
      setReply('');
      setAttachment(null);
      qc.invalidateQueries({ queryKey: ['conv-thread', selected] });
      qc.invalidateQueries({ queryKey: ['conversations'] });
    },
    onError: (err: any) => toast.error(err.response?.data?.error ?? 'No se pudo enviar el archivo')
  });

  const pickFile = (f: File | undefined) => {
    if (!f) return;
    if (!f.type.startsWith('image/') && !f.type.startsWith('video/') && !isAudioFile(f)) { toast.error('Solo imagenes, videos o audios'); return; }
    if (f.size > 16 * 1024 * 1024) { toast.error('WhatsApp acepta hasta 16 MB'); return; }
    setAttachment(f);
  };

  useEffect(() => { setAttachment(null); }, [selected]);

  // Preview del audio adjunto (para escucharlo antes de reenviarlo).
  const attachmentIsAudio = !!attachment && isAudioFile(attachment);
  const audioPreview = useMemo(() => (attachment && isAudioFile(attachment) ? URL.createObjectURL(attachment) : null), [attachment]);
  useEffect(() => () => { if (audioPreview) URL.revokeObjectURL(audioPreview); }, [audioPreview]);
  const [dragOver, setDragOver] = useState(false);
  // Reenviar como WhatsApp: la flechita (o "Seleccionar") abre el modo selección; se marcan
  // varios mensajes y la barra de abajo abre el modal "Reenviar a…".
  const [selecting, setSelecting] = useState(false);
  const [pickedIds, setPickedIds] = useState<string[]>([]);
  const [forwarding, setForwarding] = useState<Message[] | null>(null);
  const exitSelect = () => { setSelecting(false); setPickedIds([]); };
  useEffect(() => { setForwarding(null); exitSelect(); }, [selected]);
  useEffect(() => {
    if (!selecting) return;
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !forwarding) exitSelect(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [selecting, forwarding]);
  const togglePick = (m: Message) => {
    if (!isForwardable(m)) return;
    setPickedIds((p) => {
      if (p.includes(m.id)) return p.filter((x) => x !== m.id);
      if (p.length >= MAX_FORWARD_MSGS) { toast.error(`Hasta ${MAX_FORWARD_MSGS} mensajes por vez`); return p; }
      return [...p, m.id];
    });
  };
  const startSelect = (m?: Message) => { setSelecting(true); setPickedIds(m && isForwardable(m) ? [m.id] : []); };
  // Celu: mantener apretado un mensaje entra al modo selección (como WhatsApp).
  const pressTimer = useRef<number | null>(null);
  const cancelPress = () => { if (pressTimer.current) { window.clearTimeout(pressTimer.current); pressTimer.current = null; } };
  const longPress = (m: Message) => ({
    onTouchStart: () => {
      if (selecting || !isForwardable(m)) return;
      cancelPress();
      pressTimer.current = window.setTimeout(() => { pressTimer.current = null; startSelect(m); navigator.vibrate?.(15); }, 450);
    },
    onTouchEnd: cancelPress,
    onTouchMove: cancelPress,
    onContextMenu: (e: React.MouseEvent) => { if (window.matchMedia('(pointer: coarse)').matches) e.preventDefault(); }
  });

  const sending = sendMut.isPending || mediaMut.isPending;

  const clearSelected = () => setParams({});

  return (
    <div className="flex flex-col md:grid md:grid-cols-12 gap-4 h-[calc(100dvh-6.5rem)] md:h-[calc(100vh-8rem)]">
      {forwarding && selected && (
        <ForwardModal
          fromLeadId={selected}
          messages={forwarding}
          onClose={() => setForwarding(null)}
          onSent={() => {
            setForwarding(null);
            exitSelect();
            qc.invalidateQueries({ queryKey: ['conversations'] });
          }}
        />
      )}
      {showNew && (
        <NewConversationModal
          initialPhone={/\d{6,}/.test(searchDebounced.replace(/\D/g, '')) ? searchDebounced : ''}
          products={productsQ.data ?? []}
          onClose={() => setShowNew(false)}
          onStarted={(leadId) => {
            setShowNew(false);
            setSearch('');
            qc.invalidateQueries({ queryKey: ['conversations'] });
            setParams({ lead: leadId });
          }}
        />
      )}
      <div
        className={clsx(
          'md:col-span-4 card overflow-y-auto min-h-0',
          selected && showInfo ? 'lg:col-span-3' : '',
          selected ? 'hidden md:block' : 'flex-1 md:flex-none'
        )}>
        <div className={clsx(!filtersOpen && 'hidden md:block')}>
          <LineBots />
        </div>
        <div className="p-3 border-b border-slate-100 space-y-2">
          <div className="flex items-start justify-between gap-2">
            <div>
              <h2 className="font-semibold text-lg">Conversaciones</h2>
              <p className="text-xs text-slate-500 hidden sm:block">Leads que te respondieron o a los que ya escribiste.</p>
            </div>
            <button type="button" className="btn-primary text-sm shrink-0" onClick={() => setShowNew(true)}>
              + Nueva
            </button>
          </div>
          <div className="flex gap-2">
            <input
              className="input text-base md:text-sm w-full"
              type="search"
              placeholder="Buscar por numero o nombre…"
              value={search}
              onChange={(e) => setSearch(e.target.value)}
            />
            <button type="button" onClick={() => setFiltersOpen((v) => !v)}
              className={clsx('md:hidden shrink-0 rounded-md border px-3 text-sm',
                filtersOpen || activeFilters ? 'border-brand-300 bg-brand-50 text-brand-700' : 'border-slate-300 text-slate-600')}>
              Filtros{activeFilters ? ` (${activeFilters})` : ''}
            </button>
          </div>
          <div className={clsx('flex-wrap gap-2', filtersOpen ? 'flex' : 'hidden md:flex')}>
            <div className="flex-1 min-w-[120px]">
              <label className="text-[11px] text-slate-500 block">Producto</label>
              <select
                className="input text-sm w-full"
                value={productFilter}
                onChange={(e) => setProductFilter(e.target.value)}>
                <option value="">Todos</option>
                {(productsQ.data ?? []).map((p) => (
                  <option key={p.productKey} value={p.productKey}>{p.displayName}</option>
                ))}
              </select>
            </div>
            <div className="flex-1 min-w-[120px]">
              <label className="text-[11px] text-slate-500 block">Celular</label>
              <select
                className="input text-sm w-full"
                value={deviceFilter}
                onChange={(e) => setDeviceFilter(e.target.value)}>
                <option value="">Todos</option>
                {(devicesQ.data ?? []).map((d) => (
                  <option key={d.id} value={d.id}>{d.name}</option>
                ))}
              </select>
            </div>
            <div className="flex-1 min-w-[120px]">
              <label className="text-[11px] text-slate-500 block">Estado</label>
              <select
                className="input text-sm w-full"
                value={statusFilter}
                onChange={(e) => setStatusFilter(e.target.value)}>
                <option value="">Todos</option>
                <option value="Interested">Interesado</option>
                <option value="Replied">Respondió</option>
                <option value="DemoScheduled">Demo agendada</option>
                <option value="Closed">Ganado</option>
                <option value="Lost">Perdido</option>
                <option value="Sent">Enviado</option>
                <option value="Blocked">Bloqueado</option>
              </select>
            </div>
            <div className="flex-1 min-w-[120px]">
              <label className="text-[11px] text-slate-500 block">Período</label>
              <select
                className="input text-sm w-full"
                value={days}
                onChange={(e) => setDays(Number(e.target.value))}>
                <option value={0}>Sin límite</option>
                <option value={7}>7 días</option>
                <option value={30}>30 días</option>
                <option value={90}>90 días</option>
                <option value={365}>1 año</option>
              </select>
            </div>
          </div>
          <div className="flex flex-wrap items-center gap-1">
            {WINDOW_CHIPS.map((c) => (
              <button key={c.key} type="button"
                onClick={() => setWindowFilter(c.key)}
                title={c.key === '' ? 'Todas' : c.key === 'new' ? 'Leads creados en las últimas 24 h' : 'Tiempo que queda de la ventana de 24 h para responder'}
                className={clsx('text-xs md:text-[11px] px-2.5 py-1 md:px-2 md:py-0.5 rounded-full border flex items-center gap-1',
                  windowFilter === c.key ? 'bg-slate-800 text-white border-slate-800' : 'bg-white text-slate-600 border-slate-200 hover:bg-slate-50')}>
                {c.dot && <span className={clsx('inline-block w-1.5 h-1.5 rounded-full', c.dot)} />}{c.label}
              </button>
            ))}
            <button type="button" onClick={() => setTagFilter(tagFilter === 'para-mateo' ? '' : 'para-mateo')}
              title="Los que el bot pre-calificó y le pasó a una persona"
              className={clsx('text-xs md:text-[11px] px-2.5 py-1 md:px-2 md:py-0.5 rounded-full border',
                tagFilter === 'para-mateo' ? 'bg-slate-800 text-white border-slate-800' : 'bg-white text-slate-600 border-slate-200 hover:bg-slate-50')}>
              pasados a una persona
            </button>
            <label className="ml-auto text-[11px] text-slate-500 flex items-center gap-1">
              <input type="checkbox" checked={includeClosed} onChange={(e) => setIncludeClosed(e.target.checked)} /> ver cerradas
            </label>
          </div>
          {tagFilter && (
            <div className="text-[11px] text-slate-500">Filtrando por tag <b>#{tagFilter}</b> <button className="underline" onClick={() => setTagFilter('')}>quitar</button></div>
          )}
        </div>
        {list.isLoading && <div className="p-4 text-sm text-slate-500">Cargando…</div>}
        {list.data?.length === 0 && searchDebounced && (
          <div className="p-4 text-sm text-slate-500">
            No hay chats con "{searchDebounced}".{' '}
            <button type="button" className="underline" onClick={() => setShowNew(true)}>Iniciar una conversacion nueva</button>
          </div>
        )}
        {list.data?.length === 0 && !searchDebounced && (
          <div className="p-4 text-sm text-slate-500">
            Ninguna conversación todavía. Van a aparecer acá cuando los leads respondan a los mensajes que mandaste.
          </div>
        )}
        {(list.data ?? []).map((c) => (
          <button
            key={c.leadId}
            onClick={() => setParams({ lead: c.leadId })}
            className={clsx(
              'w-full text-left p-3 border-b border-slate-100 hover:bg-slate-50',
              selected === c.leadId && 'bg-brand-50'
            )}>
            <div className="flex justify-between items-start gap-2">
              <span className={clsx('inline-block w-2 h-2 rounded-full mt-1.5 shrink-0', windowInfo(c.lastInboundAt).dot)} title={`Ventana: ${windowInfo(c.lastInboundAt).label}`} />
              <div className="font-medium truncate flex-1 min-w-0">{c.leadName}</div>
              <StatusPill status={c.status} />
              {(c.deviceName || c.sellerName) && (
                <span
                  className="hidden sm:inline text-[11px] bg-brand-100 text-brand-700 rounded px-1.5 py-0.5 font-medium shrink-0"
                  title={c.deviceName ? `Celular: ${c.deviceName}` : `Sin celular asignado — línea de ${c.sellerName}`}>
                  {c.deviceName ?? `${c.sellerName} (sin celu)`}
                </span>
              )}
              {c.unreadCount > 0 && (
                <span className="badge bg-rose-500 text-white text-xs shrink-0">{c.unreadCount}</span>
              )}
            </div>
            {c.whatsappPhone && (
              <div className="text-[11px] text-slate-400 tabular-nums">{formatPhone(c.whatsappPhone)}</div>
            )}
            <div className="text-xs text-slate-500 truncate">
              {c.lastDirection === 'Outbound' ? (c.deviceName ? `${c.deviceName}: ` : 'Nosotros: ') : ''}
              {c.lastMessageText?.slice(0, 80) ?? '(sin mensajes)'}
            </div>
            <div className="text-xs text-slate-400 mt-0.5 flex gap-2 flex-wrap items-center">
              <span>{c.productKey}</span>
              {(c.deviceName || c.sellerName) && (
                <span className="sm:hidden text-[10px] bg-brand-100 text-brand-700 rounded px-1">{c.deviceName ?? `${c.sellerName} (sin celu)`}</span>
              )}
              {c.city && <span>· {c.city}</span>}
              {c.source === 'WhatsAppAd' && <span title={c.adTitle ?? 'Lead de anuncio'} className="text-[10px] bg-sky-50 text-sky-700 border border-sky-200 rounded px-1">📣 ad</span>}
              {c.pitchName && (
                <span title={c.pitchName} className={clsx('text-[10px] rounded px-1 border', c.pitchActive ? 'bg-violet-50 text-violet-700 border-violet-200' : 'bg-slate-50 text-slate-500 border-slate-200')}>
                  Pitch {c.pitchStep}/{c.pitchSteps}
                </span>
              )}
              {c.closedAt && <span className="text-[10px] bg-slate-100 text-slate-500 rounded px-1">cerrada</span>}
              {c.botMutedAt && <span title="El bot no le contesta: lo sigue una persona" className="text-[10px] bg-slate-100 text-slate-600 border border-slate-200 rounded px-1">bot pausado</span>}
              {c.tags?.slice(0, 3).map((t) => <span key={t} className="text-[10px] bg-amber-50 text-amber-700 border border-amber-200 rounded px-1">#{t}</span>)}
              <span className="ml-auto">{c.lastTimestamp ? new Date(c.lastTimestamp).toLocaleString('es-AR', { hour: '2-digit', minute: '2-digit', day: '2-digit', month: '2-digit' }) : ''}</span>
            </div>
          </button>
        ))}
      </div>

      <div
        onDragOver={(e) => { if (selected && thread.data && e.dataTransfer.types.includes('Files')) { e.preventDefault(); setDragOver(true); } }}
        onDragLeave={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) setDragOver(false); }}
        onDrop={(e) => {
          if (!selected || !thread.data) return;
          e.preventDefault();
          setDragOver(false);
          pickFile(e.dataTransfer.files?.[0]);
        }}
        className={clsx(
          'md:col-span-8 card flex flex-col overflow-hidden min-h-0',
          dragOver && 'ring-2 ring-brand-400',
          selected && showInfo ? 'lg:col-span-6' : '',
          selected
            ? 'fixed inset-x-0 top-0 h-[100dvh] z-40 rounded-none border-0 pt-[env(safe-area-inset-top)] md:static md:h-auto md:z-auto md:rounded-lg md:border md:pt-0'
            : 'hidden md:flex'
        )}>
        {!selected ? (
          <div className="flex-1 grid place-items-center text-slate-500">Seleccioná una conversación</div>
        ) : !thread.data ? (
          <div className="flex-1 grid place-items-center text-slate-500 text-center p-4">
            <div>
              {thread.isLoading ? 'Cargando…' : 'No se pudo abrir la conversación.'}
              <button type="button" onClick={clearSelected} className="md:hidden block mx-auto mt-3 btn-secondary">← Volver</button>
            </div>
          </div>
        ) : (
          <>
            <div className="px-2 py-2 md:p-3 border-b border-slate-100 flex items-center md:items-start gap-1.5 md:gap-2">
              <button
                type="button"
                onClick={clearSelected}
                aria-label="Volver a la lista"
                className="md:hidden shrink-0 w-9 h-9 grid place-items-center rounded-full text-xl text-slate-600 hover:bg-slate-100">
                ←
              </button>
              <div className="min-w-0 flex-1">
                <div className="font-semibold truncate flex items-center gap-2">
                  <span className="truncate">{thread.data.leadName}</span>
                  <StatusPill status={thread.data.status} />
                </div>
                <div className="text-xs text-slate-500 truncate">
                  {thread.data.productKey} · {formatPhone(thread.data.whatsappPhone) || '—'}
                  {threadDevice && <> · <span className="font-medium">{threadDevice}</span></>}
                </div>
              </div>
              <button
                type="button"
                title={thread.data.botMutedAt
                  ? 'Bot pausado (takeover humano). Click para reactivar — o mandá "+" desde el celu.'
                  : 'Bot respondiendo. Click para tomar control — o mandá "-" desde el celu.'}
                onClick={async () => {
                  await api.post(`/conversations/${thread.data!.leadId}/bot`, { enabled: !!thread.data!.botMutedAt });
                  qc.invalidateQueries({ queryKey: ['conv-thread', selected] });
                }}
                className={`text-xs md:text-[11px] px-2 py-1.5 md:py-1 rounded border shrink-0 ${thread.data.botMutedAt
                  ? 'border-amber-300 bg-amber-50 text-amber-700'
                  : 'border-emerald-300 bg-emerald-50 text-emerald-700'}`}>
                🤖<span className="hidden sm:inline"> {thread.data.botMutedAt ? 'pausado' : 'activo'}</span>
                <span className="sm:hidden"> {thread.data.botMutedAt ? 'off' : 'on'}</span>
              </button>
              <button
                type="button"
                title={thread.data.closedAt ? 'Reabrir conversación' : 'Cerrar conversación (se oculta del inbox hasta que el lead vuelva a escribir)'}
                onClick={async () => {
                  await api.post(`/conversations/${thread.data!.leadId}/${thread.data!.closedAt ? 'reopen' : 'close'}`);
                  qc.invalidateQueries({ queryKey: ['conv-thread', selected] });
                  qc.invalidateQueries({ queryKey: ['conversations'] });
                  toast.success(thread.data!.closedAt ? 'Conversación reabierta' : 'Conversación cerrada');
                }}
                className="text-xs md:text-[11px] px-2 py-1.5 md:py-1 rounded border border-slate-200 text-slate-600 hover:bg-slate-50 shrink-0">
                {thread.data.closedAt ? '↺' : '✕'}<span className="hidden sm:inline"> {thread.data.closedAt ? 'Reabrir' : 'Cerrar'}</span>
              </button>
              <button type="button" onClick={() => (selecting ? exitSelect() : startSelect())}
                title="Seleccionar mensajes para reenviar"
                className={clsx('text-xs md:text-[11px] px-2 py-1.5 md:py-1 rounded border shrink-0',
                  selecting ? 'border-brand-300 bg-brand-50 text-brand-700' : 'border-slate-200 text-slate-600 hover:bg-slate-50')}>
                ↪<span className="hidden sm:inline"> {selecting ? 'Cancelar' : 'Seleccionar'}</span>
              </button>
              <button type="button" onClick={() => setInfoSheet(true)} aria-label="Info del lead"
                className="lg:hidden text-xs px-2 py-1.5 md:py-1 rounded border border-slate-200 text-slate-600 hover:bg-slate-50 shrink-0">
                ⓘ<span className="hidden sm:inline"> Info</span>
              </button>
              <button type="button" onClick={() => setShowInfo((v) => !v)}
                className="hidden lg:block text-[11px] px-2 py-1 rounded border border-slate-200 text-slate-600 hover:bg-slate-50 shrink-0">
                {showInfo ? 'Ocultar info' : 'Info del lead'}
              </button>
            </div>
            <div ref={scrollRef} data-chat-scroll className="flex-1 overflow-y-auto overscroll-contain p-3 md:p-4 space-y-2 bg-slate-50">
              {thread.data.renderedInitialMessage && thread.data.messages.length === 0 && (
                <div className="text-center text-xs text-slate-400 mb-4">
                  Mensaje inicial sugerido (aún no enviado):
                  <div className="mt-2 bg-white border border-slate-200 rounded-lg p-3 text-left text-sm whitespace-pre-wrap max-w-sm mx-auto">
                    {thread.data.renderedInitialMessage}
                  </div>
                </div>
              )}
              {thread.data.messages.map((m) => {
                const fwd = isForwardable(m);
                const on = pickedIds.includes(m.id);
                const visual = m.mediaKind === 'image' || m.mediaKind === 'video';
                // "[imagen]" / "[video]" es el placeholder sin descripción: con la foto a la vista sobra.
                const showText = !visual || !m.text.startsWith('[');
                const arrow = !selecting && fwd && (
                  <ForwardArrow desktopOnly={!m.canForward} onClick={() => startSelect(m)} />
                );
                return (
                <div key={m.id}
                  {...longPress(m)}
                  onClick={selecting ? () => togglePick(m) : undefined}
                  className={clsx('group flex items-center gap-1.5',
                    m.direction === 'Outbound' ? 'justify-end' : 'justify-start',
                    selecting && (fwd ? 'cursor-pointer -mx-2 px-2 py-0.5 rounded-md' : 'opacity-50'),
                    selecting && on && 'bg-brand-100/70')}>
                  {selecting && (
                    <span className={clsx('w-5 h-5 rounded-full border-2 grid place-items-center shrink-0 text-[11px] text-white',
                      m.direction === 'Outbound' && 'mr-auto',
                      !fwd ? 'invisible' : on ? 'bg-emerald-500 border-emerald-500' : 'border-slate-300 bg-white')}>{on ? '✓' : ''}</span>
                  )}
                  {m.direction === 'Outbound' && arrow}
                  <div className={clsx(
                    'max-w-[85%] md:max-w-md rounded-lg text-[15px] md:text-sm whitespace-pre-wrap [overflow-wrap:anywhere]',
                    visual ? 'p-1' : 'px-3 py-2',
                    m.direction === 'Outbound' ? 'bg-brand-600 text-white' : 'bg-white border border-slate-200'
                  )}>
                    {visual && <ChatMedia leadId={thread.data.leadId} m={m} selecting={selecting} />}
                    {showText && (
                      <div className={clsx(visual && 'px-2 pt-1.5')}>
                        {m.mediaKind === 'document' && !m.text.startsWith('[') ? `${MEDIA_ICON.document} ` : ''}{m.text}
                      </div>
                    )}
                    <div className={clsx('text-xs mt-1', visual && 'px-2 pb-1', m.direction === 'Outbound' ? 'text-brand-100' : 'text-slate-400')}>
                      {new Date(m.timestamp).toLocaleString('es-AR', { hour: '2-digit', minute: '2-digit', day: '2-digit', month: '2-digit' })}
                      {m.direction === 'Outbound' && ` · ${m.status}`}
                    </div>
                  </div>
                  {m.direction === 'Inbound' && arrow}
                </div>
                );
              })}
            </div>
            {(() => {
              const replies = parseQuickReplies(
                productsQ.data?.find((p) => p.productKey === thread.data?.productKey)?.replyTemplates ?? []
              );
              const suggestion = thread.data?.aiSuggestedReply;
              if (selecting) {
                const msgs = thread.data!.messages.filter((m) => pickedIds.includes(m.id));
                return (
                  <div className="p-2 md:p-3 pb-[max(0.5rem,env(safe-area-inset-bottom))] md:pb-3 border-t border-slate-100 flex items-center gap-3">
                    <button type="button" onClick={exitSelect} aria-label="Cancelar selección"
                      className="w-10 h-10 grid place-items-center rounded-full text-slate-500 hover:bg-slate-100 shrink-0">✕</button>
                    <div className="flex-1 text-sm text-slate-700">
                      {msgs.length === 0 ? 'Tocá los mensajes que querés reenviar'
                        : msgs.length === 1 ? '1 seleccionado' : `${msgs.length} seleccionados`}
                    </div>
                    <button type="button" disabled={msgs.length === 0} onClick={() => setForwarding(msgs)}
                      title="Reenviar" aria-label="Reenviar"
                      className="w-11 h-11 shrink-0 rounded-full bg-emerald-500 hover:bg-emerald-600 text-white grid place-items-center shadow disabled:opacity-40">
                      <svg viewBox="0 0 24 24" className="w-5 h-5" fill="currentColor" aria-hidden="true">
                        <path d="M14 5.5v3.6C7.6 9.9 4.5 14.5 3.5 19.5c2.4-3.4 5.8-5 10.5-5v3.9l7-6.45-7-6.45z" />
                      </svg>
                    </button>
                  </div>
                );
              }
              return (
                <>
                  {suggestion && hideSuggestionFor !== selected && (
                    <div className="px-3 pt-2 border-t border-slate-100">
                      <div className="bg-amber-50 border border-amber-200 rounded-lg p-2.5 text-sm">
                        <div className="flex flex-wrap items-center justify-between gap-2 mb-1">
                          <span className="text-[11px] uppercase tracking-wide text-amber-700 font-medium">
                            💡 Sugerencia IA
                          </span>
                          <div className="flex flex-wrap gap-1.5">
                            <button
                              type="button"
                              onClick={() => { setReply(suggestion); setHideSuggestionFor(selected); }}
                              className="text-xs px-2 py-0.5 rounded bg-amber-600 text-white hover:bg-amber-700">
                              Usar
                            </button>
                            <button
                              type="button"
                              onClick={() => setHideSuggestionFor(selected)}
                              className="text-xs px-2 py-0.5 rounded border border-amber-300 text-amber-700 hover:bg-amber-100">
                              Descartar
                            </button>
                            {admin && (
                              <button
                                type="button"
                                title="Guardar pregunta + respuesta como FAQ canónica del producto: el bot de soporte la responde directo la próxima vez"
                                onClick={() => {
                                  const msgs = thread.data?.messages ?? [];
                                  const lastInbound = [...msgs].reverse().find((m) => m.direction === 'Inbound');
                                  setPromoteDraft({
                                    productKey: thread.data!.productKey,
                                    question: lastInbound?.text ?? '',
                                    answer: suggestion
                                  });
                                }}
                                className="text-xs px-2 py-0.5 rounded border border-amber-300 text-amber-700 hover:bg-amber-100">
                                Promover a FAQ
                              </button>
                            )}
                          </div>
                        </div>
                        <div className="text-slate-700 whitespace-pre-wrap max-h-28 md:max-h-none overflow-y-auto">{suggestion}</div>
                      </div>
                    </div>
                  )}
                  <QuickReplyBar replies={replies} onPick={(t) => setReply(t)} />
                  <div className="px-3 pt-2 flex items-center gap-2 text-xs text-slate-500">
                    <span className="shrink-0">Enviar por</span>
                    <select
                      className={clsx('min-w-0 flex-1 md:flex-none md:max-w-xs rounded border bg-white px-2 py-1 text-xs',
                        !sendVia && !autoText ? 'border-rose-300 text-rose-700' : 'border-slate-200 text-slate-700')}
                      value={sendVia}
                      onChange={(e) => setSendVia(e.target.value)}
                      disabled={sending}>
                      <option value="">{autoText ? `Automatico: ${autoText}` : 'Ninguna conectada: elegi una'}</option>
                      {sendLines.map((l) => (
                        <option key={l.instanceName} value={l.instanceName}>{lineText(l)}</option>
                      ))}
                    </select>
                  </div>
                  {attachment && (
                    <div className="px-3 pt-2 flex flex-wrap items-center gap-2 text-xs text-slate-600">
                      <span className="rounded bg-slate-100 px-2 py-1 truncate max-w-[70%]">
                        {attachmentIsAudio ? 'Audio' : attachment.type.startsWith('video/') ? 'Video' : 'Imagen'}: {attachment.name} ({(attachment.size / 1024 / 1024).toFixed(1)} MB)
                      </span>
                      <button type="button" className="text-slate-400 hover:text-slate-700" onClick={() => setAttachment(null)} disabled={sending}>
                        quitar
                      </button>
                      <span className="text-slate-400">
                        {attachmentIsAudio ? 'sale como nota de voz; el texto va en un mensaje aparte' : 'el texto va como descripcion'}
                      </span>
                      {audioPreview && <audio controls src={audioPreview} className="h-8 w-full max-w-xs" />}
                    </div>
                  )}
                  <form
                    className="p-2 md:p-3 pb-[max(0.5rem,env(safe-area-inset-bottom))] md:pb-3 border-t border-slate-100 flex items-end gap-2"
                    onSubmit={(e) => {
                      e.preventDefault();
                      if (sending) return;
                      if (attachment) mediaMut.mutate();
                      else if (reply.trim()) sendMut.mutate();
                    }}>
                    <input
                      ref={fileRef}
                      type="file"
                      accept="image/*,video/*,audio/*,.opus,.ogg,.m4a,.amr"
                      className="hidden"
                      onChange={(e) => { pickFile(e.target.files?.[0]); e.target.value = ''; }}
                    />
                    <button
                      type="button"
                      className="btn-secondary px-3 h-10 shrink-0"
                      title="Adjuntar imagen, video o audio"
                      onClick={() => fileRef.current?.click()}
                      disabled={sending}>
                      📎
                    </button>
                    <textarea
                      ref={replyRef}
                      rows={1}
                      className="input flex-1 resize-none text-base md:text-sm leading-snug"
                      onPaste={(e) => {
                        const f = Array.from(e.clipboardData.files)[0];
                        if (f) { e.preventDefault(); pickFile(f); }
                      }}
                      placeholder={attachment ? (attachmentIsAudio ? 'Mensaje aparte (opcional)…' : 'Descripcion (opcional)…') : replies.some(r => r.trigger)
                        ? `Escribí tu respuesta… (probá /${replies.find(r => r.trigger)!.trigger})`
                        : 'Escribí tu respuesta…'}
                      value={reply}
                      onChange={(e) => setReply(expandSlash(e.target.value, replies))}
                      onKeyDown={(e) => {
                        // Escritorio: Enter manda, Shift+Enter baja de línea. Celu: Enter baja de línea.
                        if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing
                          && !window.matchMedia('(pointer: coarse)').matches) {
                          e.preventDefault();
                          e.currentTarget.form?.requestSubmit();
                          return;
                        }
                        if (e.key === 'Tab') {
                          const expanded = expandSlash(reply + ' ', replies);
                          if (expanded !== reply + ' ') {
                            e.preventDefault();
                            setReply(expanded);
                          }
                        }
                      }}
                      disabled={sending}
                    />
                    <button className="btn-primary h-10 shrink-0" disabled={sending || (!reply.trim() && !attachment)}>
                      {sending ? '…' : 'Enviar'}
                    </button>
                  </form>
                </>
              );
            })()}
          </>
        )}
      </div>

      {selected && showInfo && thread.data && (
        <div className="hidden lg:block lg:col-span-3 card overflow-y-auto min-h-0">
          <LeadInfoPanel thread={thread.data} onTagClick={(t) => setTagFilter(t)} onChanged={() => {
            qc.invalidateQueries({ queryKey: ['conv-thread', selected] });
            qc.invalidateQueries({ queryKey: ['conversations'] });
          }} />
        </div>
      )}

      {selected && infoSheet && thread.data && (
        <div className="lg:hidden fixed inset-0 z-50 bg-white flex flex-col pt-[env(safe-area-inset-top)]">
          <div className="px-2 py-2 border-b border-slate-100 flex items-center gap-2">
            <button type="button" onClick={() => setInfoSheet(false)} aria-label="Volver al chat"
              className="w-9 h-9 grid place-items-center rounded-full text-xl text-slate-600 hover:bg-slate-100">←</button>
            <span className="font-semibold">Info del lead</span>
          </div>
          <div className="flex-1 overflow-y-auto pb-[env(safe-area-inset-bottom)]">
            <LeadInfoPanel thread={thread.data} onTagClick={(t) => { setTagFilter(t); setInfoSheet(false); setParams({}); }} onChanged={() => {
              qc.invalidateQueries({ queryKey: ['conv-thread', selected] });
              qc.invalidateQueries({ queryKey: ['conversations'] });
            }} />
          </div>
        </div>
      )}

      {promoteDraft && (
        <PromoteFaqModal draft={promoteDraft} onClose={() => setPromoteDraft(null)} />
      )}
    </div>
  );
}

/// Panel derecho estilo "Info del Lead": ventana de 24 h, tags, origen/anuncio, pitch,
/// actividad, rating 👍👎 + feedback (que entrena al agente) y accesos al CRM.
function LeadInfoPanel({ thread, onTagClick, onChanged }: { thread: Thread; onTagClick: (t: string) => void; onChanged: () => void }) {
  const [tagInput, setTagInput] = useState('');
  const [note, setNote] = useState('');
  const [rating, setRating] = useState<number>(0);
  const [saving, setSaving] = useState(false);
  const [, setTick] = useState(0);
  useEffect(() => { const id = setInterval(() => setTick((t) => t + 1), 30_000); return () => clearInterval(id); }, []);
  const win = windowInfo(thread.lastInboundAt);
  const fmt = (d?: string | null) => (d ? new Date(d).toLocaleString('es-AR', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' }) : '—');

  async function saveTags(tags: string[]) {
    try { await api.post(`/conversations/${thread.leadId}/tags`, { tags }); onChanged(); }
    catch (e: any) { toast.error(e.response?.data?.error ?? 'No se pudo guardar el tag'); }
  }
  async function sendFeedback(r: number) {
    if (r === 0 && !note.trim()) { toast.error('Poné un comentario o un pulgar'); return; }
    setSaving(true);
    try {
      await api.post(`/conversations/${thread.leadId}/feedback`, { rating: r, note: note.trim() || null });
      toast.success(note.trim() ? 'Feedback guardado — el agente lo va a tener en cuenta' : 'Calificación guardada');
      setNote(''); setRating(0); onChanged();
    } catch (e: any) { toast.error(e.response?.data?.error ?? 'No se pudo guardar'); }
    finally { setSaving(false); }
  }
  async function stopPitch() {
    try { await api.post(`/pitches/enrollments/${thread.leadId}/stop`); toast.success('Lead sacado del pitch'); onChanged(); }
    catch (e: any) { toast.error(e.response?.data?.error ?? 'No se pudo'); }
  }

  return (
    <div className="p-3 space-y-4 text-sm">
      <div>
        <div className="text-[11px] uppercase tracking-wide text-slate-400">Info del lead</div>
        <div className="font-semibold text-base truncate">{thread.leadName}</div>
        <div className="text-xs text-slate-500">{thread.whatsappPhone ?? '—'}{thread.city ? ` · ${thread.city}` : ''}</div>
        <Link to={`/leads/${thread.leadId}`} className="text-xs text-brand-700 hover:underline">Ver en CRM →</Link>
      </div>

      <div>
        <div className="text-[11px] uppercase tracking-wide text-slate-400">Ventana de respuesta</div>
        <div className={clsx('flex items-center gap-2 font-medium', win.cls)}>
          <span className={clsx('inline-block w-2 h-2 rounded-full', win.dot)} />{win.label}
        </div>
        <div className="text-[11px] text-slate-400">24 h desde el último mensaje del lead ({fmt(thread.lastInboundAt)})</div>
      </div>

      <div>
        <div className="text-[11px] uppercase tracking-wide text-slate-400">Tags</div>
        <div className="flex flex-wrap gap-1 mt-1">
          {thread.tags.length === 0 && <span className="text-xs text-slate-400">Sin tags</span>}
          {thread.tags.map((t) => (
            <span key={t} className="text-xs bg-amber-50 text-amber-700 border border-amber-200 rounded px-1.5 py-0.5 flex items-center gap-1">
              <button type="button" onClick={() => onTagClick(t)} title="Filtrar por este tag">#{t}</button>
              <button type="button" onClick={() => saveTags(thread.tags.filter((x) => x !== t))} title="Quitar">×</button>
            </span>
          ))}
        </div>
        <form className="flex gap-1 mt-1" onSubmit={(e) => { e.preventDefault(); if (tagInput.trim()) { saveTags([...thread.tags, tagInput.trim()]); setTagInput(''); } }}>
          <input className="input text-xs py-1 flex-1" placeholder="Agregar tag…" value={tagInput} onChange={(e) => setTagInput(e.target.value)} />
          <button className="btn-secondary text-xs" disabled={!tagInput.trim()}>+</button>
        </form>
      </div>

      <div className="space-y-1">
        <div className="text-[11px] uppercase tracking-wide text-slate-400">Origen</div>
        <div>{SOURCE_LABEL[thread.source] ?? thread.source}</div>
        {thread.adTitle && (
          <div className="text-xs text-slate-600">📣 {thread.adSourceUrl ? <a className="hover:underline" href={thread.adSourceUrl} target="_blank" rel="noreferrer">{thread.adTitle}</a> : thread.adTitle}</div>
        )}
        {thread.adId && !thread.adTitle && <div className="text-xs text-slate-500 font-mono">ad {thread.adId}</div>}
      </div>

      {thread.pitch && (
        <div className="space-y-1 bg-violet-50 border border-violet-200 rounded p-2">
          <div className="text-[11px] uppercase tracking-wide text-violet-600">Pitch</div>
          <div className="font-medium text-violet-800 truncate" title={thread.pitch.name}>{thread.pitch.name}</div>
          <div className="text-xs text-violet-700">
            Paso {thread.pitch.stepIndex}/{thread.pitch.stepsTotal} · {thread.pitch.followupsSent} follow-ups ·{' '}
            {thread.pitch.completed ? 'terminado' : thread.pitch.gaveUp ? 'sin respuesta' : thread.pitch.nextStepDueAt ? `próximo paso ${fmt(thread.pitch.nextStepDueAt)}` : 'esperando respuesta'}
          </div>
          {!thread.pitch.completed && !thread.pitch.gaveUp && (
            <button type="button" className="text-xs text-rose-600 hover:underline" onClick={stopPitch}>Sacar del pitch</button>
          )}
        </div>
      )}

      <div className="grid grid-cols-2 gap-2 text-xs">
        <div><div className="text-[11px] uppercase tracking-wide text-slate-400">Primer mensaje</div>{fmt(thread.firstMessageAt)}</div>
        <div><div className="text-[11px] uppercase tracking-wide text-slate-400">Mensajes</div>{thread.messagesCount}</div>
        <div><div className="text-[11px] uppercase tracking-wide text-slate-400">Última actividad</div>{fmt(thread.lastActiveAt)}</div>
        <div><div className="text-[11px] uppercase tracking-wide text-slate-400">Lead creado</div>{fmt(thread.createdAt)}</div>
      </div>

      <div className="space-y-2 border-t border-slate-100 pt-3">
        <div className="text-[11px] uppercase tracking-wide text-slate-400">Calificar conversación</div>
        <div className="flex gap-2">
          <button type="button" onClick={() => setRating(rating === 1 ? 0 : 1)}
            className={clsx('px-3 py-1 rounded border text-lg', rating === 1 ? 'bg-emerald-50 border-emerald-300' : 'border-slate-200 hover:bg-slate-50')}>👍</button>
          <button type="button" onClick={() => setRating(rating === -1 ? 0 : -1)}
            className={clsx('px-3 py-1 rounded border text-lg', rating === -1 ? 'bg-rose-50 border-rose-300' : 'border-slate-200 hover:bg-slate-50')}>👎</button>
        </div>
        <textarea className="input text-xs min-h-[64px]" placeholder="Feedback… (ej: 'no mandes el precio antes de preguntar cuántos clientes tiene'). El agente lo usa en las próximas respuestas de este producto."
          value={note} onChange={(e) => setNote(e.target.value)} />
        <button type="button" className="btn-primary text-xs w-full" disabled={saving || (rating === 0 && !note.trim())} onClick={() => sendFeedback(rating)}>
          {saving ? 'Guardando…' : '💾 Guardar feedback'}
        </button>
        {thread.feedback.length > 0 && (
          <div className="space-y-1">
            {thread.feedback.map((f) => (
              <div key={f.id} className="text-xs bg-slate-50 border border-slate-100 rounded p-1.5">
                <span>{f.rating > 0 ? '👍' : f.rating < 0 ? '👎' : '📝'}</span> {f.note ?? <span className="text-slate-400">sin nota</span>}
                <div className="text-[10px] text-slate-400">{f.sellerName ?? ''} · {fmt(f.createdAt)}</div>
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}

/// Mini-form para promover una respuesta aprobada a FAQ canónica del producto.
/// POST /support/faqs/promote — después se administra desde /soporte (tab FAQs).
const MAX_FORWARD_MSGS = 20;
const MEDIA_ICON = { image: '📷', video: '🎥', document: '📄' } as const;

/** Se puede reenviar: audio con su archivo (canForward) o texto que no es un placeholder de media ni una transcripción. */
function isForwardable(m: Message): boolean {
  return !!m.canForward || (!!m.text?.trim() && !m.text.startsWith('[') && !m.text.startsWith('🎤'));
}

/** "2 audios y 1 mensaje" (o el texto/la transcripción si es uno solo). */
function forwardSummary(msgs: Message[]): string {
  if (msgs.length === 1) {
    const m = msgs[0];
    if (m.mediaKind) return `${MEDIA_ICON[m.mediaKind]} ${m.text}`;
    return m.canForward ? `🎤 ${m.text.replace(/^🎤\s*/, '').replace(/^\[audio\]$/, 'Nota de voz')}` : m.text;
  }
  const a = msgs.filter((m) => m.canForward && !m.mediaKind).length;
  const f = msgs.filter((m) => m.mediaKind).length;
  const t = msgs.length - a - f;
  const parts = [a ? `${a} audio${a > 1 ? 's' : ''}` : '', f ? `${f} archivo${f > 1 ? 's' : ''}` : '',
    t ? `${t} mensaje${t > 1 ? 's' : ''}` : ''].filter(Boolean);
  const list = parts.length > 1 ? `${parts.slice(0, -1).join(', ')} y ${parts[parts.length - 1]}` : parts[0];
  return `${list} · salen en el orden del chat`;
}

/** La flechita de reenviar de WhatsApp, al costado del globo. En escritorio aparece al pasar el mouse. */
function ForwardArrow({ onClick, desktopOnly }: { onClick: () => void; desktopOnly?: boolean }) {
  return (
    <button type="button" onClick={(e) => { e.stopPropagation(); onClick(); }} title="Reenviar" aria-label="Reenviar"
      className={clsx('shrink-0 w-8 h-8 place-items-center rounded-full bg-white/90 border border-slate-200 text-slate-500 shadow-sm hover:text-slate-800 hover:bg-white md:opacity-0 md:group-hover:opacity-100 focus:opacity-100 transition-opacity',
        desktopOnly ? 'hidden md:grid' : 'grid')}>
      <svg viewBox="0 0 24 24" className="w-4 h-4" fill="currentColor" aria-hidden="true">
        <path d="M14 5.5v3.6C7.6 9.9 4.5 14.5 3.5 19.5c2.4-3.4 5.8-5 10.5-5v3.9l7-6.45-7-6.45z" />
      </svg>
    </button>
  );
}

/**
 * Imagen o video que vino en el chat. El archivo se pide con el token (no sirve un <img src> directo)
 * y recién cuando el globo está por entrar en pantalla, para no bajar todas las fotos del chat de una.
 * El lugar se reserva con el tamaño original: así el scroll al último mensaje no salta al cargar.
 */
function ChatMedia({ leadId, m, selecting }: { leadId: string; m: Message; selecting: boolean }) {
  const boxRef = useRef<HTMLDivElement>(null);
  const [near, setNear] = useState(false);
  const [file, setFile] = useState<{ url: string; type: string } | null>(null);
  const [failed, setFailed] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const [preview, setPreview] = useState(false);
  const [zoom, setZoom] = useState(false);

  useEffect(() => {
    const el = boxRef.current;
    if (!el || near) return;
    const io = new IntersectionObserver((es) => {
      if (es.some((e) => e.isIntersecting)) { setNear(true); io.disconnect(); }
    }, { root: el.closest('[data-chat-scroll]'), rootMargin: '800px 0px' });
    io.observe(el);
    return () => io.disconnect();
  }, [near]);

  useEffect(() => {
    if (!near) return;
    let alive = true;
    let url: string | null = null;
    setFailed(false);
    api.get<Blob>(`/conversations/${leadId}/messages/${m.id}/media`, { responseType: 'blob' })
      .then((r) => {
        if (!alive) return;
        url = URL.createObjectURL(r.data);
        setFile({ url, type: r.data.type });
      })
      .catch(() => { if (alive) setFailed(true); });
    return () => { alive = false; if (url) URL.revokeObjectURL(url); };
  }, [near, leadId, m.id, attempt]);

  useEffect(() => {
    if (!zoom) return;
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') setZoom(false); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [zoom]);

  const isVideo = m.mediaKind === 'video';
  const w = m.mediaWidth ?? 0;
  const h = m.mediaHeight ?? 0;
  const known = w > 0 && h > 0;
  const ratio = known ? w / h : isVideo ? 9 / 16 : 1;
  // Hasta 280 de ancho y 340 de alto: una captura de celu queda angosta y alta, una foto apaisada ancha.
  const width = Math.round(Math.max(140, Math.min(280, 340 * ratio)));
  // Si WhatsApp ya borró el original el backend manda la miniatura (también para los videos: es un jpg).
  const asImage = !!file && file.type.startsWith('image/');
  const label = isVideo ? 'video' : 'imagen';

  return (
    <>
      <div ref={boxRef} style={{ width, aspectRatio: `${ratio}` }}
        className={clsx('relative max-w-full overflow-hidden rounded-md bg-black/10', selecting && 'pointer-events-none')}>
        {file && asImage && (
          <button type="button" onClick={(e) => { e.stopPropagation(); setZoom(true); }}
            className="block w-full h-full cursor-zoom-in" aria-label={`Ver ${label} completa`}>
            <img src={file.url} alt="" draggable={false}
              onLoad={(e) => { if (known && e.currentTarget.naturalWidth < w / 3) setPreview(true); }}
              className={clsx('w-full h-full', known ? 'object-cover' : 'object-contain')} />
          </button>
        )}
        {file && !asImage && (
          <video src={file.url} controls playsInline preload="metadata"
            onClick={(e) => e.stopPropagation()} className="w-full h-full object-contain bg-black" />
        )}
        {!file && !failed && (
          <div className="absolute inset-0 grid place-items-center text-2xl animate-pulse">{MEDIA_ICON[isVideo ? 'video' : 'image']}</div>
        )}
        {failed && (
          <div className="absolute inset-0 grid place-items-center p-3 text-center text-xs">
            <div>
              <div className="text-2xl mb-1">{MEDIA_ICON[isVideo ? 'video' : 'image']}</div>
              <div className="opacity-80">No se pudo cargar {isVideo ? 'el video' : 'la imagen'}</div>
              <button type="button" onClick={(e) => { e.stopPropagation(); setAttempt((a) => a + 1); }}
                className="mt-1.5 underline opacity-90 hover:opacity-100">Reintentar</button>
            </div>
          </div>
        )}
        {(preview || (file && asImage && isVideo)) && (
          <div className="absolute inset-x-0 bottom-0 bg-black/60 text-white text-[11px] px-2 py-1 leading-tight">
            Vista previa: el {label} original ya no está en WhatsApp
          </div>
        )}
      </div>
      {zoom && file && createPortal(
        <div className="fixed inset-0 z-[100] bg-black/90 flex flex-col" onClick={() => setZoom(false)}>
          <div className="flex justify-end gap-2 p-3 pt-[max(0.75rem,env(safe-area-inset-top))]">
            <a href={file.url} download={`${label}-${m.id.slice(0, 8)}.${file.type.split('/')[1]?.split(';')[0] || 'jpg'}`}
              onClick={(e) => e.stopPropagation()}
              className="text-sm px-3 py-1.5 rounded-full bg-white/15 text-white hover:bg-white/25">Descargar</a>
            <button type="button" onClick={() => setZoom(false)} aria-label="Cerrar"
              className="w-9 h-9 rounded-full bg-white/15 text-white hover:bg-white/25 grid place-items-center">✕</button>
          </div>
          {/* Topes en unidades de pantalla: un % de un contenedor flexible no achica una captura de 1600 px. */}
          <div className="flex-1 min-h-0 flex items-center justify-center px-3">
            <img src={file.url} alt="" onClick={(e) => e.stopPropagation()}
              className={clsx('max-w-[calc(100vw-1.5rem)] object-contain rounded',
                m.text && !m.text.startsWith('[') ? 'max-h-[calc(100dvh-9rem)]' : 'max-h-[calc(100dvh-5.5rem)]')} />
          </div>
          {m.text && !m.text.startsWith('[') && (
            <div className="px-4 pt-2 pb-[max(1rem,env(safe-area-inset-bottom))] text-center text-sm text-white/90 whitespace-pre-wrap line-clamp-3">{m.text}</div>
          )}
        </div>,
        document.body
      )}
    </>
  );
}

/** Modal "Reenviar a…": buscar chats, elegir hasta 5 y mandar los mensajes (audios como nota de voz). */
function ForwardModal({
  fromLeadId,
  messages,
  onClose,
  onSent
}: {
  fromLeadId: string;
  messages: Message[];
  onClose: () => void;
  onSent: () => void;
}) {
  const [q, setQ] = useState('');
  const [qDebounced, setQDebounced] = useState('');
  useEffect(() => {
    const t = setTimeout(() => setQDebounced(q.trim()), 300);
    return () => clearTimeout(t);
  }, [q]);
  const [picked, setPicked] = useState<ListItem[]>([]);
  const [sending, setSending] = useState(false);
  const MAX = 5;

  const chats = useQuery({
    queryKey: ['forward-targets', qDebounced],
    queryFn: async () => (await api.get<ListItem[]>('/conversations', {
      params: qDebounced
        ? { q: qDebounced, includeClosed: true }
        : { from: new Date(Date.now() - 30 * 86400_000).toISOString() }
    })).data
  });
  const options = (chats.data ?? []).filter((c) => c.leadId !== fromLeadId && c.whatsappPhone);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape' && !sending) onClose(); };
    window.addEventListener('keydown', onKey);
    return () => window.removeEventListener('keydown', onKey);
  }, [onClose, sending]);

  const toggle = (c: ListItem) => {
    setPicked((p) => {
      if (p.some((x) => x.leadId === c.leadId)) return p.filter((x) => x.leadId !== c.leadId);
      if (p.length >= MAX) { toast.error(`Hasta ${MAX} chats por vez`); return p; }
      return [...p, c];
    });
  };

  async function send() {
    setSending(true);
    try {
      const r = (await api.post<{ sent: number; results: { leadId: string; ok: boolean; error?: string | null }[] }>(
        `/conversations/${fromLeadId}/forward`,
        { messageIds: messages.map((m) => m.id), leadIds: picked.map((p) => p.leadId) },
        { timeout: 0 })).data;
      const failed = r.results.filter((x) => !x.ok);
      if (r.sent > 0) toast.success(`Reenviado${r.sent > 1 ? ` a ${r.sent} chats` : ''}`);
      failed.forEach((f) => {
        const name = picked.find((p) => p.leadId === f.leadId)?.leadName ?? 'un chat';
        toast.error(`${name}: ${f.error ?? 'no se pudo reenviar'}`);
      });
      if (r.sent > 0) onSent();
    } catch (err: any) {
      toast.error(err.response?.data?.error ?? 'No se pudo reenviar');
    } finally {
      setSending(false);
    }
  }

  return (
    <div className="fixed inset-0 bg-black/40 z-50 flex items-end sm:items-center justify-center sm:p-4"
      onClick={(e) => { if (e.target === e.currentTarget && !sending) onClose(); }}>
      <div className="card w-full sm:max-w-md flex flex-col max-h-[85dvh] rounded-b-none sm:rounded-lg overflow-hidden pb-[env(safe-area-inset-bottom)] sm:pb-0">
        <div className="px-4 py-3 border-b border-slate-100 flex items-center gap-3">
          <button type="button" onClick={onClose} disabled={sending} aria-label="Cerrar"
            className="w-8 h-8 grid place-items-center rounded-full text-slate-500 hover:bg-slate-100">✕</button>
          <h3 className="font-semibold flex-1">Reenviar a…</h3>
        </div>
        <div className="px-4 pt-3 pb-2 space-y-2">
          <div className="text-xs text-slate-500 truncate">{forwardSummary(messages)}</div>
          <input className="input text-base md:text-sm w-full" type="search" autoFocus
            placeholder="Buscar chat por nombre o numero…" value={q} onChange={(e) => setQ(e.target.value)} />
        </div>
        <div className="flex-1 overflow-y-auto min-h-[200px]">
          {chats.isLoading && <div className="p-4 text-sm text-slate-500">Cargando…</div>}
          {!chats.isLoading && options.length === 0 && (
            <div className="p-4 text-sm text-slate-500">{qDebounced ? `No hay chats con "${qDebounced}".` : 'No hay chats recientes.'}</div>
          )}
          {options.map((c) => {
            const on = picked.some((p) => p.leadId === c.leadId);
            return (
              <button key={c.leadId} type="button" onClick={() => toggle(c)}
                className={clsx('w-full text-left px-4 py-2.5 flex items-center gap-3 hover:bg-slate-50', on && 'bg-brand-50')}>
                <span className={clsx('w-5 h-5 rounded-full border-2 grid place-items-center shrink-0 text-[11px] text-white',
                  on ? 'bg-emerald-500 border-emerald-500' : 'border-slate-300')}>{on ? '✓' : ''}</span>
                <span className="min-w-0 flex-1">
                  <span className="block font-medium truncate">{c.leadName}</span>
                  <span className="block text-xs text-slate-400 truncate">
                    {formatPhone(c.whatsappPhone)} · {c.productKey}{c.deviceName ? ` · ${c.deviceName}` : ''}
                  </span>
                </span>
              </button>
            );
          })}
        </div>
        {picked.length > 0 && (
          <div className="px-4 py-3 border-t border-slate-100 bg-slate-50 flex items-center gap-3">
            <div className="flex-1 min-w-0 text-sm text-slate-600 truncate">{picked.map((p) => p.leadName).join(', ')}</div>
            <button type="button" onClick={send} disabled={sending} title="Enviar" aria-label="Enviar"
              className="w-11 h-11 shrink-0 rounded-full bg-emerald-500 hover:bg-emerald-600 text-white grid place-items-center shadow disabled:opacity-60">
              {sending ? '…' : (
                <svg viewBox="0 0 24 24" className="w-5 h-5" fill="currentColor" aria-hidden="true">
                  <path d="M3.4 20.4 21 12 3.4 3.6l-.01 6.53L15 12 3.39 13.87z" />
                </svg>
              )}
            </button>
          </div>
        )}
      </div>
    </div>
  );
}

function NewConversationModal({
  initialPhone,
  products,
  onClose,
  onStarted
}: {
  initialPhone: string;
  products: Product[];
  onClose: () => void;
  onStarted: (leadId: string) => void;
}) {
  const linesQ = useQuery({
    queryKey: ['conv-send-lines'],
    queryFn: async () => (await api.get<SendLine[]>('/conversations/lines')).data
  });
  const [phone, setPhone] = useState(initialPhone);
  const [name, setName] = useState('');
  const [instanceName, setInstanceName] = useState('');
  const [productKey, setProductKey] = useState('');
  const [text, setText] = useState('');
  const [saving, setSaving] = useState(false);

  // Primera línea por defecto, y su app como producto.
  useEffect(() => {
    const first = linesQ.data?.[0];
    if (first && !instanceName) {
      setInstanceName(first.instanceName);
      if (first.productKey) setProductKey(first.productKey);
    }
  }, [linesQ.data, instanceName]);

  const pickLine = (name: string) => {
    setInstanceName(name);
    const l = linesQ.data?.find((x) => x.instanceName === name);
    if (l?.productKey) setProductKey(l.productKey);
  };

  async function start() {
    setSaving(true);
    try {
      const r = (await api.post<{ leadId: string; existing: boolean }>('/conversations/start', {
        phone, instanceName, productKey, name: name.trim() || null, text: text.trim()
      })).data;
      toast.success(r.existing ? 'Ya tenia chat: mensaje enviado ahi' : 'Conversacion iniciada');
      onStarted(r.leadId);
    } catch (err: any) {
      toast.error(err.response?.data?.error ?? 'No se pudo iniciar');
      if (err.response?.data?.leadId) onStarted(err.response.data.leadId);
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="fixed inset-0 bg-black/40 grid place-items-center z-50 p-4 overflow-y-auto">
      <div className="card p-5 w-full max-w-lg space-y-3 my-8">
        <h3 className="text-lg font-semibold">Nueva conversacion</h3>
        <label className="text-sm block">
          <div className="text-slate-500 mb-1">Numero (con codigo de area)</div>
          <input className="input" autoFocus placeholder="ej. 11 6937 0050" value={phone} onChange={(e) => setPhone(e.target.value)} />
        </label>
        <label className="text-sm block">
          <div className="text-slate-500 mb-1">Nombre (opcional)</div>
          <input className="input" value={name} onChange={(e) => setName(e.target.value)} />
        </label>
        <div className="flex flex-col sm:flex-row gap-2">
          <label className="text-sm block flex-1">
            <div className="text-slate-500 mb-1">Desde la linea</div>
            <select className="input w-full" value={instanceName} onChange={(e) => pickLine(e.target.value)}>
              {linesQ.isLoading && <option>Cargando…</option>}
              {(linesQ.data ?? []).map((l) => (
                <option key={l.instanceName} value={l.instanceName}>
                  {l.label}{l.phone ? ` · ${formatPhone(l.phone)}` : ''}
                </option>
              ))}
            </select>
          </label>
          <label className="text-sm block flex-1">
            <div className="text-slate-500 mb-1">Producto</div>
            <select className="input w-full" value={productKey} onChange={(e) => setProductKey(e.target.value)}>
              <option value="">Elegi…</option>
              {products.map((p) => <option key={p.productKey} value={p.productKey}>{p.displayName}</option>)}
            </select>
          </label>
        </div>
        {linesQ.data?.length === 0 && <div className="text-xs text-rose-600">No hay ninguna linea conectada.</div>}
        <label className="text-sm block">
          <div className="text-slate-500 mb-1">Primer mensaje</div>
          <textarea className="input min-h-[80px]" placeholder="hola, como estas? soy mateo de…" value={text} onChange={(e) => setText(e.target.value)} />
        </label>
        <p className="text-xs text-slate-500">
          Si el numero ya tiene chat, el mensaje va a ese chat. El bot queda pausado en las conversaciones que empezas vos.
          Despues podes mandar imagen o video desde el chat.
        </p>
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose} disabled={saving}>Cancelar</button>
          <button className="btn-primary" onClick={start}
            disabled={saving || phone.replace(/\D/g, '').length < 10 || !instanceName || !productKey || !text.trim()}>
            {saving ? 'Enviando…' : 'Enviar'}
          </button>
        </div>
      </div>
    </div>
  );
}

function PromoteFaqModal({
  draft,
  onClose
}: {
  draft: { productKey: string; question: string; answer: string };
  onClose: () => void;
}) {
  const [question, setQuestion] = useState(draft.question);
  const [answer, setAnswer] = useState(draft.answer);
  const [keywords, setKeywords] = useState('');
  const [saving, setSaving] = useState(false);

  async function promote() {
    setSaving(true);
    try {
      await api.post('/support/faqs/promote', {
        productKey: draft.productKey,
        question: question.trim(),
        answer: answer.trim(),
        keywords: keywords.split(',').map((k) => k.trim()).filter(Boolean)
      });
      toast.success('FAQ promovida — el bot de soporte ya la puede usar');
      onClose();
    } catch (err: any) {
      toast.error(err.response?.data?.error ?? 'No se pudo promover');
    } finally {
      setSaving(false);
    }
  }

  return (
    <div className="fixed inset-0 bg-black/40 grid place-items-center z-50 p-4 overflow-y-auto">
      <div className="card p-5 w-full max-w-lg space-y-3 my-8">
        <h3 className="text-lg font-semibold">
          Promover a FAQ <span className="text-slate-400 font-normal">· {draft.productKey}</span>
        </h3>
        <p className="text-xs text-slate-500">
          La pregunta y la respuesta quedan como FAQ canónica del producto: la próxima vez que un cliente
          pregunte algo parecido, el bot responde esto directo. Se edita después desde Soporte → FAQs.
        </p>
        <label className="text-sm block">
          <div className="text-slate-500 mb-1">Pregunta (como la hizo el cliente)</div>
          <textarea className="input min-h-[56px]" value={question} onChange={(e) => setQuestion(e.target.value)} />
        </label>
        <label className="text-sm block">
          <div className="text-slate-500 mb-1">Respuesta</div>
          <textarea className="input min-h-[96px]" value={answer} onChange={(e) => setAnswer(e.target.value)} />
        </label>
        <label className="text-sm block">
          <div className="text-slate-500 mb-1">Keywords separadas por coma (opcional, ayudan al match)</div>
          <input className="input" placeholder="ej. factura, pago, mercadopago"
            value={keywords} onChange={(e) => setKeywords(e.target.value)} />
        </label>
        <div className="flex justify-end gap-2">
          <button className="btn-secondary" onClick={onClose} disabled={saving}>Cancelar</button>
          <button className="btn-primary" onClick={promote}
            disabled={saving || !question.trim() || !answer.trim()}>
            {saving ? 'Guardando…' : 'Promover'}
          </button>
        </div>
      </div>
    </div>
  );
}

const STATUS_META: Record<string, { label: string; cls: string }> = {
  New:           { label: 'nuevo',         cls: 'bg-slate-100 text-slate-600' },
  Assigned:      { label: 'asignado',      cls: 'bg-slate-100 text-slate-600' },
  Queued:        { label: 'en cola',       cls: 'bg-slate-100 text-slate-600' },
  Sent:          { label: 'enviado',       cls: 'bg-sky-100 text-sky-700' },
  Replied:       { label: 'respondió',     cls: 'bg-indigo-100 text-indigo-700' },
  Interested:    { label: 'interesado',    cls: 'bg-emerald-100 text-emerald-700' },
  DemoScheduled: { label: 'demo agendada', cls: 'bg-violet-100 text-violet-700' },
  Closed:        { label: 'ganado',        cls: 'bg-emerald-600 text-white' },
  Lost:          { label: 'perdido',       cls: 'bg-rose-100 text-rose-700' },
  Blocked:       { label: 'bloqueado',     cls: 'bg-rose-100 text-rose-700' }
};

function StatusPill({ status }: { status?: string }) {
  const m = STATUS_META[status ?? ''] ?? { label: (status ?? '').toLowerCase(), cls: 'bg-slate-100 text-slate-600' };
  return (
    <span className={clsx('text-[10px] px-1.5 py-0.5 rounded font-medium shrink-0 whitespace-nowrap', m.cls)}>
      {m.label}
    </span>
  );
}

type QuickReply = { trigger?: string; content: string; raw: string };

/// Parsea cada línea de replyTemplates. Si arranca con "/<comando> = ..." se
/// considera slash command (tipeable como atajo). Si no, es solo botón.
/// Soporta "\n" literal en el contenido → newline real.
function parseQuickReplies(lines: string[]): QuickReply[] {
  return (lines ?? [])
    .map((line) => line.trim())
    .filter(Boolean)
    .map((line): QuickReply => {
      const m = /^\/([a-zA-Z0-9_-]+)\s*[:=]\s*(.+)$/s.exec(line);
      if (m) {
        return {
          trigger: m[1].toLowerCase(),
          content: m[2].replace(/\\n/g, '\n'),
          raw: line
        };
      }
      return { content: line.replace(/\\n/g, '\n'), raw: line };
    });
}

/// Si `value` termina en `/<trigger> ` (espacio), reemplaza por el contenido
/// del comando match. Si no, devuelve el value sin cambios.
function expandSlash(value: string, replies: QuickReply[]): string {
  const m = /(^|\s)\/([a-zA-Z0-9_-]+)(\s)$/.exec(value);
  if (!m) return value;
  const trigger = m[2].toLowerCase();
  const r = replies.find((x) => x.trigger === trigger);
  if (!r) return value;
  // Reemplaza desde donde empieza el "/", preservando lo de antes.
  const start = m.index + (m[1] === '' ? 0 : m[1].length);
  return value.slice(0, start) + r.content;
}

function QuickReplyBar({ replies, onPick }: { replies: QuickReply[]; onPick: (t: string) => void }) {
  if (!replies || replies.length === 0) return null;
  return (
    <div className="px-3 pt-2 border-t border-slate-100 flex flex-nowrap overflow-x-auto md:flex-wrap gap-1">
      <span className="hidden md:inline text-[11px] uppercase tracking-wide text-slate-400 self-center mr-1">
        Respuestas rápidas:
      </span>
      {replies.map((r, i) => (
        <button
          key={i}
          type="button"
          onClick={() => onPick(r.content)}
          title={r.trigger ? `/${r.trigger}\n\n${r.content}` : r.content}
          className={clsx(
            'text-xs px-2 py-1.5 md:py-1 rounded border max-w-[260px] truncate shrink-0',
            r.trigger
              ? 'border-brand-300 bg-brand-50 text-brand-700 hover:bg-brand-100 font-mono'
              : 'border-slate-200 bg-white text-slate-700 hover:bg-slate-50'
          )}>
          {r.trigger
            ? `/${r.trigger}`
            : (r.content.length > 40 ? r.content.slice(0, 40) + '…' : r.content)}
        </button>
      ))}
    </div>
  );
}

type LineBot = {
  sellerId: string; name: string; phone?: string | null; app?: string | null; status?: string | null;
  botEnabled: boolean; pausedAt?: string | null; pausedBy?: string | null;
};

/**
 * Interruptor del bot por línea: apagado, el bot no contesta en ninguna charla de esa línea
 * (para una sola charla está el botón del chat). Lo usa quien atiende, sin ser admin.
 */
function LineBots() {
  const qc = useQueryClient();
  const lines = useQuery({
    queryKey: ['line-bots'],
    queryFn: async () => (await api.get<LineBot[]>('/line-bots')).data,
    refetchInterval: 30_000,
  });
  const toggle = useMutation({
    mutationFn: async (l: LineBot) => api.post(`/line-bots/${l.sellerId}`, { enabled: !l.botEnabled }),
    onSuccess: (_, l) => {
      toast.success(l.botEnabled ? `Bot apagado en ${l.app ?? l.name}` : `Bot prendido en ${l.app ?? l.name}`);
      qc.invalidateQueries({ queryKey: ['line-bots'] });
    },
    onError: (err: any) => toast.error(err.response?.data?.error ?? 'No se pudo cambiar'),
  });
  if (!lines.data?.length) return null;
  return (
    <div className="p-3 border-b border-slate-100">
      <div className="text-[11px] text-slate-500 mb-1">Bot por línea</div>
      <div className="flex flex-wrap gap-1.5">
        {lines.data.map((l) => (
          <button key={l.sellerId} type="button" disabled={toggle.isPending}
            onClick={() => toggle.mutate(l)}
            title={l.botEnabled
              ? `${l.name}${l.phone ? ` (${l.phone})` : ''}: el bot contesta. Tocá para apagarlo en toda la línea.`
              : `Apagado${l.pausedBy ? ` por ${l.pausedBy}` : ''}${l.pausedAt ? ` el ${new Date(l.pausedAt).toLocaleString('es-AR', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })}` : ''}. Tocá para prenderlo.`}
            className={clsx('text-[11px] px-2 py-1 rounded-full border flex items-center gap-1.5',
              l.botEnabled ? 'bg-emerald-50 text-emerald-800 border-emerald-200' : 'bg-slate-100 text-slate-500 border-slate-300')}>
            <span className={clsx('inline-block w-1.5 h-1.5 rounded-full', l.botEnabled ? 'bg-emerald-500' : 'bg-slate-400')} />
            {l.app ?? l.name}: bot {l.botEnabled ? 'prendido' : 'apagado'}
          </button>
        ))}
      </div>
    </div>
  );
}
