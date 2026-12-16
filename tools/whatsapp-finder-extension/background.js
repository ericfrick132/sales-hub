// Motor de la extensión: por cada negocio de la cola busca el WhatsApp en este orden:
//   1) Instagram: el perfil (o, si no tenemos el handle, lo busca por nombre + ciudad) → link
//      wa.me / api.whatsapp de la bio o un número en el texto de la bio.
//   2) Su sitio web (el de la base o el link de la bio de IG) → links de WhatsApp / tel:.
//   3) Google: busca el nombre + ciudad tal cual (Eric 22/10) y lee el teléfono de la ficha de Maps, links de
//      WhatsApp o el Instagram del negocio (si aparece, vuelve al paso 1 con ese perfil). Con tope diario; si
//      Google muestra un captcha o la pantalla de consentimiento, deja de usarlo 24 h (nunca se saltea).
//   4) Lo que quede sin número sale como "google" y el servidor lo busca solo en Google Places (tope diario).
// Cada paso se agenda con chrome.alarms (sobrevive a que Chrome duerma el service worker). Trabaja en
// una ventana propia con dos pestañas fijas: Instagram (se navega desde adentro: buscador, clic en el
// resultado, scroll) y las webs. Todo el estado vive en chrome.storage.local.
// Los números se guardan para públicos de Meta (tabla audience_leads): NO se les escribe.

const ALARM = 'next-lookup';

const DEFAULTS = {
  queue: [],            // { key, dataset, externalId, name, city, country, instagram, website }
  results: {},          // key → { phone, source, instagram, website, status, at }
  running: false,
  dailyCap: 250,        // perfiles de IG por día (las webs no cuentan)
  minGapSec: 25,
  maxGapSec: 70,
  hourStart: 8,
  hourEnd: 23,          // exclusiva
  blockedUntil: 0,      // IG mostró "intentá más tarde"
  // Ráfagas como una persona: trabaja un rato (50-70 min) y descansa (20-40 min), al azar.
  workMin: 50,
  workMax: 70,
  restMin: 20,
  restMax: 40,
  sessionStart: 0,      // inicio de la ráfaga actual
  sessionLen: 0,        // ms que dura esta ráfaga
  restUntil: 0,         // descansando hasta
  nextAt: 0,
  lastError: '',
  igToday: { day: '', n: 0 },
  follow: true,         // además de buscar el número, seguir la cuenta (con su propio tope)
  followCap: 200,       // follows por día (Eric 21/10: su cuenta aguanta 200)
  followGapMin: 3,      // minutos mínimos entre follows (×1 a ×1,6 al azar)
  followToday: { day: '', n: 0 },
  lastFollowAt: 0,
  followBlockedUntil: 0,
  googleCap: 150,       // búsquedas en Google por día (Eric 22/10)
  googleToday: { day: '', n: 0 },
  googleBlockedUntil: 0, // Google mostró captcha / consentimiento: no se usa por 24 h
  // Reparto por app: cada una tiene su tope diario dentro de los topes de la cuenta; cuando una llega,
  // se sigue con las otras. onlyApps = esta extensión trabaja solo para esas apps (un perfil de Chrome por app).
  appVisitCap: 165,     // Eric 30/11: 85 -> 165 (el total de 250 por cuenta no cambia)
  appFollowCap: 65,
  onlyApps: [],
  appToday: { day: '', visits: {}, follows: {} },
  igAccount: '',        // cuenta de IG activa en la ventana de trabajo
  igTabId: 0,           // ventana de trabajo: pestaña fija de Instagram
  webTabId: 0,          // y la de las webs
  // Estas cuatro se guardaban pero getState() solo lee lo que está en DEFAULTS: el candado nunca frenaba, el
  // estado de los DMs nunca llegaba a sales-hub y la pausa manual se perdía al reiniciar Chrome.
  igBusy: null,         // candado de la pestaña de Instagram: { owner, at }
  igWant: null,         // quién la está esperando con prioridad: { owner, at }
  runStartedAt: 0,      // paso de lectura en curso (el vigilante del latido no lo pisa)
  dmStatus: '',         // último estado de los DMs (va a sales-hub en el latido)
  dmToday: { day: '', n: 0 },
  pausedByUser: false,
  // Cambio de cuenta solo (Eric 24/11): si sales-hub avisa que otra cuenta de este Chrome tiene un DM listo, la
  // extensión cambia con el selector de Instagram. Nunca escribe contraseñas ni códigos.
  autoSwitch: true,
  // Minutos mínimos entre dos cambios de cuenta. Con dos cuentas mandando (TurnosPro y GymHero) cada una necesita
  // volver a tener la pestaña cada ~45 min para llegar a sus 10 por día: con 45 de piso llegaban a 6.
  switchMinGapMin: 15,
  lastSwitchAt: 0,
  // cuenta → { until, error }: no pudo entrar a ESA cuenta y no reintenta hasta esa hora. Va por cuenta: si
  // @gymhero.fitness pide contraseña, las otras tres siguen mandando en su horario.
  switchBlocked: {},
  dmHoldUntil: 0,       // DMs frenados hasta esta hora: falló algo que no es del lead (no pudo escribir, no abrió el chat)
  recovered: null,      // veces que volvió a entrar hoy con la cuenta guardada: { day, n, at }
  dmFails: { n: 0, handle: '' }, // fallas propias seguidas y con qué perfil fue la última
  // Búsquedas en Google Maps para el piloto automático del outbound (EFCloud, Eric 30/11): sales-hub dice qué
  // buscar y la extensión lo lee en su propia ventana de Maps. Gratis (no usa la API de Places).
  mapsOn: true,
  mapsTabId: 0,
  mapsToday: { day: '', n: 0 },
  mapsBlockedUntil: 0,  // Google mostró captcha / consentimiento en Maps: no busca por 24 h
  mapsStatus: '',
  apiKey: '',           // clave de Marketing → Competencia → Públicos
  unsynced: []          // resultados que todavía no llegaron a sales-hub
};

const API = 'https://api.sales.efcloud.tech/api/audience';
const IDLE_MIN = 3;     // sin batch abierto en sales-hub: vuelve a preguntar cada 3 min
// DMs en frío por Instagram (línea outbound): sales-hub decide a quién, cuándo y con qué texto (tope por día,
// horario, pausa entre DMs, bloqueo). La extensión solo escribe desde la cuenta activa y si sales-hub tiene DMs
// prendidos para esa cuenta (ej. @turnos.pro). Si los DMs listos son de otra cuenta, sales-hub lo avisa
// (switchTo) y la extensión cambia sola de cuenta; antes de cada DM confirma en la página qué cuenta está activa.
const DM_API = 'https://api.sales.efcloud.tech/api/ig-dm';
const DM_ALARM = 'next-dm';
// Cola de follow del outbound (Eric 14/12): sigue por adelantado a los próximos de la lista de DMs, desde la misma
// cuenta y en su horario. Comparte la pestaña con los DMs y la lectura (igLock), por eso es una cola y no otro job.
const FOLLOW_ALARM = 'next-follow';

async function getState() {
  return { ...DEFAULTS, ...(await chrome.storage.local.get(Object.keys(DEFAULTS))) };
}

const setState = (patch) => chrome.storage.local.set(patch);
const todayKey = (d = new Date()) => d.toLocaleDateString('sv');
const rand = (min, max) => min + Math.random() * (max - min);
const igCount = (s) => (s.igToday.day === todayKey() ? s.igToday.n : 0);
const followCount = (s) => (s.followToday.day === todayKey() ? s.followToday.n : 0);
const APPS = ['turnospro', 'gymhero', 'playcrew', 'efcloud'];
const appDay = (s) => (s.appToday.day === todayKey() ? s.appToday : { day: todayKey(), visits: {}, follows: {} });
const appVisits = (s, app) => appDay(s).visits[app] || 0;
const appFollows = (s, app) => appDay(s).follows[app] || 0;
const appDone = (s, app) => !!app && appVisits(s, app) >= s.appVisitCap;
const appsDone = (s) => APPS.filter((a) => appDone(s, a));
// ¿Toca seguir en este perfil? Tope diario, pausa mínima entre follows y sin bloqueo de follow vigente.
const canFollow = (s, app) => s.follow && FOLLOW_ACCOUNTS.has(s.igAccount) && followCount(s) < s.followCap && Date.now() >= s.followBlockedUntil &&
  (!app || appFollows(s, app) < s.appFollowCap) &&
  Date.now() - s.lastFollowAt >= s.followGapMin * 60_000 * rand(1, 1.6);

function inWindow(s, d = new Date()) {
  const h = d.getHours();
  if (s.hourStart === s.hourEnd) return true;
  return s.hourStart < s.hourEnd ? h >= s.hourStart && h < s.hourEnd : h >= s.hourStart || h < s.hourEnd;
}

function nextSlot(s, fromMs) {
  const d = new Date(fromMs);
  if (inWindow(s, d) && igCount(s) < s.dailyCap) return fromMs;
  const start = new Date(d);
  start.setHours(s.hourStart, 0, 0, 0);
  if (start.getTime() <= fromMs || igCount(s) >= s.dailyCap) start.setDate(start.getDate() + 1);
  return start.getTime() + rand(2, 20) * 60_000;
}

async function schedule(delayMs) {
  const s = await getState();
  if (!s.running) {
    await chrome.alarms.clear(ALARM);
    await setState({ nextAt: 0 });
    return;
  }
  // Se pide de a uno: con la cola vacía primero se pregunta a sales-hub, y solo si no hay pendientes
  // se espera IDLE_MIN.
  if (s.queue.length === 0) {
    await refill();
    if ((await getState()).queue.length === 0) delayMs = Math.max(delayMs, IDLE_MIN * 60_000);
  }
  const at = nextSlot(s, Math.max(Date.now() + delayMs, s.blockedUntil, s.restUntil));
  await chrome.alarms.create(ALARM, { when: at });
  await setState({ nextAt: at });
  heartbeat();
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function waitForTabLoad(tabId, timeoutMs = 30_000) {
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      chrome.tabs.onUpdated.removeListener(listener);
      reject(new Error('timeout cargando la página'));
    }, timeoutMs);
    function listener(id, info) {
      if (id === tabId && info.status === 'complete') {
        clearTimeout(timer);
        chrome.tabs.onUpdated.removeListener(listener);
        resolve();
      }
    }
    chrome.tabs.onUpdated.addListener(listener);
  });
}

async function navigateTab(tabId, url, timeoutMs = 30_000) {
  const loaded = waitForTabLoad(tabId, timeoutMs);
  await chrome.tabs.update(tabId, { url });
  await loaded;
}

// Cuenta de IG activa → app: con esa cuenta se busca y se sigue solo a negocios de esa app. Con otra
// cuenta (o si no se reconoce) solo mira, no sigue a nadie.
const ACCOUNT_APP = { 'playcrew.app': 'playcrew', playcrewpadel: 'playcrew', 'gymhero.fitness': 'gymhero', 'turnos.pro': 'turnospro', efcloudtech: 'efcloud' };
// Cuentas que además siguen perfiles. @playcrew.app y @efcloudtech solo leen y mandan DMs: son chicas y seguir en
// tanda el mismo día que mandan en frío es lo que Instagram frena.
const FOLLOW_ACCOUNTS = new Set(['gymhero.fitness', 'turnos.pro']);
// El selector de Instagram puede seguir mostrando el usuario viejo de una cuenta renombrada.
const PICKER_ALIAS = { 'playcrew.app': ['playcrewpadel'] };

const PLATFORM_IG = /^(agendapro|fresha|booksy|playtomic|atcsports|crossfy|wellhub|gympass|totalpass|fitpass|mindbody)/i;

// Ventana de trabajo: una pestaña fija de Instagram (se carga una vez y se navega desde adentro, como
// una persona) y otra para las webs de los negocios. Si alguien la cierra, se vuelve a abrir.
async function workTabs() {
  const s = await getState();
  const alive = async (id) => { if (!id) return null; try { return await chrome.tabs.get(id); } catch { return null; } };
  const ig = await alive(s.igTabId);
  const web = await alive(s.webTabId);
  if (ig && web && ig.windowId === web.windowId) return { ig: ig.id, web: web.id };
  for (const t of [ig, web]) if (t) await chrome.tabs.remove(t.id).catch(() => {});
  const win = await chrome.windows.create({ url: 'https://www.instagram.com/', focused: false, width: 1200, height: 900 });
  const igId = win.tabs[0].id;
  const w = await chrome.tabs.create({ windowId: win.id, url: 'about:blank', active: false });
  await chrome.tabs.update(igId, { active: true, autoDiscardable: false });
  await chrome.tabs.update(w.id, { autoDiscardable: false });
  await setState({ igTabId: igId, webTabId: w.id });
  await sleep(rand(4000, 7000));
  return { ig: igId, web: w.id };
}

// Corre una función en la pestaña. Las funciones de página son instantáneas: las esperas las hace la
// extensión, porque Chrome frena los timers de una pestaña que no está a la vista.
async function run(tabId, func, args = []) {
  for (let i = 0; ; i++) {
    try {
      const [res] = await chrome.scripting.executeScript({ target: { tabId }, func, args });
      return res?.result;
    } catch (e) {
      // Instagram a veces redirige justo al inyectar ("Frame with ID 0 was removed").
      if (i >= 2 || !/frame|removed|navigat|error page/i.test(String(e?.message || e))) throw e;
      await sleep(3000);
    }
  }
}

async function until(tabId, func, args, ok, timeoutMs = 15_000, everyMs = 500) {
  const end = Date.now() + timeoutMs;
  let r;
  while (Date.now() < end) {
    r = await run(tabId, func, args).catch(() => null);
    if (ok(r)) return r;
    await sleep(everyMs);
  }
  return r;
}

const normName = (s) => (s || '').toLowerCase().normalize('NFD').replace(/[̀-ͯ]/g, '')
  .replace(/\b(crossfit|cross|box|gym|gimnasio|training|club|fitness|centro|studio|estudio|the|de|el|la)\b/g, ' ')
  .replace(/[^a-z0-9]/g, '');

// ---- Instagram, manejado desde la extensión ----

// Deja la pestaña en instagram.com con la barra cargada (solo recarga si no está en Instagram).
async function igReady(tab) {
  const t = await chrome.tabs.get(tab);
  if (!/^https:\/\/www\.instagram\.com\//.test(t.url || '')) await navigateTab(tab, 'https://www.instagram.com/').catch(() => {});
  const p = await until(tab, igPage, [], (r) => r && (r.nav || r.login || r.blocked), 20_000);
  return p?.login ? 'login' : p?.blocked ? 'blocked' : p?.nav ? 'ok' : 'error';
}

// Abre el panel "Buscar", escribe de a una letra y devuelve los resultados ({ handle, name }).
async function igSearch(tab, q) {
  const open = await until(tab, igSearchOpen, [], Boolean, 8000, 800);
  if (!open) return null;
  await sleep(rand(400, 1200));
  let typed = '';
  for (const ch of q) {
    typed += ch;
    await run(tab, igType, [typed]);
    await sleep(rand(60, 230));
  }
  await sleep(rand(2500, 4000));
  return (await run(tab, igResults)) || [];
}

// Busca la cuenta por nombre + ciudad (y solo nombre) en el buscador de IG.
async function igFind(tab, name, city) {
  const want = normName(name);
  if (want.length < 4) return { status: 'no_match' };
  let seen = 0;
  for (const q of [...new Set([`${name} ${city || ''}`.trim(), name])]) {
    const res = await igSearch(tab, q);
    if (res === null) return { status: 'error', error: 'no se abrió el buscador' };
    seen += res.length;
    const hit = res.find((r) => {
      const a = normName(r.name), b = normName(r.handle);
      return (a.length >= 4 && (a.includes(want) || want.includes(a))) || b.includes(want);
    });
    if (hit) return { status: 'ok', handle: hit.handle, results: res };
    await sleep(rand(1000, 2500));
  }
  // Sin ningún resultado no es "no existe": el buscador no respondió (p. ej. la pestaña estaba oculta).
  // Se marca error para que se reintente en vez de darlo por perdido.
  if (seen === 0) {
    const dbg = await run(tab, igSearchDebug).catch((e) => String(e?.message || e));
    return { status: 'error', error: `el buscador no trajo resultados (${dbg})` };
  }
  return { status: 'no_match', seen };
}

// Entra al perfil desde el buscador (si no aparece, por URL, como quien la pega), lee la bio, mira un
// rato (scroll) y, si toca, la sigue.
async function igProfile(tab, handle, doFollow, results) {
  const h = handle.toLowerCase();
  let res = results;
  if (!res?.some((r) => r.handle === h)) res = await igSearch(tab, handle);
  if (res?.some((r) => r.handle === h)) {
    await sleep(rand(500, 1500));
    await run(tab, igClick, [h]);
  } else {
    await navigateTab(tab, `https://www.instagram.com/${handle}/`).catch(() => {});
  }
  let p = await until(tab, igProfileRead, [h, true], (r) => r && r.status !== 'loading', 20_000, 600);
  if (p?.status === 'expanding') {
    await sleep(rand(800, 1500));
    p = await run(tab, igProfileRead, [h, false]);
  }
  if (!p || p.status === 'loading') return { status: 'error', error: 'el perfil no cargó' };
  if (['login', 'blocked', 'not_found'].includes(p.status)) return p;
  await sleep(rand(1500, 3500));
  await run(tab, igScroll, [rand(250, 700)]);
  await sleep(rand(1500, 4000));
  if (Math.random() < 0.5) {
    await run(tab, igScroll, [rand(300, 900)]);
    await sleep(rand(1000, 3000));
  }
  await run(tab, igScroll, [-10_000]);
  if (doFollow) {
    await sleep(rand(1500, 4000));
    const c = await run(tab, igFollowClick);
    if (c === 'clicked') {
      const f = await until(tab, igFollowState, [], (x) => x === 'followed' || x === 'blocked', 8000);
      p.follow = f === 'followed' || f === 'blocked' ? f : 'no_button';
    } else {
      p.follow = c || 'no_button';
    }
  }
  return p;
}

// De vez en cuando vuelve al inicio y baja un poco por el feed, como entre perfil y perfil.
async function igIdle(tab) {
  if (!(await run(tab, igHome).catch(() => false))) return;
  await sleep(rand(2000, 4000));
  for (let i = 0, n = Math.ceil(rand(1, 3)); i < n; i++) {
    await run(tab, igScroll, [rand(400, 1100)]).catch(() => {});
    await sleep(rand(2000, 6000));
  }
}

function canGoogle(s) {
  const n = s.googleToday?.day === todayKey() ? s.googleToday.n : 0;
  return Date.now() >= (s.googleBlockedUntil || 0) && n < (s.googleCap ?? 150);
}

async function googleSearch(tab, q) {
  try {
    await navigateTab(tab, `https://www.google.com/search?hl=es&q=${encodeURIComponent(q)}`);
    await sleep(rand(2000, 3500));
    return await run(tab, googleRead);
  } finally {
    chrome.tabs.update(tab, { url: 'about:blank' }).catch(() => {});
  }
}

async function webVisit(tab, site) {
  try {
    await navigateTab(tab, /^https?:/i.test(site) ? site : `https://${site}`);
    await sleep(2500);
    return await run(tab, webRead);
  } finally {
    chrome.tabs.update(tab, { url: 'about:blank' }).catch(() => {});
  }
}

// ---- Funciones que corren DENTRO de las páginas (instantáneas, no pueden usar nada de afuera) ----

function igPage() {
  const body = document.body?.innerText || '';
  return {
    nav: !!document.querySelector('svg[aria-label]') && !!document.querySelector('a[href*="/direct/"]'),
    login: location.pathname.startsWith('/accounts/login') ||
      (!!document.querySelector('a[href*="/accounts/login"]') && !document.querySelector('a[href*="/direct/"]')),
    blocked: /(intent[aá] de nuevo más tarde|inténtalo de nuevo más tarde|try again later|restringimos|we restrict)/i.test(body)
  };
}

// La cuenta activa: el link con foto de la barra lateral (la que tiene "Inicio" y "Configuración").
function igWhoAmI() {
  let nav = document.querySelector('svg[aria-label="Inicio"], svg[aria-label="Home"]')?.closest('a');
  for (let i = 0; i < 10 && nav && !nav.querySelector('svg[aria-label="Configuración"], svg[aria-label="Settings"]'); i++) nav = nav.parentElement;
  const a = nav && [...nav.querySelectorAll('a[href^="/"]')].find((x) => x.querySelector('img'));
  const m = a?.getAttribute('href')?.match(/^\/([A-Za-z0-9._]+)\/$/);
  return m ? m[1].toLowerCase() : null;
}

function igSearchOpen() {
  const sel = 'input[aria-label="Términos de búsqueda"], input[aria-label="Search input"], input[placeholder="Buscar"], input[placeholder="Search"]';
  if (document.querySelector(sel)) return true;
  const icon = [...document.querySelectorAll('svg[aria-label]')].find((x) => /^(buscar|search)$/i.test(x.getAttribute('aria-label')));
  icon?.closest('a,[role="button"],[role="link"]')?.click();
  return false;
}

function igType(text) {
  const input = document.querySelector('input[aria-label="Términos de búsqueda"], input[aria-label="Search input"], input[placeholder="Buscar"], input[placeholder="Search"]');
  if (!input) return false;
  input.focus();
  // En una ventana de fondo focus() no dispara el evento y Instagram no abre la lista de resultados:
  // se lo avisamos a mano (React escucha focusin).
  if (!document.hasFocus() && text.length === 1) {
    input.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
    input.dispatchEvent(new FocusEvent('focus'));
  }
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value').set.call(input, text);
  input.dispatchEvent(new Event('input', { bubbles: true }));
  return true;
}

function igResults() {
  // Sin exigir role="link": según el ancho de la ventana Instagram arma la lista con otro marcado.
  const RESERVED = /^\/(popular|explore|reels?|direct|accounts|stories|p|tv|legal|about|web)\//;
  const input = document.querySelector('input[aria-label="Términos de búsqueda"], input[aria-label="Search input"], input[placeholder="Buscar"], input[placeholder="Search"]');
  if (!input) return [];
  // El panel del buscador: el primer ancestro del input que tiene links a perfiles (así no entra el feed de atrás).
  let box = input.parentElement;
  const isProfile = (a) => /^\/[A-Za-z0-9._]+\/$/.test(a.getAttribute('href')) && !RESERVED.test(a.getAttribute('href')) && (a.innerText || '').trim();
  while (box && box !== document.body && !box.querySelector('main') && ![...box.querySelectorAll('a[href^="/"]')].some(isProfile)) box = box.parentElement;
  if (!box || box === document.body || box.querySelector('main')) return [];
  const seen = new Map();
  for (const a of box.querySelectorAll('a[href^="/"]')) {
    const href = a.getAttribute('href');
    if (!/^\/[A-Za-z0-9._]+\/$/.test(href) || RESERVED.test(href)) continue;
    const lines = (a.innerText || '').split('\n').map((l) => l.trim()).filter(Boolean);
    if (!lines.length) continue;
    const handle = href.slice(1, -1).toLowerCase();
    if (!seen.has(handle)) seen.set(handle, { handle, name: lines[1] || '' });
  }
  return [...seen.values()].slice(0, 10);
}

// Qué había en pantalla cuando el buscador no trajo nada (para el log del batch).
function igSearchDebug() {
  const input = document.querySelector('input[aria-label="Términos de búsqueda"], input[aria-label="Search input"], input[placeholder="Buscar"], input[placeholder="Search"]');
  const links = [...document.querySelectorAll('a[href^="/"]')].filter((a) => /^\/[A-Za-z0-9._]+\/$/.test(a.getAttribute('href')));
  const panel = input?.closest('div[role="dialog"], section, nav')?.innerText || '';
  return `${location.pathname}, ${innerWidth}px, ${document.visibilityState}, foco ${document.hasFocus() ? 'sí' : 'no'}, buscador ${input ? `"${input.value}"` : 'no está'}, ${links.length} links de perfil, panel: ${panel.replace(/\s+/g, ' ').slice(0, 120)}`;
}

function igClick(handle) {
  const all = [...document.querySelectorAll(`a[href="/${handle}/" i]`)];
  const a = all.find((x) => x.offsetParent !== null) || all[0];
  if (!a) return false;
  a.click();
  return true;
}

function igScroll(dy) {
  if (dy < 0) window.scrollTo({ top: 0, behavior: 'smooth' });
  else window.scrollBy({ top: dy, behavior: 'smooth' });
  return true;
}

function igHome() {
  const icon = [...document.querySelectorAll('svg[aria-label]')].find((x) => /^(inicio|home)$/i.test(x.getAttribute('aria-label')));
  const a = icon?.closest('a');
  if (!a) return false;
  a.click();
  return true;
}

// Lee el perfil abierto: con expand abre la bio completa ("más") y avisa; si no, busca links de
// WhatsApp con número, un número en el texto y devuelve los links externos que vale la pena abrir.
function igProfileRead(handle, expand) {
  const body = document.body?.innerText || '';
  if (location.pathname.startsWith('/accounts/login')) return { status: 'login' };
  if (/(intent[aá] de nuevo más tarde|inténtalo de nuevo más tarde|try again later|restringimos|we restrict)/i.test(body)) return { status: 'blocked' };
  if (!location.pathname.toLowerCase().startsWith(`/${handle}/`)) return { status: 'loading' };
  if (/(esta página no está disponible|sorry, this page isn't available|page isn't available)/i.test(body)) return { status: 'not_found' };
  const header = document.querySelector('main header') || document.querySelector('header section');
  if (!header || !header.innerText.toLowerCase().includes(handle)) return { status: 'loading' };
  if (expand) {
    const more = [...header.querySelectorAll('div[role="button"], span')].find((e) => /^(más|more)$/i.test((e.innerText || '').trim()));
    if (more) { more.click(); return { status: 'expanding' }; }
  }
  const unwrap = (href) => {
    try {
      const u = new URL(href);
      if (u.hostname === 'l.instagram.com') return decodeURIComponent(u.searchParams.get('u') || href);
    } catch { /* href raro */ }
    return href;
  };
  const waNumber = (href) => {
    const m = href.match(/(?:wa\.me\/|whatsapp\.com\/send\/?\?(?:.*&)?phone=)\+?(\d{8,15})/i);
    return m ? m[1] : null;
  };
  // Links que no son la web del negocio: grupos de WhatsApp, Threads, Maps, otras cuentas de IG.
  const USELESS = /instagram\.com|threads\.(net|com)|chat\.whatsapp\.com|maps\.app\.goo\.gl|goo\.gl\/maps|google\.[a-z.]+\/maps|waze\.com/i;
  // wa.me/message/… y api.whatsapp.com/message/… (link de WhatsApp Business sin número): al abrirlo muestra el número.
  const rank = (h) => (/(wa\.me|whatsapp\.com)\/message\//i.test(h) ? 0 : /linktr\.ee|linkin\.bio|beacons\.ai|taplink|bio\.link|wa\.link/i.test(h) ? 1 : /facebook\.com/i.test(h) ? 3 : 2);
  const links = [...header.querySelectorAll('a[href]')].map((a) => unwrap(a.href)).filter((h) => /^https?:/i.test(h));
  const external = [...new Set(links.filter((h) => !USELESS.test(h)))].sort((a, b) => rank(a) - rank(b));
  // Para el puntaje de prospecto (leads del outbound): seguidores y si la bio dice que es WhatsApp.
  const fm = header.innerText.match(/([\d.,]+)\s*(mil|k|m)?\s+(seguidores|followers)/i);
  let followers = null;
  if (fm) {
    const u = (fm[2] || '').toLowerCase();
    const n = parseFloat(u ? fm[1].replace(',', '.') : fm[1].replace(/[.,]/g, ''));
    followers = Math.round(n * (u === 'mil' || u === 'k' ? 1e3 : u === 'm' ? 1e6 : 1));
  }
  const extra = { followers, links: external.map((h) => h.replace(/[?#].*$/, '')).slice(0, 5) };
  const wa = links.map(waNumber).find(Boolean);
  if (wa) return { status: 'ok', phone: wa, source: 'instagram_link', waLine: true, ...extra };
  // Número en la bio: preferir la línea que habla de WhatsApp / teléfono.
  const lines = header.innerText.split('\n');
  const isWa = (l) => /(whats|wsp|wpp|wa\b|📲)/i.test(l);
  const cand = [...lines.filter((l) => /(whats|wsp|wpp|wa\b|📲|📱|☎|📞|tel|cel|turnos|reservas)/i.test(l)), ...lines];
  for (const l of cand) {
    const m = l.match(/\+?\d[\d\s\-().]{7,}\d/);
    if (m && m[0].replace(/\D/g, '').length >= 8) return { status: 'ok', phone: m[0], source: 'instagram_bio', waLine: isWa(l), ...extra };
  }
  return { status: 'no_phone', waLine: lines.some(isWa), ...extra };
}

// Seguir: solo el botón del header (abajo están las "Sugerencias" con su propio "Seguir").
function igFollowClick() {
  const header = document.querySelector('main header') || document.querySelector('header section');
  if (!header) return 'no_button';
  const list = [...header.querySelectorAll('button, div[role="button"]')].map((el) => ({ el, text: (el.innerText || '').trim() }));
  if (list.some((b) => /^(siguiendo|following|solicitado|requested|pendiente)$/i.test(b.text))) return 'already';
  const btn = list.find((b) => /^(seguir|follow|seguir también|follow back)$/i.test(b.text));
  if (!btn) return 'no_button';
  btn.el.click();
  return 'clicked';
}

function igFollowState() {
  if (/(intent[aá] de nuevo más tarde|inténtalo de nuevo más tarde|try again later|restringimos|we restrict)/i.test(document.body?.innerText || '')) return 'blocked';
  const header = document.querySelector('main header') || document.querySelector('header section');
  const list = header ? [...header.querySelectorAll('button, div[role="button"]')].map((el) => (el.innerText || '').trim()) : [];
  return list.some((t) => /^(siguiendo|following|solicitado|requested|pendiente)$/i.test(t)) ? 'followed' : null;
}

// Busca WhatsApp / teléfono en una web (linktree y similares incluidos). En la página de un link de
// WhatsApp Business (wa.me/message/…) el número aparece en el texto.
function webRead() {
  const text = document.body?.innerText || '';
  if (/whatsapp\.com$/i.test(location.hostname)) {
    const m = text.match(/\+\d[\d\s\-()]{7,}\d/);
    return m ? { status: 'ok', phone: m[0], source: 'web_whatsapp' } : { status: 'no_phone' };
  }
  const hrefs = [...document.querySelectorAll('a[href]')].map((a) => a.href);
  for (const h of hrefs) {
    const m = h.match(/(?:wa\.me\/|whatsapp\.com\/send\/?\?(?:.*&)?phone=)\+?(\d{8,15})/i);
    if (m) return { status: 'ok', phone: m[1], source: 'web_whatsapp' };
  }
  const tel = hrefs.find((h) => h.startsWith('tel:') && h.replace(/\D/g, '').length >= 8);
  if (tel) return { status: 'ok', phone: decodeURIComponent(tel.slice(4)), source: 'web_tel' };
  const m = text.match(/(?:whats\s?app|wsp|wpp)[^\d+]{0,20}(\+?\d[\d\s\-().]{7,}\d)/i);
  if (m) return { status: 'ok', phone: m[1], source: 'web_texto' };
  return { status: 'no_phone' };
}

// Resultados de Google para "nombre ciudad": WhatsApp en algún link, teléfono de la ficha del negocio (panel de
// Maps), un tel:, o al menos su Instagram. Captcha o consentimiento = parar (no se clickea nada).
function googleRead() {
  const text = document.body?.innerText || '';
  if (location.hostname.startsWith('consent.')) return { status: 'captcha', detail: 'pantalla de consentimiento' };
  if (location.pathname.startsWith('/sorry') || document.querySelector('#captcha-form, iframe[src*="recaptcha"]')
      || /tr[aá]fico inusual|unusual traffic/i.test(text)) return { status: 'captcha', detail: 'captcha' };
  const real = [...document.querySelectorAll('a[href]')].map((a) => {
    try { const u = new URL(a.href); return u.pathname === '/url' ? (u.searchParams.get('q') || u.searchParams.get('url') || a.href) : a.href; }
    catch { return a.href; }
  });
  for (const h of real) {
    const m = h.match(/(?:wa\.me\/|whatsapp\.com\/send\/?\?(?:.*&)?phone=)\+?(\d{8,15})/i);
    if (m) return { status: 'ok', phone: m[1], source: 'google_wa' };
  }
  const panel = document.querySelector('[data-attrid*="phone"]');
  const pt = panel?.innerText?.match(/\+?\d[\d\s\-().]{7,}\d/);
  if (pt) return { status: 'ok', phone: pt[0], source: 'google_panel' };
  const tel = real.find((h) => h.startsWith('tel:') && h.replace(/\D/g, '').length >= 8);
  if (tel) return { status: 'ok', phone: decodeURIComponent(tel.slice(4)), source: 'google_tel' };
  const ig = real.map((h) => h.match(/^https?:\/\/(?:www\.)?instagram\.com\/([A-Za-z0-9_.]{2,30})\/?(?:[?#]|$)/i))
    .find((m) => m && !/^(p|reel|reels|explore|stories|accounts|tv|direct)$/i.test(m[1]));
  return { status: 'no_phone', handle: ig ? ig[1].toLowerCase() : null, results: document.querySelectorAll('#search a h3').length };
}

// Manda los resultados pendientes a sales-hub; si falla quedan para el próximo intento.
async function sync() {
  const s = await getState();
  if (!s.apiKey || s.unsynced.length === 0) return;
  const batch = s.unsynced.slice(0, 200);
  try {
    const r = await fetch(`${API}/finder-results`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey },
      body: JSON.stringify(batch)
    });
    if (r.status === 401) { await setState({ lastError: 'sales-hub rechazó la clave: copiala de nuevo desde Públicos.' }); return; }
    if (!r.ok) return;
    const fresh = await getState();
    const id = (u) => `${u.dataset}|${u.externalId}|${u.at}`;
    const sent = new Set(batch.map(id));
    await setState({ unsynced: fresh.unsynced.filter((u) => !sent.has(id(u))) });
  } catch { /* sin red: se reintenta con el próximo resultado */ }
}

// Pide a sales-hub el próximo negocio sin teléfono, de a uno: así el servidor decide siempre cuál
// sigue (prioridad, apps que ya llegaron a su tope, apps de esta extensión) y no hay cola local que filtrar.
async function refill() {
  const s = await getState();
  if (!s.apiKey || s.queue.length > 0) return;
  const skip = [...s.queue.map((q) => q.key), ...s.unsynced.map((u) => `${u.dataset}|${u.externalId}`)];
  const ask = async (onlyProducts) => {
    const r = await fetch(`${API}/finder-queue`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey },
      body: JSON.stringify({ limit: 1, skip, excludeProducts: appsDone(s), onlyProducts })
    });
    if (r.status === 401) { await setState({ lastError: 'sales-hub rechazó la clave: copiala de nuevo desde Públicos.' }); return null; }
    return r.ok ? r.json() : null;
  };
  try {
    const own = ACCOUNT_APP[s.igAccount];
    let items = await ask(own ? [own] : s.onlyApps);
    if (items === null) return;
    // Sin nada de su app, lee negocios de las otras (Eric 30/11: los activos de Crossfy de GymHero sin leer desde
    // octubre). Solo mira: seguir es solo para los de la app de la cuenta (followPending exige ACCOUNT_APP === app).
    if (!items.length && own) items = (await ask(APPS.filter((a) => a !== own))) || [];
    const fresh = await getState();
    const seen = new Set([...fresh.queue.map((q) => q.key), ...skip]);
    const add = items
      .map((i) => ({ key: `${i.dataset}|${i.externalId}`, app: i.productKey, dataset: i.dataset, externalId: i.externalId, name: i.name,
                     city: i.city || '', country: i.country || '', instagram: i.instagram || null, website: i.website || null,
                     igOnly: !!i.igOnly, igSearch: !!i.igSearch }))
      .filter((i) => !seen.has(i.key));
    if (add.length) await setState({ queue: [...fresh.queue, ...add] });
  } catch { /* sin red: se reintenta en el próximo turno */ }
}

// Instalada "descomprimida", los archivos se leen del disco: si la carpeta trae otra versión
// (git pull o el .zip nuevo copiado encima), se recarga sola sin pasar por chrome://extensions.
async function reloadIfUpdated() {
  try {
    const disk = await fetch(chrome.runtime.getURL('manifest.json'), { cache: 'no-store' }).then((r) => r.json());
    if (disk.version && disk.version !== chrome.runtime.getManifest().version) chrome.runtime.reload();
  } catch { /* carpeta a medio copiar: se reintenta en el próximo heartbeat */ }
}

// Estado de la extensión a sales-hub (Públicos lo muestra): versión, cuenta, qué está haciendo.
async function heartbeat() {
  await reloadIfUpdated();
  const st = await getState();
  // "Pausada a mano" con la extensión andando es una marca vieja: se limpia, si no la próxima vez que se corte no
  // se reanuda (14/12: quedó parada desde las 15:39). Y si la cortó el login de Instagram, no la pausó una persona.
  if (st.pausedByUser && (st.running || /^Instagram pide login/.test(st.lastError || ''))) {
    await setState({ pausedByUser: false, lastError: '' });
    st.pausedByUser = false;
  }
  if (!st.running && !st.pausedByUser) await ensureRunning();
  // Las colas de DM y de follow se reprograman solas al terminar cada paso: si el service worker se cortó en el medio,
  // la alarma no vuelve. El latido (cada 2 min, fijo) la rearma (15/12: la de follow no corrió en toda la tarde).
  if (st.running) {
    if (!(await chrome.alarms.get(DM_ALARM))) await dmSchedule(30_000);
    if (!(await chrome.alarms.get(FOLLOW_ALARM))) await followSchedule(45_000);
  }
  await watchdog();
  const s = await getState();
  if (!s.apiKey) return;
  const now = Date.now();
  const state = !s.running ? 'pausada'
    : now < s.blockedUntil ? 'bloqueada'
    : now < s.restUntil ? 'descansando'
    : !inWindow(s) ? 'fuera de horario'
    : igCount(s) >= s.dailyCap ? 'tope del día'
    : s.queue.length === 0 ? 'esperando batch'
    : 'trabajando';
  try {
    await fetch(`${API}/finder-heartbeat`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey },
      body: JSON.stringify({
        version: chrome.runtime.getManifest().version, account: s.igAccount || null, state,
        nextAt: s.nextAt ? new Date(s.nextAt).toISOString() : null,
        restUntil: s.restUntil > now ? new Date(s.restUntil).toISOString() : null,
        blockedUntil: s.blockedUntil > now ? new Date(s.blockedUntil).toISOString() : null,
        lastError: s.lastError || null, queue: s.queue.length, unsynced: s.unsynced.length,
        igToday: igCount(s), followsToday: followCount(s), current: s.queue[0]?.name || null,
        currentApp: s.queue[0]?.app || null, appToday: appDay(s).visits, appVisitCap: s.appVisitCap, dailyCap: s.dailyCap,
        hourStart: s.hourStart, hourEnd: s.hourEnd,
        googleToday: s.googleToday?.day === todayKey() ? s.googleToday.n : 0,
        googleBlockedUntil: s.googleBlockedUntil > now ? new Date(s.googleBlockedUntil).toISOString() : null,
        dmStatus: s.dmStatus || null, dmToday: s.dmToday?.day === todayKey() ? s.dmToday.n : 0,
        mapsToday: mapsCount(s), mapsStatus: s.mapsStatus || null,
        mapsBlockedUntil: s.mapsBlockedUntil > now ? new Date(s.mapsBlockedUntil).toISOString() : null
      })
    });
  } catch { /* sin red */ }
}

// ---- Un negocio por vez ----

async function lookup(item, s) {
  // Los leads del outbound (igOnly) no se siguen al leerlos: los sigue su propia cola (followTick), en orden de DM.
  let followPending = !item.igOnly && ACCOUNT_APP[s.igAccount] === item.app && canFollow(s, item.app);
  let followResult = null;
  // Cuentas de las plataformas (pie de las fichas de AgendaPro, Fresha…), no del negocio.
  let handle = PLATFORM_IG.test(item.instagram || '') ? null : item.instagram;
  let website = item.website;
  let igLinks = [];
  let igUsed = false;
  let googleUsed = false;
  let googleBlocked = false;
  // Historial de lo que va pasando, con fecha: lo guarda sales-hub en audience_leads.finder_log.
  const steps = [];
  const step = (name, result, detail) => steps.push({ step: name, result, detail: detail || null, at: new Date().toISOString() });
  const host = (u) => { try { return new URL(/^https?:/i.test(u) ? u : `https://${u}`).hostname; } catch { return String(u).slice(0, 60); } };
  // Lo último que se leyó del perfil (seguidores, links, si dice WhatsApp): va con el resultado.
  let igInfo = {};
  const done = (r) => ({ ...igInfo, ...r, steps, igUsed, googleUsed, googleBlocked, followResult });

  const tabs = await workTabs();
  const profile = async (h, results) => {
    let p;
    try { p = await igProfile(tabs.ig, h, followPending, results); }
    catch (e) { p = { status: 'error', error: String(e?.message || e) }; }
    step('ig_profile', p?.status || 'error', p?.status === 'ok' ? `@${h} · ${p.source}` : p?.error ? `@${h} · ${p.error}` : `@${h}`);
    if (p && (p.status === 'ok' || p.status === 'no_phone')) igInfo = { followers: p.followers ?? null, links: p.links || [], waLine: !!p.waLine };
    if (p?.follow) {
      step('ig_follow', p.follow, `@${h}`);
      followResult = p.follow;
      followPending = false;
    }
    return p;
  };
  const ready = async () => {
    igUsed = true;
    let st;
    try { st = await igReady(tabs.ig); } catch { st = 'error'; }
    return st;
  };

  // 1) Instagram (si el handle de la base ya no existe, se busca por nombre)
  let searchResults = null;
  if (handle) {
    const st = await ready();
    if (st === 'login' || st === 'blocked') return done({ status: st });
    const p = await profile(handle);
    if (p?.status === 'login' || p?.status === 'blocked') return done({ status: p.status });
    if (p?.status === 'ok') return done({ status: 'ok', phone: p.phone, source: p.source, instagram: handle, website });
    if (p?.status === 'not_found') handle = null;
    else igLinks = p?.links || [];
  }
  // Lead del outbound (sales-hub ya leyó su web y tiene teléfono): solo su Instagram y los links de la bio.
  // Sin buscar la cuenta por nombre (podría ser otra) y sin Google.
  // (salvo igSearch: no tenía Instagram y sales-hub pide buscarlo por nombre + zona; el servidor confirma que
  // sea el mismo negocio por teléfono o web antes de usarlo).
  if (item.igOnly && !item.igSearch && !handle) return done({ status: 'not_found', instagram: item.instagram || null });
  if (!handle && !igLinks.length) {
    const st = await ready();
    if (st === 'login' || st === 'blocked') return done({ status: st });
    let r;
    try { r = await igFind(tabs.ig, item.name, item.city || ''); }
    catch (e) { r = { status: 'error', error: String(e?.message || e) }; }
    step('ig_search', r?.status || 'error', r?.handle ? `"${item.name}" → @${r.handle}` : r?.error || `"${item.name}" · ${r?.seen ?? 0} resultados`);
    if (r?.status === 'error' && !website) return done({ status: 'error' });
    handle = r?.handle && r.handle !== (item.instagram || '').toLowerCase() ? r.handle : null;
    searchResults = r?.results || null;
  }
  if (handle && handle.toLowerCase() !== (item.instagram || '').toLowerCase()) {
    await sleep(rand(1500, 4000));
    const p = await profile(handle, searchResults);
    if (p?.status === 'login' || p?.status === 'blocked') return done({ status: p.status });
    if (p?.status === 'ok') return done({ status: 'ok', phone: p.phone, source: p.source, instagram: handle, website });
    igLinks = p?.links || [];
  }

  // 2) Web: primero un link de WhatsApp Business de la bio, después la web de la base y los demás links.
  const waMsg = igLinks.filter((h) => /(wa\.me|whatsapp\.com)\/message\//i.test(h));
  const sites = [...new Set([...waMsg, ...(item.igOnly ? [] : [website]), ...igLinks].filter(Boolean))].slice(0, 2);
  if (!sites.length) step('web', 'sin_web', 'no hay web ni links en la bio');
  for (const site of sites) {
    try {
      const w = await webVisit(tabs.web, site);
      step('web', w?.status || 'error', w?.status === 'ok' ? `${host(site)} · ${w.source}` : host(site));
      if (w?.status === 'ok') return done({ status: 'ok', phone: w.phone, source: w.source, instagram: handle, website: website || site });
    } catch (e) {
      step('web', 'error', `${host(site)} · ${String(e?.message || e).slice(0, 80)}`);
    }
  }
  website = website || sites.find((x) => !/whatsapp|wa\.me/i.test(x)) || null;
  if (item.igOnly) return done({ status: 'no_phone', instagram: handle, website });

  // 3) Google: el nombre tal cual + ciudad
  if (canGoogle(s)) {
    googleUsed = true;
    const q = `${item.name} ${item.city || ''}`.trim();
    let g;
    try { g = await googleSearch(tabs.web, q); }
    catch (e) { g = { status: 'error', error: String(e?.message || e) }; }
    step('google_search', g?.status || 'error',
      g?.status === 'ok' ? `"${q}" · ${g.source}` : g?.handle ? `"${q}" → @${g.handle}` : g?.detail || g?.error || `"${q}" · ${g?.results ?? 0} resultados`);
    if (g?.status === 'captcha') googleBlocked = true;
    else if (g?.status === 'ok') return done({ status: 'ok', phone: g.phone, source: g.source, instagram: handle, website });
    else if (g?.handle && !PLATFORM_IG.test(g.handle) && g.handle !== (handle || '').toLowerCase()) {
      const st = await ready();
      if (st === 'login' || st === 'blocked') return done({ status: st });
      await sleep(rand(1500, 4000));
      const p = await profile(g.handle);
      if (p?.status === 'login' || p?.status === 'blocked') return done({ status: p.status });
      if (p?.status === 'ok') return done({ status: 'ok', phone: p.phone, source: p.source, instagram: g.handle, website });
      if (p?.status !== 'not_found') handle = handle || g.handle;
    }
  }

  // 4) Queda para Google Places (servidor, automático con tope diario)
  return done({ status: 'google', instagram: handle, website });
}

// Mira qué cuenta de IG está activa; si cambió, descarta lo que tenía en cola para otra app. Devuelve la
// cuenta leída de la página ahora (null si no se pudo leer: sin sesión, Instagram no cargó).
async function checkAccount() {
  try {
    const tabs = await workTabs();
    if ((await igReady(tabs.ig)) !== 'ok') return null;
    const me = await run(tabs.ig, igWhoAmI);
    const s = await getState();
    if (me && me !== s.igAccount) {
      const app = ACCOUNT_APP[me];
      await setState({ igAccount: me, queue: app ? s.queue.filter((q) => q.app === app) : s.queue });
    }
    return me || null;
  } catch { return null; /* se vuelve a mirar en el próximo turno */ }
}

const LOOKUP_TIMEOUT_MS = 3 * 60_000;

// El paso de lectura con red: si revienta o se corta, igual queda agendado el próximo.
async function runGuarded() {
  await setState({ runStartedAt: Date.now() });
  try {
    await runOne();
  } catch (e) {
    await setState({ lastError: `fallo un paso: ${String(e?.message || e).slice(0, 120)}` });
    await schedule(60_000);
  } finally {
    await setState({ runStartedAt: 0 });
  }
}

// Vigilante (cada 2 min, en el latido): prendida, sin alarma de lectura y sin un paso en curso = el último paso
// murió sin agendar el siguiente (Chrome lo cortó). Se retoma sola en vez de quedar trabada hasta reiniciar Chrome.
async function watchdog() {
  const s = await getState();
  if (!s.apiKey || !s.running) return;
  if (await chrome.alarms.get(ALARM)) return;
  if (s.runStartedAt && Date.now() - s.runStartedAt < 6 * 60_000) return;
  if (s.igBusy?.owner === 'lookup') await setState({ igBusy: null });
  await setState({ runStartedAt: 0, lastError: 'se habia trabado la lectura: retomada sola' });
  await schedule(5_000);
}

async function runOne() {
  {
    const s0 = await getState();
    if (s0.running && inWindow(s0) && Date.now() >= s0.restUntil && Date.now() >= s0.blockedUntil) await checkAccount();
  }
  await refill();
  const s = await getState();
  if (!s.running || s.queue.length === 0) return schedule(0);
  if (Date.now() < s.blockedUntil || Date.now() < s.restUntil || !inWindow(s) || igCount(s) >= s.dailyCap) return schedule(0);
  if (s.queue.length === 0 && (s.onlyApps.length ? s.onlyApps : APPS).every((a) => appDone(s, a))) return schedule(0);

  // Ráfaga nueva si no hay una en curso o la anterior quedó vieja (cerró el horario, se apagó la compu).
  const now = Date.now();
  if (!s.sessionStart || now - s.sessionStart > s.sessionLen + s.restMax * 60_000) {
    await setState({ sessionStart: now, sessionLen: rand(s.workMin, s.workMax) * 60_000 });
  }

  const item = s.queue[0];
  // La pestaña de Instagram es una sola: si está mandando un DM, la lectura espera.
  if (!(await igLock('lookup'))) return schedule(45_000);
  let r;
  let error = '';
  try {
    // Chrome corta un evento del service worker a los 5 min: si una página se cuelga, el paso se cortaba sin
    // agendar el siguiente y la lectura quedaba muerta (02/12, 15:50: "Espacio Pilates Florida"). Con tope,
    // el negocio va a reintento y el paso termina siempre.
    r = await Promise.race([
      lookup(item, s),
      sleep(LOOKUP_TIMEOUT_MS).then(() => { throw new Error('se colgo la pagina (mas de 3 min)'); })
    ]);
    if (r.igUsed && Math.random() < 0.25) await igIdle((await workTabs()).ig).catch(() => {});
  } catch (e) {
    error = String(e?.message || e);
    r = { status: 'error', steps: [{ step: 'extension', result: 'error', detail: error.slice(0, 150), at: new Date().toISOString() }] };
  } finally {
    await igUnlock('lookup');
  }

  const fresh = await getState();
  const patch = { lastError: error };
  if (r.igUsed) patch.igToday = { day: todayKey(), n: igCount(fresh) + 1 };
  if (r.googleUsed) {
    const gn = fresh.googleToday?.day === todayKey() ? fresh.googleToday.n : 0;
    patch.googleToday = { day: todayKey(), n: gn + 1 };
  }
  if (r.googleBlocked) patch.googleBlockedUntil = Date.now() + 24 * 3_600_000;
  if (item.app && (r.igUsed || r.followResult === 'followed')) {
    const d = appDay(fresh);
    patch.appToday = {
      day: d.day,
      visits: { ...d.visits, [item.app]: (d.visits[item.app] || 0) + (r.igUsed ? 1 : 0) },
      follows: { ...d.follows, [item.app]: (d.follows[item.app] || 0) + (r.followResult === 'followed' ? 1 : 0) }
    };
  }
  if (r.followResult === 'followed') {
    patch.followToday = { day: todayKey(), n: followCount(fresh) + 1 };
    patch.lastFollowAt = Date.now();
  } else if (r.followResult === 'blocked') {
    patch.followBlockedUntil = Date.now() + 24 * 3_600_000; // deja de seguir 24 h, sigue buscando números
  }
  const at = new Date().toISOString();
  const base = { dataset: item.dataset, externalId: item.externalId, steps: r.steps || [], at };
  let send = null;

  if (r.status === 'blocked') {
    patch.blockedUntil = Date.now() + 24 * 3_600_000; // se deja en la cola y se para 24 h
    send = { ...base, status: 'blocked' };
  } else if (r.status === 'login') {
    // Antes se apagaba entera hasta que alguien la reanudara (14/12: a las 15:39 se cortó y nadie se enteró). Ahora
    // solo descansa la lectura; la cola de DMs intenta volver a entrar con el perfil guardado (recoverSession).
    patch.restUntil = Date.now() + 20 * 60_000;
    patch.sessionStart = 0;
    patch.lastError = 'Instagram cerró la sesión: la extensión intenta volver a entrar con la cuenta guardada.';
    send = { ...base, status: 'login' };
  } else {
    const prev = fresh.results[item.key];
    const fails = (prev?.status === 'error' ? prev.fails || 1 : 0) + (r.status === 'error' ? 1 : 0);
    patch.queue = fresh.queue.filter((q) => q.key !== item.key);
    const retry = r.status === 'error' && fails < 2;
    if (retry) patch.queue.push(item); // un reintento al final de la cola
    const res = { phone: r.phone || null, source: r.source || null, instagram: r.instagram || item.instagram || null,
                  website: r.website || item.website || null, status: r.status, fails, at: Date.now(),
                  followers: r.followers ?? null, links: r.links || null, waLine: r.waLine ?? null };
    patch.results = { ...fresh.results, [item.key]: res };
    send = { ...base, ...res, at, status: retry ? 'retry' : r.status };
  }
  patch.unsynced = [...fresh.unsynced, send].slice(-5000);
  // Terminó la ráfaga: descanso al azar antes de la próxima.
  if (fresh.sessionStart && Date.now() - fresh.sessionStart >= fresh.sessionLen) {
    patch.restUntil = Date.now() + rand(fresh.restMin, fresh.restMax) * 60_000;
    patch.sessionStart = 0;
  }
  await setState(patch);
  await sync();

  const [min, max] = r.igUsed || r.googleUsed ? [fresh.minGapSec, fresh.maxGapSec] : [3, 10];
  return schedule(rand(min, max) * 1000);
}

chrome.alarms.onAlarm.addListener((a) => {
  if (a.name === ALARM) runGuarded();
  if (a.name === 'heartbeat') heartbeat();
  if (a.name === DM_ALARM) dmTick();
  if (a.name === FOLLOW_ALARM) followTick();
  if (a.name === MAPS_ALARM) mapsTick();
});
chrome.alarms.create('heartbeat', { periodInMinutes: 2 });

chrome.runtime.onMessage.addListener((msg, _sender, reply) => {
  (async () => {
    if (msg.type === 'start') {
      await setState({ running: true, pausedByUser: false, lastError: '' });
      await schedule(3_000);
      await mapsSchedule(30_000);
    } else if (msg.type === 'pause') {
      await setState({ running: false, pausedByUser: true, nextAt: 0 });
      await chrome.alarms.clear(ALARM);
      heartbeat();
    } else if (msg.type === 'reschedule') {
      const s = await getState();
      if (s.running) await schedule(rand(s.minGapSec, s.maxGapSec) * 1000);
    } else if (msg.type === 'sync') {
      await sync();
    } else if (msg.type === 'unblock') {
      await setState({ blockedUntil: 0 });
      const s = await getState();
      if (s.running) await schedule(3_000);
    }
    reply({ ok: true });
  })();
  return true;
});

// Arranca sola en cuanto tiene la clave (salvo que la hayan pausado a mano) y rearma la alarma si
// Chrome se reinició o el service worker se recargó.
async function ensureRunning() {
  const s = await getState();
  // Pausada a mano (y sigue pausada): no se reanuda sola al reiniciar Chrome.
  if (!s.apiKey || (s.pausedByUser && !s.running)) return;
  if (!s.running) { await setState({ running: true }); await dmSchedule(30_000); await followSchedule(60_000); } // estaban en espera larga
  if (!(await chrome.alarms.get(ALARM))) await schedule(10_000);
  if (!(await chrome.alarms.get(DM_ALARM))) await dmSchedule(60_000);
  if (!(await chrome.alarms.get(FOLLOW_ALARM))) await followSchedule(120_000);
  if (!(await chrome.alarms.get(MAPS_ALARM))) await mapsSchedule(90_000);
}

chrome.runtime.onStartup.addListener(ensureRunning);
// Al actualizar, la cola local se vacía y se vuelve a pedir a sales-hub, que decide el orden (los
// resultados ya conseguidos se mantienen).
chrome.runtime.onInstalled.addListener(async (d) => {
  if (d.reason === 'update') await setState({ queue: [], dmHoldUntil: 0, dmFails: { n: 0, handle: '' }, switchBlocked: {} });
  // Eric 30/11: el tope por app pasa de 85 a 165 (el total de 250 por cuenta queda igual). Solo si seguía en el viejo.
  if (d.reason === 'update' && (await chrome.storage.local.get('appVisitCap')).appVisitCap === 85) await setState({ appVisitCap: 165 });
  await ensureRunning();
  if (d.reason === 'update') { await dmSchedule(30_000); await followSchedule(60_000); }
});
chrome.storage.onChanged.addListener((c) => { if (c.apiKey?.newValue) ensureRunning(); });


// ---- DMs en frío por Instagram (portado del userscript "SalesHub Maps Capture") ----

// Candado de la pestaña de Instagram: la lectura y el DM no la usan a la vez. Vence a los 5 min por si
// el service worker se murió con el candado tomado.
//
// Con prioridad (14/12): la lectura encadena perfiles y deja la pestaña libre unos segundos; un DM que reintenta cada
// minuto la encontraba siempre ocupada. El que no la consigue queda anotado (igWant) y, hasta que le toque, los de
// menos prioridad no la toman.
const IG_PRIORITY = { lookup: 0, follow: 1, dm: 2 };
const IG_WANT_MS = 3 * 60_000;
async function igLock(owner) {
  const s = await getState();
  const now = Date.now();
  const want = s.igWant && now - s.igWant.at < IG_WANT_MS ? s.igWant : null;
  if (want && IG_PRIORITY[want.owner] > IG_PRIORITY[owner]) return false;
  if (s.igBusy && s.igBusy.owner !== owner && now - s.igBusy.at < 5 * 60_000) {
    if (IG_PRIORITY[owner] > 0) await setState({ igWant: { owner, at: now } });
    return false;
  }
  await setState({ igBusy: { owner, at: now }, igWant: want?.owner === owner ? null : want });
  return true;
}
async function igUnlock(owner) {
  const s = await getState();
  if (s.igBusy?.owner === owner) await setState({ igBusy: null });
}

async function dmSchedule(ms) {
  await chrome.alarms.create(DM_ALARM, { when: Date.now() + Math.max(30_000, ms) });
}

async function dmTick() {
  await dmSchedule(12 * 60_000); // por si el paso se corta: se pisa al terminar
  const s = await getState();
  if (!s.apiKey || !s.running) return dmSchedule(15 * 60_000);
  // La pestaña de Instagram es una sola: se toma antes de pedir el DM (sales-hub reserva el lead 15 min).
  if (!(await igLock('dm'))) return dmSchedule(30_000);
  let wait;
  try { wait = await dmStep(s); }
  catch (e) {
    await setState({ dmStatus: `error: ${String(e?.message || e).slice(0, 150)}` });
    wait = 10 * 60_000;
  } finally { await igUnlock('dm'); }
  return dmSchedule(wait);
}

// Un paso de los DMs con la pestaña ya tomada. Devuelve en cuántos ms volver a mirar.
async function dmStep(s) {
  if (Date.now() < s.dmHoldUntil) return Math.min(s.dmHoldUntil - Date.now(), 30 * 60_000);
  // La cuenta se lee de la página cada vez, no de memoria: si alguien cambió de cuenta a mano, el DM de una app
  // no puede salir desde la cuenta de otra.
  const me = await checkAccount();
  if (!me) {
    const rec = await recoverSession(s);
    await setState({ dmStatus: rec.status });
    heartbeat();
    return rec.ok ? rand(40_000, 90_000) : 10 * 60_000;
  }
  // Las cuentas a las que no pudo entrar (clave, código) van en skip: sales-hub propone otra.
  const skip = Object.entries(s.switchBlocked || {}).filter(([, b]) => b && Date.now() < b.until).map(([a]) => a);
  let next;
  try {
    const r = await fetch(`${DM_API}/next?account=${encodeURIComponent(me)}${skip.length ? `&skip=${encodeURIComponent(skip.join(','))}` : ''}`,
      { headers: { 'X-Audience-Key': s.apiKey } });
    if (!r.ok) { await setState({ dmStatus: `sales-hub respondió ${r.status}` }); return 15 * 60_000; }
    next = await r.json();
  } catch { return 10 * 60_000; }
  if (!next?.leadId) {
    // Los DMs listos son de otra cuenta de este Chrome: cambia sola y vuelve a preguntar desde esa cuenta.
    if (next?.switchTo) {
      const switched = await autoSwitch(String(next.switchTo).toLowerCase(), me);
      heartbeat();
      if (switched) return rand(40_000, 90_000);
      // No pudo entrar a esa cuenta: ya quedó en skip, así que pregunta enseguida por la que sigue.
      const b = (await getState()).switchBlocked?.[String(next.switchTo).toLowerCase()];
      if (b && Date.now() < b.until && !skip.includes(String(next.switchTo).toLowerCase())) return 45_000;
      return Math.min(next?.waitSeconds || 600, 120) * 1000;
    }
    await setState({ dmStatus: next?.reason || 'nada para mandar' });
    // Máximo 2 min: las cuentas trabajan por turnos de una hora y el de la siguiente tiene que arrancar en punto.
    return Math.min(next?.waitSeconds || 600, 120) * 1000;
  }
  let res;
  try { res = await sendDm({ ...next, from: me }); }
  catch (e) { res = { ok: false, error: String(e?.message || e).slice(0, 200) }; }
  // Alguien cambió de cuenta en otra pestaña: no se mandó nada. El lead vuelve a la cola solo y se pregunta de nuevo.
  if (res.wrongAccount) {
    await setState({ dmStatus: `la cuenta activa cambió de @${me} a @${res.wrongAccount}: no se mandó nada, vuelve a preguntar` });
    await checkAccount();
    return 60_000;
  }
  // Falla de la extensión o de Instagram, no necesariamente del lead (24/11: con "no se pudo escribir el mensaje" se
  // le anotaba el error a un lead por minuto y se quemaba la cola). Se reintenta una vez el mismo perfil; si vuelve
  // a fallar se le anota a él y se sigue con otro; si el segundo también falla dos veces el problema es general y
  // los DMs frenan unas horas. La cuenta de fallas solo vuelve a cero cuando algo sale bien.
  if (!res.ok && !res.blocked && DM_OWN_FAILURES.test(res.error || '')) {
    const h = (await getState()).dmFails;
    const again = h.handle === next.handle;
    const n = h.n + 1;
    if (n >= DM_MAX_FAILS) {
      const until = Date.now() + DM_HOLD_H * 3_600_000;
      await setState({
        dmFails: { n: 0, handle: '' },
        dmHoldUntil: until,
        dmStatus: `DMs frenados hasta las ${new Date(until).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hour12: false })}: ${res.error} (con @${next.handle}; no es un problema del lead)`
      });
      heartbeat();
      return 30 * 60_000;
    }
    await setState({ dmFails: { n, handle: next.handle } });
    if (!again) {
      await setState({ dmStatus: `no salió el DM a @${next.handle}: ${res.error} · reintenta en un rato` });
      heartbeat();
      return 16 * 60_000; // la reserva del lead en sales-hub vence a los 15 min
    }
  } else {
    await setState({ dmFails: { n: 0, handle: '' } });
  }
  try {
    await fetch(`${DM_API}/${next.leadId}/result`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey },
      body: JSON.stringify({ ok: !!res.ok, blocked: !!res.blocked, error: res.error || null, text: next.text, follow: res.follow || null })
    });
  } catch { /* sin red: el lead vuelve a la cola cuando vence la reserva */ }
  const f = await getState();
  const n = f.dmToday?.day === todayKey() ? f.dmToday.n : 0;
  await setState({
    dmStatus: res.ok ? `${next.kind === 'follower' ? 'Bienvenida' : 'DM'} a @${next.handle} desde @${me}`
      : res.error === 'perfil_vacio' ? `@${next.handle} nos siguió pero el perfil está vacío: no se le escribe`
      : `DM a @${next.handle} falló: ${res.error}`,
    dmToday: { day: todayKey(), n: n + (res.ok ? 1 : 0) }
  });
  heartbeat();
  return res.blocked ? 6 * 3_600_000 : 60_000;
}

// Errores de sendDm que no dicen nada del lead.
const DM_OWN_FAILURES = /no se pudo escribir el mensaje|no se abrió el chat|el perfil no cargó|Instagram pide login/i;
const DM_HOLD_H = 3;
const DM_MAX_FAILS = 4; // dos perfiles distintos, dos intentos cada uno

// ---- Sesión cerrada ----

// Instagram a veces cierra la sesión del navegador y muestra las cuentas guardadas para entrar con un toque. Se
// elige la que tiene un DM listo (o la última que estuvo activa). Solo eso: si aparece un campo de contraseña, un
// código o una verificación no se toca nada y lo resuelve una persona. Pocas veces por día: si Instagram la cierra
// una y otra vez, insistir empeora las cosas.
const RECOVER_PER_DAY = 3;
const RECOVER_GAP_MIN = 20;
async function recoverSession(s) {
  const r = s.recovered?.day === todayKey() ? s.recovered : { day: todayKey(), n: 0, at: 0 };
  const tab = (await workTabs()).ig;
  await navigateTab(tab, 'https://www.instagram.com/').catch(() => {});
  const look = async () => run(tab, igSavedState, [Object.keys(ACCOUNT_APP)]).catch(() => null);
  const st = await until(tab, igSavedState, [Object.keys(ACCOUNT_APP)], (x) => !!x && x.state !== 'idle', 15_000, 800) || await look();
  if (st?.state === 'in') return { ok: true, status: 'La sesión de Instagram estaba abierta' };
  if (st?.state !== 'saved') {
    return { ok: false, status: st?.state === 'person'
      ? 'Instagram pide contraseña o verificación: hay que entrar a mano en el Chrome de efcloud.tech'
      : `No pude leer qué cuenta de Instagram está activa (la ventana muestra: ${st?.where || 'nada, la página no respondió'})` };
  }
  if (r.n >= RECOVER_PER_DAY) return { ok: false, status: `Instagram cerró la sesión ${r.n + 1} veces hoy: no insisto, hay que entrar a mano` };
  if (Date.now() - r.at < RECOVER_GAP_MIN * 60_000) return { ok: false, status: 'Instagram cerró la sesión: vuelve a intentar entrar en unos minutos' };
  let target = null;
  try {
    const q = await fetch(`${DM_API}/next?account=sin-sesion`, { headers: { 'X-Audience-Key': s.apiKey } });
    if (q.ok) target = String((await q.json())?.switchTo || '').toLowerCase() || null;
  } catch { /* sin red: se usa la última cuenta */ }
  target = [target, s.igAccount].find((a) => a && st.accounts.includes(a)) || null;
  if (!target) return { ok: false, status: `Instagram cerró la sesión y la cuenta que toca no está guardada (guardadas: ${st.accounts.join(', ')})` };
  await setState({ recovered: { day: r.day, n: r.n + 1, at: Date.now() } });
  await sleep(rand(1200, 2500));
  if ((await run(tab, igSavedPick, [target])) !== 'clicked') return { ok: false, status: `Instagram cerró la sesión y no pude elegir @${target}` };
  const back = await until(tab, igSavedState, [Object.keys(ACCOUNT_APP)], (x) => x?.state === 'in' || x?.state === 'person', 25_000, 1000);
  if (back?.state === 'in') { await checkAccount(); return { ok: true, status: `Instagram había cerrado la sesión: volvió a entrar a @${target}` }; }
  return { ok: false, status: back?.state === 'person' ? `Instagram pide contraseña o verificación para @${target}: hay que entrar a mano` : `Instagram cerró la sesión y no pudo volver a entrar a @${target}` };
}

// 'in' hay sesión · 'person' pide contraseña, código o verificación · 'saved' muestra las cuentas guardadas · 'idle'.
function igSavedState(known) {
  const shown = (el) => el.offsetParent !== null || el.getClientRects().length > 0;
  const body = document.body?.innerText || '';
  if (document.querySelector('a[href*="/direct/"]') || document.querySelector('svg[aria-label="Inicio"], svg[aria-label="Home"]')) return { state: 'in' };
  const secret = [...document.querySelectorAll('input[type="password"], input[name="verificationCode"], input[autocomplete="one-time-code"]')].some(shown);
  if (secret || /^\/(challenge|accounts\/suspended)/.test(location.pathname) || /confirmar tu identidad|confirm your identity|llave de acceso|passkey/i.test(body)) return { state: 'person' };
  const lines = new Set(body.split('\n').map((l) => l.trim().toLowerCase()));
  const accounts = known.filter((a) => lines.has(a));
  return accounts.length ? { state: 'saved', accounts }
    : { state: 'idle', where: `${location.host}${location.pathname} · ${document.readyState} · ${document.visibilityState} · ${innerWidth}px · "${body.replace(/\s+/g, ' ').trim().slice(0, 110)}"` };
}
function igSavedPick(target) {
  const text = (el) => (el.innerText || '').trim().toLowerCase();
  const hit = [...document.querySelectorAll('span, div, a, button')].find((el) => text(el) === target && ![...el.children].some((c) => text(c) === target));
  if (!hit) return 'not_listed';
  let row = hit.closest('[role="button"], [role="link"], button, a');
  for (let el = hit, i = 0; !row && el && i < 6; el = el.parentElement, i++) if (getComputedStyle(el).cursor === 'pointer') row = el;
  (row || hit).click();
  return 'clicked';
}

// ---- Cambio de cuenta solo ----

const SWITCH_RETRY_MIN = 30;      // falló por algo pasajero (no cargó, no encontró el menú)
const SWITCH_PERSON_RETRY_H = 1;  // lo tiene que resolver una persona (contraseña, código, cuenta sin agregar)

// Decide si cambia a la cuenta que tiene DMs listos y lo hace. true = quedó en esa cuenta.
async function autoSwitch(target, from) {
  const s = await getState();
  const now = Date.now();
  const hhmm = (ms) => new Date(ms).toLocaleTimeString('es-AR', { hour: '2-digit', minute: '2-digit', hour12: false });
  if (!s.autoSwitch) {
    await setState({ dmStatus: `Hay DMs listos en @${target} y la cuenta activa es @${from}: el cambio de cuenta solo está apagado` });
    return false;
  }
  const blocked = s.switchBlocked[target];
  if (blocked && now < blocked.until) {
    await setState({ dmStatus: `Hay DMs listos en @${target}; ${blocked.error || 'no pudo cambiar de cuenta'} · reintenta ${hhmm(blocked.until)}` });
    return false;
  }
  const gapEnds = s.lastSwitchAt + s.switchMinGapMin * 60_000;
  if (now < gapEnds) {
    await setState({ dmStatus: `Hay DMs listos en @${target}; cambia de cuenta a las ${hhmm(gapEnds)} (pausa entre cambios)` });
    return false;
  }
  let res;
  try { res = await switchAccount(target); }
  catch (e) { res = { ok: false, error: String(e?.message || e).slice(0, 200) }; }
  if (res.ok) {
    await setState({ lastSwitchAt: Date.now(), switchBlocked: { ...s.switchBlocked, [target]: undefined }, dmStatus: `Cambió de @${from} a @${target} para mandar los DMs` });
    await checkAccount();
    return true;
  }
  const error = `no pudo cambiar a @${target}: ${String(res.error || 'sin detalle').slice(0, 420)}`;
  await setState({
    switchBlocked: {
      ...s.switchBlocked,
      [target]: { until: Date.now() + (res.needsPerson ? SWITCH_PERSON_RETRY_H * 3_600_000 : SWITCH_RETRY_MIN * 60_000), error }
    },
    dmStatus: `Hay DMs listos en @${target}; ${error}`
  });
  return false;
}

// Cambia la cuenta activa con el selector de Instagram: Más (☰) → "Cambiar de cuenta" → la cuenta. Solo sirve
// entre cuentas ya agregadas en este Chrome. Si Instagram pide contraseña o un código no escribe nada: vuelve al
// inicio y avisa (needsPerson). Cada falla cuenta qué había en pantalla, para corregir sin adivinar.
async function switchAccount(target) {
  const tab = (await workTabs()).ig;
  const ready = await igReady(tab);
  if (ready === 'login') return { ok: false, needsPerson: true, error: 'Instagram pide login' };
  if (ready !== 'ok') return { ok: false, error: ready === 'blocked' ? 'Instagram muestra un aviso de bloqueo' : 'Instagram no cargó' };
  if ((await run(tab, igWhoAmI)) === target) return { ok: true };

  // Desde el inicio: así no queda un chat ni un buscador abiertos atrás del selector.
  await navigateTab(tab, 'https://www.instagram.com/').catch(() => {});
  if ((await igReady(tab)) !== 'ok') return { ok: false, error: 'Instagram no cargó el inicio' };
  await sleep(rand(1500, 3000));

  const settled = (x) => !!x && ['ok', 'needs_person', 'blocked'].includes(x.state);
  const debug = async () => (await run(tab, igSwitchDebug).catch(() => '')) || 'sin datos de la página';
  const backHome = () => navigateTab(tab, 'https://www.instagram.com/').catch(() => {});

  // 1) Abrir el selector de cuentas. "Más" se aprieta una sola vez (apretarlo de nuevo lo cierra); después se
  // espera a que el menú dibuje "Cambiar de cuenta".
  let st = null;
  let lastStep = '';
  let moreOpened = false;
  for (let i = 0; i < 7; i++) {
    st = await run(tab, igSwitchState, [target]).catch(() => null);
    if (st && st.state !== 'idle') break;
    lastStep = await run(tab, igSwitchOpen, [!moreOpened]).catch(() => 'none');
    if (lastStep === 'more') moreOpened = true;
    if (lastStep === 'none') break;
    await sleep(rand(1000, 1900));
  }
  if (st?.state === 'ok') return { ok: true };
  if (st?.state === 'blocked') return { ok: false, error: 'Instagram muestra un aviso de bloqueo' };
  if (st?.state !== 'dialog') {
    const d = await debug();
    await backHome();
    return { ok: false, error: `no se abrió el selector de cuentas (último paso: ${lastStep || 'ninguno'}) · ${d}` };
  }

  // 2) Elegir la cuenta.
  await sleep(rand(900, 1800));
  let picked = await run(tab, igSwitchPick, [target]);
  for (const old of PICKER_ALIAS[target] || []) {
    if (picked === 'clicked') break;
    picked = await run(tab, igSwitchPick, [old]);
  }
  if (picked !== 'clicked') {
    await backHome();
    return { ok: false, needsPerson: true, error: `@${target} no está agregada en este Chrome (cuentas del selector: ${(st.accounts || []).join(', ') || 'ninguna'})` };
  }

  // 3) Esperar a que Instagram recargue con la otra cuenta.
  let r = await until(tab, igSwitchState, [target], settled, 25_000, 1000);
  if (!settled(r)) {
    // Puede quedar una pantalla intermedia ("guardar tu información de inicio"): no se elige nada, se va al inicio.
    await backHome();
    r = await until(tab, igSwitchState, [target], settled, 20_000, 1000);
  }
  if (r?.state === 'ok') { await sleep(rand(3000, 6000)); return { ok: true }; }
  if (r?.state === 'needs_person') {
    await backHome();
    return { ok: false, needsPerson: true, error: `Instagram pide contraseña o código para entrar a @${target}: hay que entrar una vez a mano` };
  }
  if (r?.state === 'blocked') return { ok: false, error: 'Instagram muestra un aviso de bloqueo' };
  const d = await debug();
  await backHome();
  return { ok: false, error: `eligió @${target} pero la cuenta activa sigue siendo @${r?.me || '?'} · ${d}` };
}

// Funciones de página del cambio de cuenta (autocontenidas).

// { state, me, accounts }: 'ok' la cuenta activa ya es la buscada · 'dialog' el selector está abierto (accounts =
// las cuentas que lista) · 'needs_person' Instagram pide contraseña o código · 'blocked' · 'idle' nada de eso.
function igSwitchState(target) {
  const body = document.body?.innerText || '';
  if (/(intent[aá] de nuevo más tarde|inténtalo de nuevo más tarde|try again later|restringimos|we restrict)/i.test(body)) return { state: 'blocked' };
  const asksSecret = [...document.querySelectorAll('input[type="password"], input[name="verificationCode"], input[autocomplete="one-time-code"]')]
    .some((i) => i.offsetParent !== null);
  if (asksSecret || /^\/(accounts\/login|challenge|accounts\/suspended)/.test(location.pathname)) return { state: 'needs_person' };

  let nav = document.querySelector('svg[aria-label="Inicio"], svg[aria-label="Home"]')?.closest('a');
  for (let i = 0; i < 10 && nav && !nav.querySelector('svg[aria-label="Configuración"], svg[aria-label="Settings"]'); i++) nav = nav.parentElement;
  const link = nav && [...nav.querySelectorAll('a[href^="/"]')].find((x) => x.querySelector('img'));
  const me = link?.getAttribute('href')?.match(/^\/([A-Za-z0-9._]+)\/$/)?.[1]?.toLowerCase() || null;

  // El selector: un diálogo titulado "Cambiar de cuenta" (el menú "Más" también lo nombra, pero además trae "Salir").
  const lines = (el) => (el.innerText || '').split('\n').map((l) => l.trim()).filter(Boolean);
  const dialog = [...document.querySelectorAll('[role="dialog"]')].filter((d) => d.offsetParent !== null || d.getClientRects().length).find((d) => {
    const ls = lines(d);
    return ls.some((l) => /^(cambiar de cuenta|cambiar cuentas?|switch accounts?)$/i.test(l)) && !ls.some((l) => /^(salir|cerrar sesión|log ?out)$/i.test(l));
  });
  if (dialog) {
    const accounts = [...new Set(lines(dialog).map((l) => l.toLowerCase()).filter((l) => /^[a-z0-9._]{2,30}$/.test(l)))];
    return { state: 'dialog', me, accounts };
  }
  return { state: me === target ? 'ok' : 'idle', me };
}

// Un paso para abrir el selector: si "Cambiar de cuenta" está a la vista lo aprieta ('item'); si no y se
// permite, abre el menú "Más" ('more'); con el menú ya abierto y sin la opción, 'no_item'.
function igSwitchOpen(allowMore) {
  const text = (el) => (el.innerText || '').trim();
  const shown = (el) => el.offsetParent !== null || el.getClientRects().length > 0;
  const item = [...document.querySelectorAll('a, button, [role="button"], [role="link"], [role="menuitem"], span')]
    .filter(shown).find((el) => /^(cambiar de cuenta|cambiar cuentas?|switch accounts?)$/i.test(text(el)));
  if (item) { (item.closest('a, button, [role="button"], [role="link"], [role="menuitem"]') || item).click(); return 'item'; }
  if (!allowMore) return 'no_item';
  const icon = document.querySelector('svg[aria-label="Configuración"], svg[aria-label="Settings"], svg[aria-label="Más"], svg[aria-label="More"]');
  const more = icon?.closest('a, button, [role="button"], [role="link"]');
  if (more) { more.click(); return 'more'; }
  return 'none';
}

// Con el selector abierto, aprieta la fila de la cuenta buscada.
function igSwitchPick(target) {
  const text = (el) => (el.innerText || '').trim().toLowerCase();
  for (const d of document.querySelectorAll('[role="dialog"]')) {
    // El elemento más chico cuyo texto es exactamente el usuario.
    const hit = [...d.querySelectorAll('span, div, a, button')]
      .find((el) => text(el) === target && ![...el.children].some((c) => text(c) === target));
    if (!hit) continue;
    const row = hit.closest('[role="button"], button, a, label');
    (row && d.contains(row) ? row : hit).click();
    return 'clicked';
  }
  return 'not_listed';
}

// Qué había en pantalla cuando el cambio de cuenta no salió.
function igSwitchDebug() {
  const shown = (el) => el.offsetParent !== null || el.getClientRects().length > 0;
  const text = (el) => (el.innerText || '').replace(/\s+/g, ' ').trim();
  const dialogs = [...document.querySelectorAll('[role="dialog"]')].filter(shown).map((d) => text(d).slice(0, 140));
  const buttons = [...document.querySelectorAll('a, button, [role="button"], [role="link"], [role="menuitem"]')].filter(shown).map(text)
    .filter((t, i, all) => t && t.length < 40 && /cuenta|account|cambiar|switch|salir|log ?out/i.test(t) && all.indexOf(t) === i).slice(0, 8);
  const icons = [...new Set([...document.querySelectorAll('svg[aria-label]')].map((x) => x.getAttribute('aria-label')))].slice(0, 14);
  // El menú "Más" abierto: el bloque que contiene "Salir" (para ver cómo se llama ahí el cambio de cuenta).
  const clickable = 'a, button, [role="button"], [role="link"], [role="menuitem"]';
  let box = [...document.querySelectorAll(clickable)].filter(shown).find((el) => /^(salir|cerrar sesión|log ?out)$/i.test(text(el)))?.parentElement;
  for (let i = 0; i < 6 && box && box.querySelectorAll(clickable).length < 4; i++) box = box.parentElement;
  const menu = box ? text(box).slice(0, 180) : 'cerrado o sin "Salir"';
  return `${location.pathname}, ${innerWidth}px · menú: ${menu} · diálogos: ${dialogs.join(' | ') || 'ninguno'} · botones: ${buttons.join(', ') || 'ninguno'} · íconos: ${icons.join(', ')}`;
}

// ---- Cola de follow ----

async function followSchedule(ms) {
  await chrome.alarms.create(FOLLOW_ALARM, { when: Date.now() + Math.max(30_000, ms) });
}

async function followTick() {
  await followSchedule(12 * 60_000); // por si el paso se corta: se pisa al terminar
  const s = await getState();
  if (!s.apiKey || !s.running) return followSchedule(15 * 60_000);
  if (Date.now() < s.dmHoldUntil) return followSchedule(30 * 60_000);
  if (!(await igLock('follow'))) return followSchedule(35_000);
  let wait;
  try { wait = await followStep(s); }
  catch { wait = 10 * 60_000; }
  finally { await igUnlock('follow'); }
  return followSchedule(wait);
}

// Sigue a uno. Devuelve en cuántos ms volver a mirar. No cambia de cuenta: eso lo decide la cola de DMs.
async function followStep(s) {
  const me = await checkAccount();
  if (!me) return 10 * 60_000;
  const r = await fetch(`${DM_API}/next-follow?account=${encodeURIComponent(me)}&scan=true`, { headers: { 'X-Audience-Key': s.apiKey } });
  if (!r.ok) return 15 * 60_000;
  const next = await r.json();
  if (next?.scan) return readFollowers(s, me, next.stopAt || [], next.scanMax || 80);
  if (!next?.leadId) return Math.min(next?.waitSeconds || 900, 180) * 1000;
  const tab = (await workTabs()).ig;
  const handle = String(next.handle || '').toLowerCase();
  await navigateTab(tab, `https://www.instagram.com/${handle}/`).catch(() => {});
  const p = await until(tab, dmProfileState, [handle], (x) => x && x !== 'loading', 20_000, 600);
  let result = null;
  if (p === 'not_found' || p === 'blocked') result = p;
  else if (p === 'ok') {
    const now = await run(tab, igWhoAmI);
    if (now && now !== me) { await checkAccount(); return 60_000; } // se cambió de cuenta en otra pestaña
    await sleep(rand(2000, 5000));
    if (Math.random() < 0.6) { await run(tab, igScroll, [rand(250, 900)]); await sleep(rand(1500, 4000)); await run(tab, igScroll, [-10_000]); await sleep(rand(600, 1500)); }
    result = await followHere(tab);
  }
  if (!result) return 16 * 60_000; // el perfil no cargó: sales-hub lo vuelve a dar
  await fetch(`${DM_API}/${next.leadId}/follow-result`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey },
    body: JSON.stringify({ result })
  });
  return 60_000; // la pausa entre follows la pone sales-hub
}

// ---- Seguidores nuevos ----

// Lee la lista de seguidores de la cuenta activa (los más nuevos vienen arriba) y se la manda a sales-hub, que decide
// quiénes son nuevos. Baja hasta reencontrar a 3 de los que ya estaban arriba la vez anterior, o hasta `max` filas.
async function readFollowers(s, me, stopAt, max) {
  const tab = (await workTabs()).ig;
  const retry = 10 * 60_000; // sales-hub lo vuelve a pedir a la media hora
  await navigateTab(tab, `https://www.instagram.com/${me}/`).catch(() => {});
  if ((await until(tab, dmProfileState, [me], (x) => x && x !== 'loading', 20_000, 600)) !== 'ok') return retry;
  if ((await run(tab, igWhoAmI)) !== me) { await checkAccount(); return 60_000; }
  await sleep(rand(1500, 3500));
  if ((await run(tab, igFollowersOpen)) !== 'clicked') return retry;
  const known = new Set(stopAt);
  const names = [];
  let idle = 0;
  while (names.length < max && idle < 6) {
    await sleep(rand(1500, 3000));
    const page = await run(tab, igFollowersRead).catch(() => null);
    const fresh = (page || []).filter((n) => n !== me && !names.includes(n));
    names.push(...fresh);
    idle = fresh.length ? 0 : idle + 1;
    if (known.size && names.filter((n) => known.has(n)).length >= Math.min(3, known.size)) break;
    await run(tab, igFollowersScroll).catch(() => {});
  }
  await navigateTab(tab, 'https://www.instagram.com/').catch(() => {});
  if (!names.length) return retry;
  await fetch(`${DM_API}/followers`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey },
    body: JSON.stringify({ account: me, usernames: names.slice(0, max) })
  });
  return 60_000;
}

// Funciones de página de la lista de seguidores (autocontenidas). El diálogo también trae los botones "Eliminar" y
// "Seguir" de cada fila: acá no se toca ninguno.
function igFollowersOpen() {
  const a = [...document.querySelectorAll('main header a, main header [role="link"]')]
    .find((x) => /^[\d.,\s]+(mil|k|m|mill\.?)?\s*(seguidores?|followers?)$/i.test((x.innerText || '').replace(/\s+/g, ' ').trim()));
  if (!a) return 'none';
  a.click();
  return 'clicked';
}
function igFollowersRead() {
  const dialog = [...document.querySelectorAll('[role="dialog"]')].find((d) => /^(seguidores|followers)/i.test((d.innerText || '').trim()));
  if (!dialog) return null;
  const names = [];
  for (const a of dialog.querySelectorAll('a[href^="/"]')) {
    const n = a.getAttribute('href').match(/^\/([a-z0-9._]{1,30})\/$/i)?.[1]?.toLowerCase();
    if (n && !names.includes(n)) names.push(n);
  }
  return names;
}
function igFollowersScroll() {
  const dialog = [...document.querySelectorAll('[role="dialog"]')].find((d) => /^(seguidores|followers)/i.test((d.innerText || '').trim()));
  const rows = dialog ? [...dialog.querySelectorAll('a[href^="/"]')] : [];
  rows[rows.length - 1]?.scrollIntoView({ block: 'start' });
}

// ¿El perfil abierto está vacío? Sin publicaciones y con menos de 30 seguidores: casi siempre una cuenta falsa de las
// que llegan por los anuncios. Si no se puede leer, no se descarta a nadie.
function igEmptyProfile() {
  const text = (document.querySelector('main header')?.innerText || '').replace(/\s+/g, ' ');
  const num = (rx) => {
    const m = text.match(rx);
    if (!m) return null;
    if (m[2]) return 1000; // "1,2 mil", "3 M": alcanza con saber que son muchos
    return Number(m[1].replace(/[.,]/g, ''));
  };
  const posts = num(/([\d.,]+)\s*(mil|k|m)?\s*(?:publicaci[oó]n(?:es)?|posts?)\b/i);
  const followers = num(/([\d.,]+)\s*(mil|k|m)?\s*(?:seguidor(?:es)?|followers?)\b/i);
  return posts === 0 && followers !== null && followers < 30;
}

// Aprieta "Seguir" en el perfil que está abierto: 'followed' | 'already' | 'no_button' | 'blocked'.
async function followHere(tab) {
  const c = await run(tab, igFollowClick);
  if (c !== 'clicked') return c || 'no_button';
  const f = await until(tab, igFollowState, [], (x) => x === 'followed' || x === 'blocked', 8000);
  if (f === 'followed') {
    const s = await getState();
    await setState({ followToday: { day: todayKey(), n: followCount(s) + 1 }, lastFollowAt: Date.now() });
  }
  return f === 'followed' || f === 'blocked' ? f : 'no_button';
}

async function sendDm(job) {
  let follow = null;
  const res = await sendDmSteps(job, (f) => { follow = f; });
  return { ...res, follow };
}

async function sendDmSteps(job, onFollow) {
  const tabs = await workTabs();
  const st = await igReady(tabs.ig);
  if (st === 'login') return { ok: false, error: 'Instagram pide login' };
  if (st === 'blocked') return { ok: false, blocked: true, error: 'Instagram muestra un aviso de bloqueo' };
  const handle = String(job.handle || '').toLowerCase();
  await navigateTab(tabs.ig, `https://www.instagram.com/${handle}/`).catch(() => {});
  const p = await until(tabs.ig, dmProfileState, [handle], (r) => r && r !== 'loading', 20_000, 600);
  if (p === 'not_found') return { ok: false, error: 'el perfil no existe' };
  if (p === 'blocked') return { ok: false, blocked: true, error: 'Instagram muestra un aviso de bloqueo' };
  if (p !== 'ok') return { ok: false, error: 'el perfil no cargó' };
  // La cuenta se leyó antes de abrir el perfil, y esa página podía ser vieja (la cuenta se cambió a mano en otra
  // pestaña). Con el perfil recién cargado se confirma de nuevo: un DM de una app no sale desde la cuenta de otra.
  const now = await run(tabs.ig, igWhoAmI);
  if (now && now !== job.from) return { ok: false, wrongAccount: now, error: 'cambió la cuenta activa' };
  await sleep(rand(1500, 3500));
  // Seguidor nuevo: a las cuentas vacías (falsas) no se las sigue ni se les escribe.
  if (job.kind === 'follower' && (await run(tabs.ig, igEmptyProfile))) return { ok: false, error: 'perfil_vacio' };
  // Primero lo sigue (si todavía no lo seguimos) y después le escribe, en la misma visita.
  if (job.follow) {
    const f = await followHere(tabs.ig);
    onFollow(f);
    if (f === 'blocked') return { ok: false, blocked: true, error: 'Instagram frenó el follow' };
    await sleep(rand(3000, 7000));
  }
  let opened = await run(tabs.ig, dmOpenChat);
  if (opened === 'menu') {
    await sleep(rand(800, 1500));
    opened = await run(tabs.ig, dmOpenChatFromMenu);
  }
  if (opened !== 'clicked') return { ok: false, error: 'el perfil no permite mandar mensajes' };
  const box = await until(tabs.ig, dmBoxState, [], (r) => r === 'ready' || r === 'blocked', 20_000, 700);
  if (box === 'blocked') return { ok: false, blocked: true, error: 'Instagram muestra un aviso de bloqueo' };
  if (box !== 'ready') return { ok: false, error: 'no se abrió el chat' };
  await sleep(rand(1000, 2500));
  // El cuadro de Instagram (Lexical) dibuja el texto un instante DESPUÉS del evento, y la ventana de trabajo no
  // tiene el foco: se prueba un método por vez (escribir, pegar, beforeinput) y se mira el cuadro con espera.
  // Solo se manda si quedó exactamente el texto; con cualquier otra cosa escrita no se manda nada.
  const flat = (t) => String(t || '').replace(/\s+/g, ' ').trim();
  const want = flat(job.text);
  const tried = [];
  let got = '';
  for (const method of [0, 1, 2]) {
    tried.push(await run(tabs.ig, dmType, [job.text, method]));
    got = flat(await until(tabs.ig, dmTyped, [], Boolean, 3500, 350));
    if (got) break;
  }
  if (got !== want) {
    const where = await run(tabs.ig, dmTypeDebug).catch(() => '');
    return { ok: false, error: `no se pudo escribir el mensaje (${got ? `quedó otro texto: "${got.slice(0, 60)}"` : 'el cuadro quedó vacío'}; probé ${tried.join(', ')}; ${where})` };
  }
  await sleep(rand(800, 2000));
  await run(tabs.ig, dmSend);
  const sent = await until(tabs.ig, dmSentState, [String(job.text).slice(0, 40)], (r) => r === 'ok' || r === 'blocked', 15_000, 700);
  if (sent === 'blocked') return { ok: false, blocked: true, error: 'Instagram muestra un aviso de bloqueo' };
  // Sin confirmación no se reintenta: mejor perder uno que mandarle dos veces al mismo.
  if (sent !== 'ok') return { ok: false, error: 'no se pudo confirmar el envío' };
  return { ok: true };
}

// Funciones de página (se inyectan en la pestaña de Instagram; tienen que ser autocontenidas).
function dmProfileState(handle) {
  const body = document.body?.innerText || '';
  if (/int[eé]ntalo de nuevo m[aá]s tarde|intent[aá] de nuevo m[aá]s tarde|try again later|restringimos|we restrict|acci[oó]n bloqueada|action blocked/i.test(body)) return 'blocked';
  if (!location.pathname.toLowerCase().startsWith(`/${handle}/`)) return 'loading';
  if (/(esta página no está disponible|esta pagina no esta disponible|isn't available)/i.test(body)) return 'not_found';
  const header = document.querySelector('main header') || document.querySelector('header section');
  return header && header.innerText.toLowerCase().includes(handle) ? 'ok' : 'loading';
}
function dmOpenChat() {
  const find = (rx) => [...document.querySelectorAll('div[role="button"], button, a[role="link"]')]
    .find((b) => rx.test((b.innerText || b.getAttribute('aria-label') || '').trim()));
  const btn = find(/^(enviar mensaje|mensaje|message|send message)$/i);
  if (btn) { btn.click(); return 'clicked'; }
  // Algunos perfiles lo esconden en el menú "...".
  const more = document.querySelector('header svg[aria-label="Opciones"], header svg[aria-label="Options"]')?.closest('div[role="button"], button');
  if (more) { more.click(); return 'menu'; }
  return 'none';
}
function dmOpenChatFromMenu() {
  const b = [...document.querySelectorAll('div[role="button"], button')].find((x) => /^(enviar mensaje|send message)$/i.test((x.innerText || '').trim()));
  if (b) { b.click(); return 'clicked'; }
  return 'none';
}
function dmBoxState() {
  const body = document.body?.innerText || '';
  if (/int[eé]ntalo de nuevo m[aá]s tarde|intent[aá] de nuevo m[aá]s tarde|try again later|restringimos|we restrict|acci[oó]n bloqueada|action blocked|limitamos la frecuencia|we limit how often/i.test(body)) return 'blocked';
  const notNow = [...document.querySelectorAll('div[role="button"], button')].find((b) => /^(ahora no|not now)$/i.test((b.innerText || '').trim()));
  if (notNow) notNow.click();
  // Cuentas de creadores: antes del chat hay que elegir entre mensaje prioritario (colaboraciones) y solicitud común.
  const request = [...document.querySelectorAll('[role="dialog"] div[role="button"], [role="dialog"] button')]
    .find((b) => /^(enviar solicitud de mensaje|send message request)$/i.test((b.innerText || '').trim()));
  if (request) request.click();
  return document.querySelector('div[role="textbox"][contenteditable="true"]') ? 'ready' : 'waiting';
}
// Escribe en el cuadro del chat con un método: 0 execCommand (como tipear), 1 pegar, 2 beforeinput. No dice si
// quedó escrito: eso se mira después con dmTyped (el editor actualiza el cuadro un instante más tarde).
function dmType(text, method) {
  const input = document.querySelector('div[role="textbox"][contenteditable="true"]');
  if (!input) return 'sin cuadro';
  const clean = String(text).replace(/\s*\n\s*/g, ' ');
  input.focus();
  // En una ventana de fondo focus() no dispara los eventos: se avisan a mano (React y Lexical escuchan focusin).
  if (!document.hasFocus()) {
    input.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
    input.dispatchEvent(new FocusEvent('focus'));
  }
  // El cursor, adentro del cuadro y al final.
  const range = document.createRange();
  range.selectNodeContents(input);
  range.collapse(false);
  const sel = window.getSelection();
  sel.removeAllRanges();
  sel.addRange(range);
  if (method === 0) return document.execCommand('insertText', false, clean) ? 'escribir' : 'escribir (rechazado)';
  if (method === 1) {
    const data = new DataTransfer();
    data.setData('text/plain', clean);
    input.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    return 'pegar';
  }
  input.dispatchEvent(new InputEvent('beforeinput', { inputType: 'insertText', data: clean, bubbles: true, cancelable: true }));
  return 'beforeinput';
}
// Lo que hay escrito en el cuadro del chat ahora.
function dmTyped() {
  const input = document.querySelector('div[role="textbox"][contenteditable="true"]');
  return (input?.innerText || '').replace(/\s+/g, ' ').trim();
}
// Cómo estaba la página cuando no se pudo escribir.
function dmTypeDebug() {
  const input = document.querySelector('div[role="textbox"][contenteditable="true"]');
  const attrs = input ? [...input.attributes].map((a) => a.name).filter((n) => /lexical|aria-|data-/.test(n)).slice(0, 6).join(' ') : 'sin cuadro';
  return `${location.pathname.slice(0, 30)}, foco ${document.hasFocus() ? 'sí' : 'no'}, ${document.visibilityState}, activo ${document.activeElement === input ? 'el cuadro' : (document.activeElement?.tagName || '?')}, cuadro: ${attrs}`;
}
function dmSend() {
  const b = [...document.querySelectorAll('div[role="button"], button')].find((x) => /^(enviar|send)$/i.test((x.innerText || x.getAttribute('aria-label') || '').trim()));
  if (b) { b.click(); return 'button'; }
  const input = document.querySelector('div[role="textbox"][contenteditable="true"]');
  if (input) { input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true })); return 'enter'; }
  return 'none';
}
function dmSentState(probe) {
  const body = document.body?.innerText || '';
  if (/int[eé]ntalo de nuevo m[aá]s tarde|intent[aá] de nuevo m[aá]s tarde|try again later|restringimos|we restrict|acci[oó]n bloqueada|action blocked|limitamos la frecuencia|we limit how often/i.test(body)) return 'blocked';
  const box = document.querySelector('div[role="textbox"][contenteditable="true"]');
  const cleared = !(box?.innerText || '').trim();
  return cleared && body.includes(probe) ? 'ok' : 'waiting';
}

// ---- Búsquedas en Google Maps para el piloto automático del outbound (EFCloud) ----
// sales-hub elige qué buscar (rubro del nomenclador de ARCA × ciudad, por lo que viene rindiendo) y la extensión lo
// hace en una ventana propia de Maps, como una persona: abre la búsqueda, baja por la lista y abre la ficha de cada
// negocio para leer teléfono, web, dirección, rubro, nota e Instagram. Devuelve todo a sales-hub, que carga los leads,
// los analiza y los puntúa. Es independiente de Instagram y de los DMs (otra ventana, otra alarma). Si Google muestra
// captcha o la pantalla de consentimiento, no busca por 24 h (nunca se saltea).

const MAPS_ALARM = 'next-maps';
const MAPS_GAP_MIN = [3, 7];      // minutos entre búsquedas, al azar
const MAPS_IDLE_MIN = 10;         // sales-hub no tiene búsqueda para dar: vuelve a preguntar en 10 min

const mapsCount = (s) => (s.mapsToday?.day === todayKey() ? s.mapsToday.n : 0);

async function mapsSchedule(ms) {
  await chrome.alarms.create(MAPS_ALARM, { when: Date.now() + Math.max(30_000, ms) });
}

async function mapsTick() {
  const s = await getState();
  if (!s.apiKey || !s.running || s.mapsOn === false) return mapsSchedule(15 * 60_000);
  if (Date.now() < (s.mapsBlockedUntil || 0)) return mapsSchedule(Math.min(s.mapsBlockedUntil - Date.now() + 60_000, 60 * 60_000));
  let wait;
  try { wait = await mapsStep(s); }
  catch (e) {
    await setState({ mapsStatus: `error: ${String(e?.message || e).slice(0, 150)}` });
    wait = MAPS_IDLE_MIN * 60_000;
  }
  return mapsSchedule(wait);
}

// Ventana propia para Maps, con la pestaña a la vista: Maps carga más resultados al bajar por la lista.
async function mapsTab() {
  const s = await getState();
  if (s.mapsTabId) {
    try { const t = await chrome.tabs.get(s.mapsTabId); if (t) return t.id; } catch { /* la cerraron */ }
  }
  const win = await chrome.windows.create({ url: 'about:blank', focused: false, width: 1200, height: 900 });
  const id = win.tabs[0].id;
  await chrome.tabs.update(id, { autoDiscardable: false });
  await setState({ mapsTabId: id });
  return id;
}

// Una búsqueda: pide a sales-hub, la hace en Maps y devuelve lo leído. Devuelve en cuántos ms volver a pedir.
async function mapsStep(s) {
  const headers = { 'Content-Type': 'application/json', 'X-Audience-Key': s.apiKey };
  const r = await fetch(`${API}/maps-next`, {
    method: 'POST', headers,
    body: JSON.stringify({ account: s.igAccount || null, version: chrome.runtime.getManifest().version })
  });
  if (r.status === 401) { await setState({ mapsStatus: 'sales-hub rechazó la clave' }); return 30 * 60_000; }
  if (r.status === 204) { await setState({ mapsStatus: 'sin búsquedas para hacer ahora' }); return MAPS_IDLE_MIN * 60_000; }
  if (!r.ok) { await setState({ mapsStatus: `sales-hub respondió ${r.status}` }); return MAPS_IDLE_MIN * 60_000; }
  const task = await r.json();
  await setState({ mapsStatus: `buscando "${task.term}" en ${task.zoneLabel}` });
  heartbeat();

  let result;
  try { result = await mapsSearch(task); }
  catch (e) { result = { status: 'error', detail: String(e?.message || e).slice(0, 200), items: [] }; }

  await fetch(`${API}/maps-result`, {
    method: 'POST', headers,
    body: JSON.stringify({ taskId: task.taskId, status: result.status, detail: result.detail || null, items: result.items })
  }).catch(() => { /* sin red: sales-hub la da por fallida a los 30 min y se puede repetir */ });

  const fresh = await getState();
  const patch = {
    mapsToday: { day: todayKey(), n: mapsCount(fresh) + 1 },
    mapsStatus: result.status === 'ok'
      ? `"${task.term}" en ${task.zoneLabel}: ${result.items.length} negocios leídos`
      : `"${task.term}" en ${task.zoneLabel}: ${result.status}${result.detail ? ` (${result.detail})` : ''}`
  };
  if (result.status === 'blocked') patch.mapsBlockedUntil = Date.now() + 24 * 3600_000;
  await setState(patch);
  heartbeat();
  return rand(MAPS_GAP_MIN[0], MAPS_GAP_MIN[1]) * 60_000;
}

async function mapsSearch(task) {
  const tab = await mapsTab();
  try {
    await navigateTab(tab, `https://www.google.com/maps/search/${encodeURIComponent(task.query)}?hl=es`, 45_000);
    const st = await until(tab, mapsState, [], (x) => x && x.state !== 'loading', 25_000, 800);
    if (!st || st.state === 'loading') return { status: 'error', detail: 'Maps no cargó la búsqueda', items: [] };
    if (st.state === 'blocked') return { status: 'blocked', detail: st.detail, items: [] };
    if (st.state === 'empty') return { status: 'ok', items: [] };
    if (st.state === 'place') {
      // Un solo resultado: Maps abre la ficha directo.
      const d = await until(tab, mapsDetail, [null], (x) => x && x.ready, 10_000, 500);
      return { status: 'ok', items: d ? [mapsItem(d, null)] : [] };
    }
    // Lista: bajar hasta tener los que pide sales-hub (o hasta que Maps no cargue más).
    let last = -1, stable = 0;
    for (let i = 0; i < 30; i++) {
      const sc = await run(tab, mapsScroll);
      if (!sc || sc.count >= task.max || sc.end) break;
      if (sc.count === last) { if (++stable >= 3) break; } else { stable = 0; last = sc.count; }
      await sleep(rand(1200, 2200));
    }
    const list = (await run(tab, mapsList, [task.max])) || [];
    const items = [];
    for (const card of list) {
      // La ficha de cada negocio: clic en el resultado (la lista queda al costado), con un reintento.
      let d = null;
      for (let attempt = 0; attempt < 2 && !(d && d.ready); attempt++) {
        if (!(await run(tab, mapsOpen, [card.href]).catch(() => false))) break;
        d = await until(tab, mapsDetail, [card.name], (x) => x && x.ready, 10_000, 400);
      }
      items.push(mapsItem(d && d.ready ? d : null, card));
      const chk = await run(tab, mapsState).catch(() => null);
      if (chk?.state === 'blocked') return { status: 'blocked', detail: chk.detail, items };
      await sleep(rand(900, 2000));
    }
    return { status: 'ok', items };
  } finally {
    chrome.tabs.update(tab, { url: 'about:blank' }).catch(() => {});
  }
}

// Lo que va a sales-hub por negocio (ProspectService.CapturedPlace): la ficha manda; la tarjeta de la lista completa.
function mapsItem(d, card) {
  return {
    name: d?.name || card?.name || '',
    phone: d?.phone || card?.phone || null,
    website: d?.website || null,
    address: d?.address || null,
    category: d?.category || null,
    rating: d?.rating ?? card?.rating ?? null,
    reviews: d?.reviews ?? card?.reviews ?? null,
    latitude: d?.latitude ?? null,
    longitude: d?.longitude ?? null,
    closed: !!(d?.closed || card?.closed),
    mapsUrl: d?.mapsUrl || card?.href || null,
    instagramHandle: d?.instagramHandle || null
  };
}

// ---- Funciones que corren DENTRO de Google Maps (instantáneas, no pueden usar nada de afuera) ----

function mapsState() {
  const text = document.body?.innerText || '';
  if (location.hostname.startsWith('consent.')) return { state: 'blocked', detail: 'pantalla de consentimiento de Google' };
  if (location.pathname.startsWith('/sorry') || document.querySelector('#captcha-form, iframe[src*="recaptcha"]')
      || /tr[aá]fico inusual|unusual traffic/i.test(text)) return { state: 'blocked', detail: 'captcha' };
  const feed = document.querySelector('div[role="feed"]');
  if (feed && feed.querySelector('a[href*="/maps/place/"]')) return { state: 'feed' };
  if (/\/maps\/place\//.test(location.pathname) && document.querySelector('div[role="main"][aria-label] h1, h1')) return { state: 'place' };
  if (/no se encontraron resultados|no encontramos resultados|did not match any|no results found|no encuentra/i.test(text)) return { state: 'empty' };
  return { state: 'loading' };
}

function mapsScroll() {
  const feed = document.querySelector('div[role="feed"]');
  if (!feed) return { count: 0, end: true };
  feed.scrollTop = feed.scrollHeight;
  feed.dispatchEvent(new Event('scroll'));
  return {
    count: feed.querySelectorAll('a[href*="/maps/place/"]').length,
    end: /llegado al final|reached the end|final de la lista|end of the list/i.test(feed.innerText || '')
  };
}

function mapsList(max) {
  const out = [];
  const seen = new Set();
  for (const a of document.querySelectorAll('div[role="feed"] a[href*="/maps/place/"]')) {
    const href = a.href;
    if (!href || seen.has(href)) continue;
    seen.add(href);
    const card = a.closest('div[role="article"]') || a.parentElement;
    const text = (card?.innerText || '').replace(/\s+/g, ' ').trim();
    if (/\b(Patrocinado|Sponsored)\b/.test(text)) continue;
    const name = a.getAttribute('aria-label') || card?.querySelector('[role="heading"]')?.innerText?.trim();
    if (!name) continue;
    const rm = text.match(/(\d+[.,]\d)\s*\((\d[\d.,]*)\)/);
    const phone = text.split(' · ').map((p) => p.trim()).find((p) => /^\+?\d[\d\s-]{7,}\d$/.test(p)) || null;
    out.push({
      name, href, phone,
      rating: rm ? parseFloat(rm[1].replace(',', '.')) : null,
      reviews: rm ? parseInt(rm[2].replace(/[.,]/g, ''), 10) : null,
      closed: /Cerrado permanentemente|Cerrado temporalmente|Permanently closed|Temporarily closed/i.test(text)
    });
    if (out.length >= max) break;
  }
  return out;
}

function mapsOpen(href) {
  const a = [...document.querySelectorAll('div[role="feed"] a[href*="/maps/place/"]')].find((x) => x.href === href);
  if (!a) return false;
  a.scrollIntoView({ block: 'center' });
  a.click();
  return true;
}

function mapsDetail(expected) {
  const norm = (x) => (x || '').trim().toLowerCase();
  const mains = [...document.querySelectorAll('div[role="main"][aria-label]')];
  const main = expected
    ? mains.find((m) => norm(m.getAttribute('aria-label')) === norm(expected))
    : mains.find((m) => !/resultados|results|^mapa$|^map$/i.test(m.getAttribute('aria-label') || ''));
  if (!main) return null;
  const phoneBtn = main.querySelector('button[data-item-id^="phone"], a[data-item-id^="phone"]');
  const tel = (phoneBtn?.getAttribute('data-item-id') || '').match(/tel:(.+)$/);
  const clean = (t) => (t || '').replace(/[\uE000-\uF8FF]/g, '').replace(/\s+/g, ' ').trim() || null;
  const phone = tel ? tel[1] : clean(phoneBtn?.innerText);
  const website = main.querySelector('a[data-item-id="authority"]')?.href || null;
  const address = clean(main.querySelector('button[data-item-id="address"]')?.innerText);
  const category = main.querySelector('button[jsaction*="category"]')?.innerText?.trim() || null;
  const rl = main.querySelector('[aria-label*="estrellas"], [aria-label*="stars"]')?.getAttribute('aria-label') || '';
  const rm = rl.match(/(\d+[.,]?\d*)/);
  const rv = [...main.querySelectorAll('[aria-label*="reseñas"], [aria-label*="reviews"]')]
    .map((e) => e.getAttribute('aria-label') || '').find((t) => /\d/.test(t)) || '';
  const rvm = rv.match(/(\d[\d.,]*)/);
  const ll = location.href.match(/!3d(-?\d+\.\d+)!4d(-?\d+\.\d+)/);
  const instagramHandle = [website, ...[...main.querySelectorAll('a[href*="instagram.com/"]')].map((x) => x.href)]
    .filter(Boolean)
    .map((u) => (u.match(/instagram\.com\/([A-Za-z0-9_.]{2,30})/) || [])[1])
    .find((h) => h && !/^(p|reel|reels|explore|stories|accounts)$/i.test(h)) || null;
  return {
    ready: !!main.querySelector('button[data-item-id="address"], button[data-item-id^="phone"], a[data-item-id="authority"]'),
    name: main.getAttribute('aria-label'),
    phone, website, address, category,
    rating: rm ? parseFloat(rm[1].replace(',', '.')) : null,
    reviews: rvm ? parseInt(rvm[1].replace(/[.,]/g, ''), 10) : null,
    latitude: ll ? parseFloat(ll[1]) : null,
    longitude: ll ? parseFloat(ll[2]) : null,
    instagramHandle,
    closed: /Cerrado permanentemente|Cerrado temporalmente|Permanently closed|Temporarily closed/i.test(main.innerText || ''),
    mapsUrl: location.href.split('?')[0]
  };
}
