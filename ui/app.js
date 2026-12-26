'use strict';
/* FanDeck UI. The C# host owns the hardware; this page owns editing the config.
   Host → page: init / config / live / startup / error.  Page → host: ready / setConfig / startup / openFolder / restoreBios. */

const $ = (s, el = document) => el.querySelector(s);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const uid = () => Math.random().toString(16).slice(2, 10);
const fmt = (v, d = 0) => (v == null || Number.isNaN(v) ? '—' : Number(v).toFixed(d));

const ICON = {
  fan: '<svg class="ic fan-ic" viewBox="0 0 24 24"><g class="blades"><path d="M12 12c0-4 1-8 4-8s3 4-4 8z"/><path d="M12 12c3.5 2 6 5.4 4.5 8s-5 .2-4.5-8z"/><path d="M12 12c-3.5 2-7.6 2.6-8.5 0s3.5-4 8.5 0z"/></g><circle cx="12" cy="12" r="1.4"/></svg>',
  // Stock tower-less CPU cooler: octagonal shroud, round fan, seven swept blades.
  cooler: '<svg class="ic fan-ic" viewBox="0 0 24 24"><path d="M7 2.5h10l4.5 4.5v10L17 21.5H7L2.5 17V7z"/><circle cx="12" cy="12" r="7.2"/><g class="blades">' +
    [0, 51.4, 102.8, 154.2, 205.6, 257, 308.4].map((r) => `<path d="M12 12c.2-2.2 1.2-4 3-4.6" transform="rotate(${r} 12 12)"/>`).join('') +
    '</g><circle cx="12" cy="12" r="1.9" fill="currentColor"/></svg>',
  // AIO pump head: round block, spinning impeller ring, two tubes leaving the top.
  pump: '<svg class="ic fan-ic" viewBox="0 0 24 24"><circle cx="9.5" cy="12" r="7.5"/><rect x="16.2" y="6.6" width="3" height="3.4" rx=".6"/><rect x="16.2" y="14" width="3" height="3.4" rx=".6"/><path d="M19.2 8.3H23M19.2 15.7H23" stroke-width="2.4"/><g class="blades" style="transform-origin:9.5px 12px"><circle cx="9.5" cy="12" r="4.4" stroke-dasharray="2.3 1.5"/></g><circle cx="9.5" cy="12" r="1.7" fill="currentColor"/></svg>',
  gpu: '<svg class="ic fan-ic" viewBox="0 0 24 24"><rect x="2" y="6" width="20" height="12" rx="1.5"/><g class="blades" style="transform-origin:9px 12px"><circle cx="9" cy="12" r="3.5"/><path d="M9 8.5v7M5.5 12h7"/></g><path d="M16 10h3M16 14h3"/></svg>',
  pencil: '<svg viewBox="0 0 24 24"><path d="M4 20h4L19 9l-4-4L4 16v4z"/><path d="M13.5 6.5l4 4"/></svg>',
  trash: '<svg viewBox="0 0 24 24"><path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"/></svg>',
  plus: '<svg viewBox="0 0 24 24"><path d="M12 5v14M5 12h14"/></svg>',
  graph: '<svg class="ic" viewBox="0 0 24 24"><path d="M3 20h18M3 20V4"/><path d="M5 17l5-3 4-5 6-4"/></svg>',
  flat: '<svg class="ic" viewBox="0 0 24 24"><path d="M3 20h18M3 20V4"/><path d="M5 11h15"/></svg>',
  mix: '<svg class="ic" viewBox="0 0 24 24"><path d="M3 20h18M3 20V4"/><path d="M5 16l6-6 4 3 5-7"/><path d="M5 9l5 4 4-1 6 3" opacity=".55"/></svg>',
  warn: '<svg viewBox="0 0 24 24"><path d="M12 3l10 18H2L12 3z"/><path d="M12 10v5M12 18v.5"/></svg>',
  hide: '<svg viewBox="0 0 24 24"><path d="M3 3l18 18"/><path d="M10.6 6.1A9.6 9.6 0 0 1 12 6c6 0 9.5 6 9.5 6a16 16 0 0 1-3.1 3.7M6.3 7.6A16 16 0 0 0 2.5 12S6 18 12 18a9.3 9.3 0 0 0 4.2-1"/><path d="M9.9 10a3 3 0 0 0 4.1 4.1"/></svg>',
  show: '<svg viewBox="0 0 24 24"><path d="M2.5 12S6 6 12 6s9.5 6 9.5 6-3.5 6-9.5 6-9.5-6-9.5-6z"/><circle cx="12" cy="12" r="3"/></svg>',
  dup: '<svg viewBox="0 0 24 24"><rect x="8" y="8" width="12" height="12" rx="1.5"/><path d="M16 8V5.5A1.5 1.5 0 0 0 14.5 4h-9A1.5 1.5 0 0 0 4 5.5v9A1.5 1.5 0 0 0 5.5 16H8"/></svg>',
};

let cfg = null, hw = null, env = null, live = null;
let view = 'controls';
let started = false;          // the first init picks the leftmost tab
let renaming = null;          // "fan:<id>" | "curve:<id>" while an inline rename is open
let showAll = false;          // show hidden + unconnected headers this session
let lightDefs = null;         // lighting zones/effects from the service's init
let lcdDefs = null;           // what the cooler screen can show, from the service's init
let offline = null;           // set while the FanDeck service can't be reached

// ---------------------------------------------------------------- bridge
const host = window.chrome?.webview;
const send = (m) => (host ? host.postMessage(m) : mockHost(m));
let pushTimer = 0;
function commit({ render: r = true } = {}) {
  clearTimeout(pushTimer);
  pushTimer = setTimeout(() => send({ cmd: 'setConfig', config: cfg }), 120);
  if (r) render();
}
let upd = null, updManual = false;
function onHost(m) {
  switch (m.type) {
    case 'init':
      offline = null; cfg = m.config; hw = m.hw; env = m.env; lightDefs = m.lighting ?? null; lcdDefs = m.lcd ?? null;
      if (!started) { started = true; view = firstTab(); }
      render(); break;
    case 'opened': if (cfg) { view = firstTab(); renaming = null; render(); } break;
    case 'toast': toast(m.message); break;
    case 'offline': offline = m; render(); break;
    case 'config': cfg = m.config; render(); break;
    case 'live': {
      const switched = cfg && m.activeProfileId !== cfg.activeProfileId;
      live = m; if (switched) { cfg.activeProfileId = m.activeProfileId; render(); } else updateLive();
      break;
    }
    case 'startup': env.startup = m.on; if (view === 'settings') render(); break;
    case 'update': upd = m; if (m.state === 'error') toast(m.error, true); if (m.state === 'none' && updManual) toast('FanDeck is up to date.'); updManual = m.state === 'checking'; render(); break;
    case 'error': toast(m.message, true); break;
  }
}
host?.addEventListener('message', (e) => onHost(e.data));

// ---------------------------------------------------------------- model helpers
const profile = () => cfg.profiles.find((p) => p.id === cfg.activeProfileId) ?? cfg.profiles[0];
const curveById = (id) => profile().curves.find((c) => c.id === id);
const assign = (fanId) => (profile().controls[fanId] ??= { enabled: false, curveId: null });
const fanName = (f) => cfg.fanNames[f.id] || f.defaultName;
const tempById = (id) => hw.temps.find((t) => t.id === id);
const liveTemp = (id) => { const v = live?.temps?.[id]; return v > 1 && v < 125 ? v : null; };
const fanLive = (id) => live?.fans?.[id] ?? {};
const connected = (f) => f.isGpu || fanLive(f.id).seen || assign(f.id).enabled;
const usedBy = (curveId) => hw.fans.filter((f) => { const a = profile().controls[f.id]; return a?.enabled && a.curveId === curveId; }).map(fanName);

function defaultCurve(name) {
  return { id: uid(), name, type: 'Graph', sourceId: hw.cpuTempId, points: [{ temp: 35, percent: 30 }, { temp: 55, percent: 45 }, { temp: 70, percent: 70 }, { temp: 82, percent: 100 }], flatPercent: 50, function: 'Max', inputs: [] };
}
function uniqueName(base, taken) {
  if (!taken.includes(base)) return base;
  for (let i = 2; ; i++) if (!taken.includes(`${base} ${i}`)) return `${base} ${i}`;
}

// ---------------------------------------------------------------- render
function renderOffline() {
  document.body.classList.add('is-offline');
  document.querySelectorAll('.view').forEach((v) => v.classList.toggle('hidden', v.id !== 'view-offline'));
  $('#banners').innerHTML = ''; $('#status').innerHTML = '<span>Waiting for the FanDeck service…</span>';
  const [title, text, canStart] = !offline.installed
    ? ['The FanDeck service isn\'t installed', 'Fan control runs in a background service that the FanDeck installer sets up. Reinstall FanDeck to add it.', false]
    : offline.running
      ? ['Connecting to the FanDeck service…', 'The service is running but hasn\'t answered yet. It can take a few seconds after boot while it finds the fan chip.', false]
      : ['The FanDeck service isn\'t running', 'Fan control runs in a background service that starts with Windows. It looks stopped right now, so your fans are on the BIOS curve.', true];
  $('#view-offline').innerHTML = `<div class="offline-card card"><h2>${title}</h2><p>${text}</p>
    ${canStart ? '<button class="btn primary" data-act="start-service">Start service</button><span class="sub" style="margin-left:10px">asks for admin once</span>' : ''}
  </div>`;
}

// ---------------------------------------------------------------- drag cards into any order
// Purely visual: the saved order lives in cfg.cardOrder, the data behind the cards is untouched.
const DRAG_LISTS = [
  { list: '#view-controls .grid', item: '.card.fan', group: () => 'fans', key: (el) => el.dataset.fan },
  { list: '#view-curves .grid', item: '.card.curve', group: () => 'curves:' + profile().id, key: (el) => el.dataset.curve },
  { list: '#view-lighting .grid.ports', item: '.card.port', group: () => 'ports', key: (el) => el.dataset.zone },
  { list: '#view-lighting .grid.wide', item: '.card.fx', group: () => 'effects:' + scene()?.id, key: (el) => el.dataset.id },
  { list: '#view-sensors [data-list=temps]', item: '.sensor-group', group: () => 'temps', key: (el) => el.dataset.group },
  { list: '#view-sensors [data-list=loads]', item: '.sensor-group', group: () => 'loads', key: (el) => el.dataset.group },
  { list: '#view-settings .grid', item: '.set-card', group: () => 'settings', key: (el) => el.querySelector('h4').textContent.trim() },
];
const GRIP = '<span class="grip" title="Drag to move"><svg viewBox="0 0 24 24"><path d="M9 6h.01M15 6h.01M9 12h.01M15 12h.01M9 18h.01M15 18h.01"/></svg></span>';
var drag = null;

const dragItems = (list, d) => [...list.children].filter((el) => el.matches(d.item));

// The tabs along the top can be dragged too; the leftmost one is what FanDeck opens on.
const TAB_LIST = { list: '#tabs', item: 'button', group: () => 'tabs', key: (el) => el.dataset.view };
var tabPress = null, tabDragged = false;

function orderTabs() {
  const list = $('#tabs'), saved = cfg.cardOrder?.tabs ?? [];
  if (!saved.length || (drag && drag.list === list)) return;
  const rank = (b) => { const i = saved.indexOf(b.dataset.view); return i < 0 ? saved.length : i; };
  [...list.children].sort((x, y) => rank(x) - rank(y)).forEach((b) => list.append(b));
}
function firstTab() {
  const first = cfg.cardOrder?.tabs?.[0];
  return document.querySelector(`#tabs button[data-view="${first}"]`) ? first : 'controls';
}

// A tab is also a button, so it only lifts once the mouse has really moved.
document.addEventListener('pointerdown', (e) => {
  const el = e.target.closest('#tabs button');
  tabDragged = false;
  tabPress = el && e.button === 0 ? { el, clientX: e.clientX, clientY: e.clientY } : null;
});
document.addEventListener('pointermove', (e) => {
  if (!tabPress || drag || Math.hypot(e.clientX - tabPress.clientX, e.clientY - tabPress.clientY) < 6) return;
  const { el } = tabPress;
  dropLifts(); tabDragged = true;
  drag = { d: TAB_LIST, el, list: el.parentElement, last: null, moved: false, x: tabPress.clientX, y: tabPress.clientY, px: e.clientX, ...liftCard(el, tabPress) };
  tabPress = null;
  el.classList.add('dragging'); document.body.classList.add('is-dragging');
});
for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => { tabPress = null; setTimeout(() => (tabDragged = false)); });
// Letting go after a drag must not count as clicking the tab.
document.addEventListener('click', (e) => {
  if (tabDragged && e.target.closest('#tabs')) { e.stopPropagation(); e.preventDefault(); }
  tabDragged = false;
}, true);

function applyCardOrder() {
  drag = null; dropLifts(); // the cards were just rebuilt
  for (const d of DRAG_LISTS) {
    const list = $(d.list); if (!list || list.closest('.hidden')) continue;
    const saved = cfg.cardOrder?.[d.group()] ?? [];
    const rank = (el) => { const i = saved.indexOf(d.key(el)); return i < 0 ? saved.length : i; };
    const tail = list.querySelector(':scope > .add-tile');
    const items = dragItems(list, d);
    if (saved.length) [...items].sort((x, y) => rank(x) - rank(y)).forEach((el) => list.insertBefore(el, tail));
    for (const el of items) (el.querySelector('.card-head, h4') ?? el).insertAdjacentHTML('afterbegin', GRIP);
  }
}

// The picked-up card is a copy floating under the mouse; the real one stays in the grid as its empty slot.
function liftCard(el, e) {
  const r = el.getBoundingClientRect();
  const holder = document.createElement('div'), card = el.cloneNode(true);
  const fields = card.querySelectorAll('input, select'); // cloning doesn't copy what was typed or picked
  el.querySelectorAll('input, select').forEach((f, i) => { fields[i].value = f.value; fields[i].checked = f.checked; });
  holder.className = 'lift';
  holder.style.cssText = `left:${r.left}px;top:${r.top}px;width:${r.width}px;height:${r.height}px`;
  card.style.transformOrigin = `${e.clientX - r.left}px ${e.clientY - r.top}px`; // swing from where it's held
  holder.append(card);
  document.body.append(holder);
  card.offsetWidth; // start flat, so picking it up animates
  holder.classList.add('up');
  card.style.transform = 'rotate(3deg) scale(1.05)';
  return { holder, card };
}

// Cards making way glide to their new spot instead of jumping.
function glide(items, move) {
  const before = items.map((el) => el.getBoundingClientRect());
  move();
  items.forEach((el, i) => {
    const now = el.getBoundingClientRect(), dx = before[i].left - now.left, dy = before[i].top - now.top;
    if (dx || dy) el.animate([{ transform: `translate(${dx}px,${dy}px)` }, { transform: 'none' }], { duration: 180, easing: 'ease-out' });
  });
}

function dropLifts() {
  document.querySelectorAll('.lift').forEach((h) => h.remove());
  document.body.classList.remove('is-dragging');
}

document.addEventListener('pointerdown', (e) => {
  const grip = e.target.closest('.grip'); if (!grip || e.button !== 0 || drag) return;
  const d = DRAG_LISTS.find((x) => grip.closest(x.list) && grip.closest(x.item)); if (!d) return;
  e.preventDefault();
  dropLifts(); // a card still landing from the last drag
  const el = grip.closest(d.item);
  el.parentElement.querySelectorAll('.dragging').forEach((x) => x.classList.remove('dragging'));
  drag = { d, el, list: el.parentElement, last: null, moved: false, x: e.clientX, y: e.clientY, px: e.clientX, ...liftCard(el, e) };
  el.classList.add('dragging'); document.body.classList.add('is-dragging');
});
document.addEventListener('pointermove', (e) => {
  if (!drag) return;
  drag.holder.style.transform = `translate(${e.clientX - drag.x}px,${e.clientY - drag.y}px)`;
  // Lean into the direction of travel, then settle back to the resting tilt.
  const lean = Math.max(-9, Math.min(12, 3 + (e.clientX - drag.px) * 0.35));
  drag.px = e.clientX;
  drag.card.style.transform = `rotate(${lean}deg) scale(1.05)`;
  clearTimeout(drag.settle);
  const card = drag.card;
  drag.settle = setTimeout(() => { if (drag?.card === card) card.style.transform = 'rotate(3deg) scale(1.05)'; }, 90);

  const main = $('#main'), box = main.getBoundingClientRect();
  if (drag.d === TAB_LIST) { /* the tabs don't scroll the page */ } else if (e.clientY > box.bottom - 40) main.scrollBy(0, 14); else if (e.clientY < box.top + 40) main.scrollBy(0, -14);
  const over = document.elementFromPoint(e.clientX, e.clientY)?.closest(drag.d.item);
  // Only move once per card the pointer enters, so unequal sizes don't make them flicker back and forth.
  if (!over || over === drag.el || over.parentElement !== drag.list) { if (over !== drag.last) drag.last = null; return; }
  if (over === drag.last) return;
  drag.last = over; drag.moved = true;
  const items = dragItems(drag.list, drag.d);
  glide(items.filter((x) => x !== drag.el), () =>
    drag.list.insertBefore(drag.el, items.indexOf(drag.el) < items.indexOf(over) ? over.nextSibling : over));
});
for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => {
  if (!drag) return;
  const { d, el, list, moved, holder, card, settle } = drag; drag = null;
  clearTimeout(settle);
  document.body.classList.remove('is-dragging');

  // Put it down: fly to the slot, lay flat, then hand back to the real card.
  const r = el.getBoundingClientRect();
  holder.classList.remove('up'); holder.classList.add('landing');
  holder.style.transform = `translate(${r.left - parseFloat(holder.style.left)}px,${r.top - parseFloat(holder.style.top)}px)`;
  card.style.transform = 'none';
  setTimeout(() => {
    if (!holder.isConnected) return; // another drag or a re-render got there first
    holder.remove();
    el.classList.remove('dragging');
    el.animate([{ transform: 'scale(1.025)' }, { transform: 'scale(.99)' }, { transform: 'none' }], { duration: 180, easing: 'ease-out' });
  }, 240);

  if (!moved) return;
  const shown = dragItems(list, d).map(d.key);
  const group = d.group();
  // Cards that aren't on screen right now (hidden fans) keep their place at the end.
  (cfg.cardOrder ??= {})[group] = [...shown, ...(cfg.cardOrder?.[group] ?? []).filter((k) => !shown.includes(k))];
  commit({ render: false });
});

function render() {
  if (offline) return renderOffline();
  document.body.classList.remove('is-offline');
  if (!cfg) return;
  $('#profileName').textContent = profile().name;
  $('#autoBtn').classList.toggle('on', !!cfg.auto?.enabled);
  $('#profilebar [data-act="profile-del"]').disabled = cfg.profiles.length < 2;
  document.querySelectorAll('#tabs button').forEach((b) => b.classList.toggle('active', b.dataset.view === view));
  document.querySelectorAll('.view').forEach((v) => v.classList.toggle('hidden', v.id !== 'view-' + view));
  renderBanners();
  orderTabs();
  ({ controls: renderControls, curves: renderCurves, sensors: renderSensors, lighting: renderLighting, screen: renderScreen, settings: renderSettings })[view]();
  applyCardOrder();
  updateLive();
  const r = $('.rename'); if (r) { r.focus(); r.select(); }
}

function renderBanners() {
  const b = [];
  if (!env.pawnIo) b.push(['err', 'PawnIO driver not installed, so FanDeck can\'t reach the motherboard fan chip. Install it with <b>winget install namazso.PawnIO</b> and restart FanDeck.']);
  else if (!hw.superIo) b.push(['err', 'No motherboard fan controller detected. If MSI Center is running, it may have been holding the chip: close it and restart FanDeck.']);
  if (env.conflicts?.length) b.push(['', `MSI software is running (${env.conflicts.map(esc).join(', ')}). It can fight FanDeck for the fans: uninstall MSI Center for reliable control.`]);
  if (upd?.state === 'available' || upd?.state === 'downloading' || upd?.state === 'installing') {
    const u = upd, busy = u.state !== 'available';
    const msg = u.state === 'downloading' ? `Downloading FanDeck ${esc(u.version)}… ${Math.round((u.progress || 0) * 100)}%`
      : u.state === 'installing' ? `Installing FanDeck ${esc(u.version)}… the window reopens when it's done.`
      : `FanDeck <b>${esc(u.version)}</b> is available (you have ${esc(u.current)}).`;
    b.push(['upd', msg + (busy ? '' : (u.hasInstaller
      ? ' <button class="btn" data-act="upd-install">Install and restart</button>'
      : ' <button class="btn" data-act="upd-open">Open release page</button>')
      + ' <button class="btn" data-act="upd-skip">Skip this version</button>')]);
  }
  $('#banners').innerHTML = b.map(([k, t]) => `<div class="banner ${k}">${ICON.warn}<span>${t}</span></div>`).join('');
}

function nameBlock(kind, id, name) {
  if (renaming === `${kind}:${id}`) return `<input class="rename" data-rename="${kind}:${id}" value="${esc(name)}" maxlength="40">`;
  return `<span class="nm" title="${esc(name)}">${esc(name)}</span>
    <button class="icon-btn" data-act="rename" data-target="${kind}:${id}" title="Rename">${ICON.pencil}</button>`;
}

// ---------------------------------------------------------------- fan roles & airflow
const ROLES = {
  None: { label: 'Not set', cls: '', icon: '' },
  Intake: { label: 'Intake', cls: 'intake', icon: '<svg viewBox="0 0 24 24"><path d="M4 12h13M12 6l6 6-6 6"/><path d="M21 4v16"/></svg>' },
  Exhaust: { label: 'Exhaust', cls: 'exhaust', icon: '<svg viewBox="0 0 24 24"><path d="M7 12h13M14 6l6 6-6 6"/><path d="M3 4v16"/></svg>' },
  Cpu: { label: 'CPU cooler', cls: 'cpu', icon: '<svg viewBox="0 0 24 24"><path d="M7 2.5h10l4.5 4.5v10L17 21.5H7L2.5 17V7z"/><circle cx="12" cy="12" r="5"/></svg>' },
  Pump: { label: 'Pump / AIO', cls: 'pump', icon: '<svg viewBox="0 0 24 24"><circle cx="9.5" cy="12" r="7.5"/><path d="M17 8.3h6M17 15.7h6" stroke-width="2.4"/></svg>' },
  Other: { label: 'Other', cls: 'other', icon: '' },
};
// Card icon follows what's plugged in: the role if set, else the header's own name.
function fanIcon(f) {
  if (f.isGpu) return ICON.gpu;
  const role = fanMeta(f).role;
  if (role === 'Cpu' || (role === 'None' && /cpu/i.test(f.defaultName))) return ICON.cooler;
  if (role === 'Pump' || (role === 'None' && /pump/i.test(f.defaultName))) return ICON.pump;
  return ICON.fan;
}
const fanMeta = (f) => ({ role: 'None', count: 1, note: null, ...(cfg.fanMeta?.[f.id] ?? {}) });

// Fan counts by role, plus a rough airflow estimate: fans × current duty (same-size fans assumed).
function airflowState() {
  let intake = 0, exhaust = 0, inFlow = 0, outFlow = 0, hasLive = false;
  for (const f of hw.fans.filter((f) => !(cfg.hiddenFans ?? []).includes(f.id))) {
    const m = fanMeta(f), d = fanLive(f.id).duty;
    if (d != null) hasLive = true;
    const flow = m.count * (d ?? 100) / 100;
    if (m.role === 'Intake') { intake += m.count; inFlow += flow; }
    if (m.role === 'Exhaust') { exhaust += m.count; outFlow += flow; }
  }
  return { intake, exhaust, inFlow, outFlow, hasLive };
}
function airflowVerdict(s) {
  const r = s.outFlow ? s.inFlow / s.outFlow : Infinity;
  const [label, hint] = r > 1.05 ? ['Positive pressure', 'more air in than out: less dust through gaps']
    : r < 0.95 ? ['Negative pressure', 'more air out than in: dust gets pulled in through gaps']
    : ['Balanced', 'about as much air in as out'];
  return { label, hint: s.hasLive ? `${hint} (fans × current speed: ${fmt(s.inFlow * 100)} in / ${fmt(s.outFlow * 100)} out)` : `${hint} (by fan count)` };
}
function airflowStrip() {
  const s = airflowState();
  if (!s.intake && !s.exhaust)
    return `<div class="airflow empty">${ICON.fan}<span>Tag your fans as <b>intake</b> or <b>exhaust</b> with the pencil button to see your case airflow here.</span></div>`;
  const v = airflowVerdict(s);
  return `<div class="airflow">
    <span class="role intake">${ROLES.Intake.icon}${s.intake} intake</span>
    <span class="role exhaust">${ROLES.Exhaust.icon}${s.exhaust} exhaust</span>
    <span class="af-label" data-l="af-label">${v.label}</span><span class="sub" data-l="af-hint">${v.hint}</span>
    ${s.intake && s.exhaust ? `<span class="sp"></span><button class="btn" data-act="balance" title="Make the exhaust fans follow the intake fans at the right ratio, in every profile">Balance airflow</button>` : ''}</div>`;
}

// Intake/exhaust fan counts on the fans a set of curves drive in the active profile.
function rolesOn(curveIds) {
  const r = { Intake: 0, Exhaust: 0 };
  for (const f of hw.fans) {
    const a = profile().controls[f.id];
    if (!a?.enabled || !curveIds.includes(a.curveId)) continue;
    const m = fanMeta(f); if (m.role in r) r[m.role] += m.count;
  }
  return r;
}
// Suggest a Mix ratio from the fans on each side: "exhaust follows intake" or the reverse.
function ratioHint(c) {
  const out = rolesOn([c.id]), inp = rolesOn(c.inputs);
  const r5 = (x) => Math.round(x * 20) * 5;
  let txt, pick;
  if (out.Exhaust && inp.Intake) {
    const bal = inp.Intake / out.Exhaust;
    pick = r5(bal * 0.9);
    txt = `${inp.Intake} intake → ${out.Exhaust} exhaust: equal airflow at <b>${Math.round(bal * 100)}%</b>. A bit lower keeps slight positive pressure (less dust).`;
  } else if (out.Intake && inp.Exhaust) {
    const bal = inp.Exhaust / out.Intake;
    pick = r5(bal * 1.1);
    txt = `${inp.Exhaust} exhaust → ${out.Intake} intake: equal airflow at <b>${Math.round(bal * 100)}%</b>. A bit higher keeps slight positive pressure (less dust).`;
  } else {
    return `<div class="ratio-hint sub">Tip: tick the curve your intake fans use above, then pick your exhaust fans under <b>Drives</b> below to get a suggested ratio.</div>`;
  }
  return `<div class="ratio-hint"><span>${txt}</span>
    ${(c.ratio ?? 100) !== pick ? `<button class="btn" data-act="ratio-set" data-v="${pick}">Use ${pick}%</button>` : '<span class="ok">✓ using the suggestion</span>'}</div>`;
}

function editFan(f) {
  const m = fanMeta(f);
  let role = m.role, count = m.count;
  const modalEl = $('#modal');
  modalEl.innerHTML = `<div class="modal-card fan-editor">
    <h2>${esc(f.defaultName)}${f.isGpu ? '' : ' header'}</h2>
    <label class="fl">Name</label><input type="text" id="feName" maxlength="40" value="${esc(fanName(f))}" placeholder="${esc(f.defaultName)}">
    <label class="fl">What's plugged in</label>
    <div class="seg roles">${Object.entries(ROLES).filter(([k]) => k !== 'None').map(([k, r]) =>
      `<button data-role="${k}" class="${role === k ? 'on' : ''}">${r.icon}${r.label}</button>`).join('')}</div>
    <label class="fl">Fans on this header <span class="sub">(more than one means a splitter or hub)</span></label>
    <div class="stepper"><button data-step="-1">−</button><span id="feCount">${count}</span><button data-step="1">+</button></div>
    <label class="fl">Note</label><input type="text" id="feNote" maxlength="80" value="${esc(m.note ?? '')}" placeholder="e.g. 2× front 140 mm on a splitter">
    <div class="row"><button class="btn" data-cancel>Cancel</button><button class="btn primary" data-ok>Save</button></div>
  </div>`;
  modalEl.classList.remove('hidden');
  const close = () => { modalEl.classList.add('hidden'); modalEl.innerHTML = ''; };
  const save = () => {
    const name = $('#feName').value.trim();
    if (!name || name === f.defaultName) delete cfg.fanNames[f.id]; else cfg.fanNames[f.id] = name;
    cfg.fanMeta ??= {};
    const note = $('#feNote').value.trim() || null;
    if (role === 'None' && count === 1 && !note) delete cfg.fanMeta[f.id];
    else cfg.fanMeta[f.id] = { role, count, note };
    close(); commit();
  };
  modalEl.onclick = (e) => {
    if (e.target === modalEl) return close();
    const rb = e.target.closest('[data-role]');
    if (rb) { role = role === rb.dataset.role ? 'None' : rb.dataset.role; modalEl.querySelectorAll('[data-role]').forEach((b) => b.classList.toggle('on', b.dataset.role === role)); }
    const st = e.target.closest('[data-step]');
    if (st) { count = Math.max(1, Math.min(8, count + +st.dataset.step)); $('#feCount').textContent = count; }
    if (e.target.closest('[data-ok]')) save();
    if (e.target.closest('[data-cancel]')) close();
  };
  modalEl.onkeydown = (e) => { if (e.key === 'Enter') save(); if (e.key === 'Escape') close(); };
  $('#feName').focus(); $('#feName').select();
}

function renderControls() {
  cfg.hiddenFans ??= [];
  const userHidden = (f) => cfg.hiddenFans.includes(f.id);
  const isHidden = (f) => userHidden(f) || (cfg.hideUnconnected && !connected(f));
  const fans = hw.fans.filter((f) => showAll || !isHidden(f));
  const hidden = hw.fans.filter(isHidden).length;
  const curves = profile().curves;
  const card = (f) => {
    const a = assign(f.id);
    const m = fanMeta(f), role = ROLES[m.role] ?? ROLES.None;
    const hideBtn = userHidden(f)
      ? `<button class="icon-btn" data-act="fan-unhide" title="Show this header again">${ICON.show}</button>`
      : `<button class="icon-btn" data-act="fan-hide" title="Hide this header (e.g. it doesn't exist on your board)">${ICON.hide}</button>`;
    return `<div class="card fan ${a.enabled ? 'on' : ''} ${isHidden(f) ? 'dim' : ''}" data-fan="${esc(f.id)}">
      <div class="card-head">${fanIcon(f)}<span class="nm" title="${esc(fanName(f))}">${esc(fanName(f))}</span>
        <button class="icon-btn" data-act="fan-edit" title="Name, role and notes">${ICON.pencil}</button>${hideBtn}
        <label class="sw" title="${a.enabled ? 'FanDeck controls this fan' : 'BIOS controls this fan'}"><input type="checkbox" data-act="enable" ${a.enabled ? 'checked' : ''}><span></span></label>
      </div>
      <div class="meta-line">${m.role !== 'None' ? `<span class="role ${role.cls}">${role.icon}${role.label}${m.count > 1 ? ` ×${m.count}` : ''}</span>` : ''}
        <span class="sub">${f.isGpu ? 'Graphics card' : esc(f.defaultName) + ' header'}</span></div>
      ${m.note ? `<div class="note" title="${esc(m.note)}">${esc(m.note)}</div>` : ''}
      <div class="big"><span class="v" data-l="rpm">—</span><span class="u">RPM</span></div>
      <div class="duty"><div class="bar" data-l="bar"><i></i></div><span class="pct" data-l="duty">—</span><span class="chip" data-l="owner">BIOS</span></div>
      <div class="field"><label>Curve</label>
        <select data-act="curve">${a.curveId ? '' : '<option value="">Choose a curve…</option>'}
          ${curves.map((c) => `<option value="${c.id}" ${c.id === a.curveId ? 'selected' : ''}>${esc(c.name)}</option>`).join('')}
        </select></div>
    </div>`;
  };
  $('#view-controls').innerHTML = `
    <div class="sec"><h3>Controls</h3><span class="count">${fans.length} fan${fans.length === 1 ? '' : 's'} · switch one on to let the profile's curve drive it</span><span class="sp"></span>
      ${hidden ? `<button class="btn" data-act="toggle-all">${showAll ? 'Done' : `Show ${hidden} hidden`}</button>` : ''}</div>
    ${airflowStrip()}
    ${showAll ? '<div class="sub" style="margin:-4px 0 12px">Dimmed headers are hidden: unused, or not wired up on your board (the fan chip has more channels than most boards have headers). Use the eye button to hide or show one.</div>' : ''}
    <div class="grid">${fans.map(card).join('')}</div>`;
}

function renderCurves() {
  const p = profile();
  const card = (c) => {
    const used = usedBy(c.id);
    let body = '';
    if (c.type === 'Graph') {
      body = `<div class="field"><label>Sensor</label><select data-act="source">${sourceOptions(c.sourceId)}</select></div>
        <svg class="graph" data-graph="${c.id}" viewBox="0 0 ${G.w} ${G.h}">${graphSvg(c)}</svg>
        <div class="sub">Drag points · double-click to add · right-click to remove</div>`;
    } else if (c.type === 'Flat') {
      body = `<div class="field"><label>Speed</label><input type="range" min="0" max="100" value="${c.flatPercent}" data-act="flat"><span class="pct" style="width:40px;text-align:right">${fmt(c.flatPercent)}%</span></div>`;
    } else {
      const others = p.curves.filter((o) => o.id !== c.id);
      body = `<div class="field"><label>Use</label><div class="seg" style="flex:1">${['Max', 'Average', 'Min'].map((f) => `<button data-act="mixfn" data-v="${f}" class="${c.function === f ? 'on' : ''}">${f}</button>`).join('')}</div></div>
        <div class="mix-list">${others.length ? others.map((o) => `<label class="chk"><input type="checkbox" data-act="mixin" data-v="${o.id}" ${c.inputs.includes(o.id) ? 'checked' : ''}>${esc(o.name)}</label>`).join('') : '<span class="sub">Make another curve to mix.</span>'}</div>
        <div class="field" title="Run at this share of the mixed inputs: 60% means 60% of whatever the inputs say"><label>Ratio</label><input type="range" min="10" max="200" step="5" value="${c.ratio ?? 100}" data-act="ratio"><span class="pct rng">${fmt(c.ratio ?? 100)}%</span></div>
        <div class="field" title="Never go below this, so slowed-down fans don't stall"><label>At least</label><input type="range" min="0" max="60" step="5" value="${c.minPercent ?? 0}" data-act="minpct"><span class="pct rng">${fmt(c.minPercent ?? 0)}%</span></div>
        ${ratioHint(c)}`;
    }
    return `<div class="card curve ${used.length ? 'on' : ''}" data-curve="${c.id}">
      <div class="card-head">${ICON[c.type.toLowerCase()]}${nameBlock('curve', c.id, c.name)}
        <span class="curve-out" data-l="out">—<small>%</small></span>
        <button class="icon-btn" data-act="curve-dup" title="Duplicate">${ICON.dup}</button>
        <button class="icon-btn danger" data-act="curve-del" title="Delete">${ICON.trash}</button></div>
      <div class="curve-body">
        <div class="seg">${['Graph', 'Flat', 'Mix'].map((t) => `<button data-act="ctype" data-v="${t}" class="${c.type === t ? 'on' : ''}">${t}</button>`).join('')}</div>
        ${body}
      </div>
      <div class="drives"><span class="lbl">Drives</span>${pickableFans().map((f) => {
        const a = profile().controls[f.id], on = !!(a?.enabled && a.curveId === c.id);
        return `<button class="fchip ${on ? 'on' : ''}" data-act="curve-fan" data-v="${esc(f.id)}" title="${on ? 'Click to hand this fan back to the BIOS' : 'Click to drive this fan with this curve'}">${esc(fanName(f))}</button>`;
      }).join('')}</div>
    </div>`;
  };
  $('#view-curves').innerHTML = `
    <div class="sec"><h3>Curves</h3><span class="count">in profile “${esc(p.name)}”</span></div>
    <div class="grid wide">${p.curves.map(card).join('')}
      <button class="add-tile" data-act="curve-new">${ICON.plus}<span>New curve</span></button></div>`;
}

// Drives report their own throttle/shutdown thresholds as "temperatures"; they're fixed limits, not readings.
const isLimit = (t) => /\b(warning|critical)\b.*temp|temp.*\blimit\b/i.test(t.name);

function sourceOptions(sel) {
  return (sel && !tempById(sel) ? `<option value="${esc(sel)}" selected>Missing sensor</option>` : '') +
    tempGroups(hw.temps.filter((t) => !isLimit(t) || t.id === sel)).map((g) => `<optgroup label="${esc(g.title)} · ${esc(g.model)}">${g.temps.map((t) =>
      `<option value="${esc(t.id)}" ${t.id === sel ? 'selected' : ''}>${esc(t.name)}</option>`).join('')}</optgroup>`).join('');
}

// What a sensor device is, in plain words, from its hardware id (/amdcpu/0, /nvme/1, /hdd/2, ...).
function deviceKind(dev) {
  const k = (dev ?? '').split('/')[1] ?? '';
  if (/cpu/.test(k)) return 'Processor';
  if (/^gpu/.test(k)) return 'Graphics card';
  if (k === 'lpc' || k === 'motherboard') return 'Motherboard';
  if (k === 'nvme') return 'SSD (NVMe)';
  if (k === 'hdd' || k === 'ssd') return 'Drive';
  if (/ram|memory/.test(k)) return 'Memory';
  return 'Device';
}
const deviceKey = (t) => t.device ?? t.group;
const deviceName = (t) => cfg.deviceNames?.[deviceKey(t)] || deviceKind(t.device);
function tempGroups(list = hw.temps) {
  const groups = new Map();
  for (const t of list) { const k = deviceKey(t); if (!groups.has(k)) groups.set(k, { key: k, title: deviceName(t), model: t.group, temps: [] }); groups.get(k).temps.push(t); }
  return [...groups.values()];
}

function renderSensors() {
  $('#view-sensors').innerHTML = `<div class="sec"><h3>Temperatures</h3><span class="count">pick any of these as a curve's sensor</span></div>` +
    `<div class="sensor-list" data-list="temps">` + tempGroups().map((g) => `<div class="sensor-group" data-group="${esc(g.key)}"><h4><span class="dev-name">${esc(g.title)}</span><span class="dev-model">${esc(g.model)}</span>
      <button class="icon-btn" data-act="device-rename" data-v="${esc(g.key)}" title="Name this device">${ICON.pencil}</button></h4>${g.temps.map((t) =>
      isLimit(t)
        ? `<div class="srow limit" data-temp="${esc(t.id)}" title="The drive's own threshold, not a reading: it throttles (warning) or shuts down (critical) at this temperature"><span>${esc(t.name)}</span><span class="val" data-l="t">—</span><span class="sub">drive limit</span></div>`
        : `<div class="srow ${t.id === hw.cpuTempId ? 'cpu' : ''}" data-temp="${esc(t.id)}"><span>${esc(t.name)}</span><span class="val" data-l="t">—</span><div class="bar"><i></i></div></div>`).join('')}</div>`).join('') + '</div>' +
    (hw.loads?.length ? `<div class="sec" style="margin-top:22px"><h3>Load</h3><span class="count">what auto profile switching looks at</span></div>` +
      `<div class="sensor-list" data-list="loads">` + tempGroups(hw.loads).map((g) => `<div class="sensor-group" data-group="${esc(g.key)}"><h4><span class="dev-name">${esc(g.title)}</span><span class="dev-model">${esc(g.model)}</span></h4>${g.temps.map((t) =>
        `<div class="srow load" data-loadrow="${esc(t.id)}"><span>${esc(t.name)}</span><span class="val" data-l="t">—</span><div class="bar"><i></i></div></div>`).join('')}</div>`).join('') + '</div>' : '');
}

// Fans worth offering in pickers: the ones the Controls page shows by default.
const pickableFans = () => hw.fans.filter((f) => !(cfg.hiddenFans ?? []).includes(f.id) && (!cfg.hideUnconnected || connected(f)));

// ---------------------------------------------------------------- auto profile switching
function ensureAutoDefaults() {
  cfg.auto ??= { enabled: false, baseProfileId: null, rules: [], upDelaySec: 3, downDelaySec: 20 };
  if (cfg.auto.rules?.length) return;
  const ps = cfg.profiles, byName = (re) => ps.find((p) => re.test(p.name));
  const quiet = byName(/silent|quiet/i) ?? ps[0];
  const mid = byName(/balanc|normal/i) ?? ps[Math.min(1, ps.length - 1)];
  const hi = byName(/perform|game|turbo|max/i) ?? ps[ps.length - 1];
  const L = hw.loads ?? [];
  const cpu = L.find((l) => /cpu/.test(l.device) && /total/i.test(l.name));
  // "D3D 3D" is what games and apps actually drive; some AMD cards report GPU Core as 0 all the time.
  const gpu = L.find((l) => /gpu/.test(l.device) && l.name === 'D3D 3D') ?? L.find((l) => /gpu/.test(l.device) && /core/i.test(l.name)) ?? L.find((l) => /gpu/.test(l.device));
  const rules = [];
  if (gpu) rules.push({ profileId: hi.id, sensorId: gpu.id, above: 60 });
  if (cpu) rules.push({ profileId: hi.id, sensorId: cpu.id, above: 70 });
  if (gpu) rules.push({ profileId: mid.id, sensorId: gpu.id, above: 25 });
  if (cpu) rules.push({ profileId: mid.id, sensorId: cpu.id, above: 30 });
  cfg.auto.rules = rules; cfg.auto.baseProfileId ??= quiet.id;
}

function autoCard() {
  const a = cfg.auto ?? { enabled: false, rules: [], upDelaySec: 3, downDelaySec: 20 };
  const profOpts = (sel) => cfg.profiles.map((p) => `<option value="${p.id}" ${p.id === sel ? 'selected' : ''}>${esc(p.name)}</option>`).join('');
  const loadOpts = (sel) => (sel && !(hw.loads ?? []).some((l) => l.id === sel) ? `<option selected>Missing sensor</option>` : '') +
    tempGroups(hw.loads ?? []).map((g) => `<optgroup label="${esc(g.title)} · ${esc(g.model)}">${g.temps.map((t) =>
      `<option value="${esc(t.id)}" ${t.id === sel ? 'selected' : ''}>${esc(t.name)}</option>`).join('')}</optgroup>`).join('');
  const rules = (a.rules ?? []).map((r, i) => `<div class="rule" data-rule="${i}">
      <span class="rn">${i + 1}</span><span class="w">Use</span><select data-auto="profileId">${profOpts(r.profileId)}</select>
      <span class="w">while</span><select data-auto="sensorId">${loadOpts(r.sensorId)}</select>
      <span class="w">is above</span><input type="number" min="0" max="100" value="${r.above}" data-auto="above"><span class="w">%</span>
      <span class="lv" data-load="${esc(r.sensorId)}">—</span>
      <button class="icon-btn" data-act="rule-up" title="Check this rule earlier" ${i ? '' : 'disabled'}><svg viewBox="0 0 24 24"><path d="M6 15l6-6 6 6"/></svg></button>
      <button class="icon-btn danger" data-act="rule-del" title="Remove rule">${ICON.trash}</button></div>`).join('');
  return `<div class="card set-card auto-card"><h4>Auto profile switching
      <label class="sw" title="Let FanDeck pick the profile"><input type="checkbox" data-act="auto-enable" ${a.enabled ? 'checked' : ''}><span></span></label></h4>
    <div class="auto-now" data-l="auto-now"></div>
    ${a.rules?.length ? `<div class="sub">Checked top to bottom; the first rule that's true wins. Picking a profile yourself turns auto off.</div><div class="rules">${rules}</div>`
      : '<div class="sub">Turn it on to start with sensible rules: Performance while gaming or under heavy CPU load, Balanced for medium load, Silent otherwise.</div>'}
    ${a.rules ? `<div class="auto-foot"><button class="btn" data-act="rule-add">${ICON.plus}Add rule</button>
      <span class="set-inline">Otherwise use <select data-autoset="baseProfileId">${profOpts(a.baseProfileId)}</select></span>
      <span class="set-inline" title="A heavier profile kicks in once the load has held this long">Speed up after <input type="number" min="0" max="600" value="${a.upDelaySec}" data-autoset="upDelaySec"> s</span>
      <span class="set-inline" title="Waiting before going quieter stops fans yo-yoing between loading screens">Calm down after <input type="number" min="0" max="600" value="${a.downDelaySec}" data-autoset="downDelaySec"> s</span></div>` : ''}
  </div>`;
}

// One click: exhaust fans follow the intake fans' curve at the ratio that keeps slight positive pressure.
function balanceAirflow() {
  const s = airflowState();
  const ratio = Math.round(s.intake / s.exhaust * 0.9 * 20) * 5;
  const fansOf = (role) => hw.fans.filter((f) => fanMeta(f).role === role && !(cfg.hiddenFans ?? []).includes(f.id));
  const intakes = fansOf('Intake'), exhausts = fansOf('Exhaust');
  confirmBox('Balance airflow',
    `Your ${s.exhaust} exhaust fans will run at ${ratio}% of your ${s.intake} intake fans' speed (never below 25%), in every profile. ` +
    `That's a bit under equal airflow, so the case keeps slight positive pressure and pulls less dust in through gaps.\n\nYou can fine-tune it on the "Exhaust (follows intake)" curve.`,
    'Balance', () => {
      let done = 0;
      for (const p of cfg.profiles) {
        const src = intakes.map((f) => p.controls[f.id]).find((a) => a?.enabled && a.curveId)?.curveId;
        if (!src) continue;
        let mix = p.curves.find((c) => c.name === 'Exhaust (follows intake)');
        if (!mix) { mix = { ...defaultCurve('Exhaust (follows intake)'), type: 'Mix' }; p.curves.push(mix); }
        Object.assign(mix, { type: 'Mix', function: 'Max', inputs: [src], ratio, minPercent: 25 });
        for (const f of exhausts) p.controls[f.id] = { enabled: true, curveId: mix.id };
        done++;
      }
      commit();
      toast(done ? `Balanced in ${done} profile${done === 1 ? '' : 's'}: exhaust at ${ratio}% of intake.` : 'Switch your intake fans on first, so there is a curve to follow.', !done);
    });
}

function renderSettings() {
  $('#view-settings').innerHTML = `
    <div class="sec"><h3>Settings</h3></div>
    <div class="grid wide">
      ${autoCard()}
      <div class="card set-card"><h4>Safety</h4>
        <div class="set-row"><span class="lbl">Emergency temperature<span class="sub">CPU temperature that triggers the action below</span></span><input type="number" min="60" max="105" value="${cfg.panicTemp}" data-set="panicTemp"><span>°C</span></div>
        <div class="set-row"><span class="lbl">At that temperature<span class="sub">switch to a profile (and turn Auto off) instead of running every fan at 100%</span></span><select data-act="panic-profile"><option value="">All managed fans to 100%</option>${cfg.profiles.map((p) => `<option value="${esc(p.id)}" ${cfg.panicProfileId === p.id ? 'selected' : ''}>Switch to ${esc(p.name)}</option>`).join('')}</select></div>
        <div class="set-row"><span class="lbl">Speed up rate<span class="sub">max % per second</span></span><input type="number" min="1" max="100" value="${cfg.rampUpPerSec}" data-set="rampUpPerSec"><span>%/s</span></div>
        <div class="set-row"><span class="lbl">Slow down rate<span class="sub">lower = calmer, no pulsing</span></span><input type="number" min="1" max="100" value="${cfg.rampDownPerSec}" data-set="rampDownPerSec"><span>%/s</span></div>
        <div class="set-row"><span class="lbl">Hand every fan back to the BIOS<span class="sub">switches off all controls in all profiles</span></span><button class="btn danger" data-act="restore-bios">All to BIOS</button></div>
      </div>
      <div class="card set-card"><h4>App</h4>
        <div class="set-row"><span class="lbl">Fan control service<span class="sub">runs as SYSTEM from boot, before sign-in. No UAC prompts.</span></span><span class="ok">running</span></div>
        <div class="set-row"><span class="lbl">Tray icon at sign-in<span class="sub">just the window/tray; fans are managed either way</span></span><label class="sw"><input type="checkbox" data-act="startup" ${env.startup ? 'checked' : ''}><span></span></label></div>
        <div class="set-row"><span class="lbl">Hide unconnected headers<span class="sub">headers that have never reported RPM</span></span><label class="sw"><input type="checkbox" data-act="hide-unconn" ${cfg.hideUnconnected ? 'checked' : ''}><span></span></label></div>
        <div class="set-row"><span class="lbl">Settings file<span class="sub">${esc(env.configPath)}</span></span><button class="btn" data-act="open-folder">Open folder</button></div>
      </div>
      <div class="card set-card"><h4>System</h4>
        <div class="set-row"><span class="lbl">Motherboard</span><span>${esc(hw.board)}</span></div>
        <div class="set-row"><span class="lbl">Fan controller</span><span class="${hw.superIo ? 'ok' : 'no'}">${esc(hw.superIo ?? 'not found')}</span></div>
        <div class="set-row"><span class="lbl">PawnIO driver</span><span class="${env.pawnIo ? 'ok' : 'no'}">${env.pawnIo ? 'installed' : 'missing'}</span></div>
        <div class="set-row"><span class="lbl">MSI Center</span><span class="${env.conflicts.length ? 'no' : 'ok'}">${env.conflicts.length ? 'running' : 'not running'}</span></div>
        <div class="set-row"><span class="lbl">Version<span class="sub">${upd?.state === 'available' ? 'update ' + esc(upd.version) + ' available' : upd?.state === 'none' ? 'up to date' : 'checks GitHub releases at start'}</span></span><span>${esc(env.version)} <button class="btn" data-act="upd-check">Check for updates</button></span></div>
      </div>
    </div>`;
}

// ---------------------------------------------------------------- live values
function updateLive() {
  if (!live || !cfg) return;
  updateScreen();
  const cpu = live.cpu;
  $('#status').innerHTML = `<span>${esc(hw.board)}</span><span>${esc(hw.superIo ?? 'no fan controller')}</span>
    <span>CPU <b>${fmt(cpu, 1)} °C</b></span><span>Profile <b>${esc(profile().name)}</b></span><span class="sp"></span>
    ${live.panic ? `<span class="panic">⚠ CPU above ${cfg.panicTemp} °C: ${cfg.profiles.some((p) => p.id === cfg.panicProfileId) ? 'emergency profile ' + esc(cfg.profiles.find((p) => p.id === cfg.panicProfileId).name) : 'all managed fans at 100%'}</span>` : ''}`;

  document.querySelectorAll('[data-fan]').forEach((el) => {
    const l = fanLive(el.dataset.fan);
    const a = assign(el.dataset.fan);
    const rpm = el.querySelector('[data-l=rpm]');
    rpm.textContent = l.rpm == null ? '—' : fmt(l.rpm);
    rpm.classList.toggle('bad', l.rpm === 0 && l.duty > 25 && (l.seen || a.enabled));
    el.querySelector('[data-l=duty]').textContent = fmt(l.duty) + '%';
    const bar = el.querySelector('[data-l=bar]');
    bar.firstElementChild.style.width = Math.max(0, Math.min(100, l.duty ?? 0)) + '%';
    bar.classList.toggle('bios', !l.managed);
    const owner = el.querySelector('[data-l=owner]');
    const missing = a.enabled && a.curveId && live.curves[a.curveId] == null && curveById(a.curveId)?.type !== 'Flat';
    owner.textContent = missing ? 'No sensor' : l.managed ? 'FanDeck' : 'BIOS';
    owner.className = 'chip ' + (missing ? 'warn' : l.managed ? 'live' : '');
    const ic = el.querySelector('.fan-ic');
    if (ic) {
      const spin = l.rpm > 0 ? Math.max(0.15, Math.round(60 / l.rpm * 40 * 10) / 10) : 0;
      ic.style.setProperty('--spin', spin + 's'); ic.style.setProperty('--play', spin ? 'running' : 'paused');
    }
  });

  if (cfg.auto?.enabled && live.autoReason != null)
    $('#status .sp').insertAdjacentHTML('beforebegin', `<span class="auto-st">Auto <b>${esc(live.autoReason)}</b>${live.autoPending ? ` · switching to ${esc(live.autoPending)}…` : ''}</span>`);
  const now = $('[data-l=auto-now]');
  if (now) now.innerHTML = !cfg.auto?.enabled ? 'Off. Turn it on and FanDeck changes profile for you.'
    : `Using <b>${esc(profile().name)}</b>${live.autoReason ? ` · ${esc(live.autoReason)}` : ''}${live.autoPending ? ` · switching to <b>${esc(live.autoPending)}</b> if it holds` : ''}`;
  const loadV = (id) => { const v = live.loads?.[id]; return v == null ? null : v; };
  document.querySelectorAll('[data-load]').forEach((el) => { el.textContent = 'now ' + fmt(loadV(el.dataset.load)) + '%'; });
  document.querySelectorAll('[data-loadrow]').forEach((el) => {
    const v = loadV(el.dataset.loadrow);
    el.querySelector('[data-l=t]').textContent = v == null ? '—' : fmt(v) + ' %';
    el.querySelector('.bar > i').style.width = Math.max(0, Math.min(100, v ?? 0)) + '%';
  });

  updateLighting();
  const afl = $('[data-l=af-label]');
  if (afl) { const v = airflowVerdict(airflowState()); afl.textContent = v.label; $('[data-l=af-hint]').textContent = v.hint; }

  document.querySelectorAll('[data-curve]').forEach((el) => {
    const v = live.curves[el.dataset.curve];
    el.querySelector('[data-l=out]').innerHTML = `${fmt(v)}<small>%</small>`;
    const svg = el.querySelector('[data-graph]');
    if (svg && !dragging) drawLive(svg, curveById(el.dataset.curve));
  });

  document.querySelectorAll('[data-temp]').forEach((el) => {
    const v = live.temps[el.dataset.temp];
    el.querySelector('[data-l=t]').textContent = v ? fmt(v, 1) + ' °C' : '—';
    if (el.classList.contains('limit')) return;
    el.querySelector('.bar > i').style.width = Math.max(0, Math.min(100, ((v ?? 0) - 20) / 80 * 100)) + '%';
    el.classList.toggle('hot', v >= 80);
  });
}

// ---------------------------------------------------------------- curve graph
const G = { w: 340, h: 170, l: 30, r: 10, t: 10, b: 22, tMin: 20, tMax: 100 };
const gx = (t) => G.l + (t - G.tMin) / (G.tMax - G.tMin) * (G.w - G.l - G.r);
const gy = (p) => G.h - G.b - p / 100 * (G.h - G.t - G.b);
function graphSvg(c) {
  let s = '';
  for (let t = 20; t <= 100; t += 10) s += `<line class="grid-l" x1="${gx(t)}" y1="${G.t}" x2="${gx(t)}" y2="${G.h - G.b}"/>` + (t % 20 === 0 ? `<text class="axis-t" x="${gx(t)}" y="${G.h - 7}" text-anchor="middle">${t}°</text>` : '');
  for (let p = 0; p <= 100; p += 25) s += `<line class="grid-l" x1="${G.l}" y1="${gy(p)}" x2="${G.w - G.r}" y2="${gy(p)}"/>` + (p % 50 === 0 ? `<text class="axis-t" x="${G.l - 5}" y="${gy(p) + 3}" text-anchor="end">${p}%</text>` : '');
  const pts = [...c.points].sort((a, b) => a.temp - b.temp);
  if (pts.length) {
    const line = [[G.l, gy(pts[0].percent)], ...pts.map((p) => [gx(p.temp), gy(p.percent)]), [G.w - G.r, gy(pts.at(-1).percent)]];
    const d = line.map(([x, y], i) => `${i ? 'L' : 'M'}${x.toFixed(1)},${y.toFixed(1)}`).join('');
    s += `<path class="area" d="${d}L${G.w - G.r},${G.h - G.b}L${G.l},${G.h - G.b}Z"/><path class="line" d="${d}"/>`;
  }
  s += '<g class="live"></g>';
  s += c.points.map((p, i) => `<circle class="pt" data-i="${i}" cx="${gx(p.temp)}" cy="${gy(p.percent)}" r="5"/>`).join('');
  s += '<g class="tipg"></g>';
  return s;
}
function interp(c, t) {
  const pts = [...c.points].sort((a, b) => a.temp - b.temp);
  if (!pts.length) return 100;
  if (t <= pts[0].temp) return pts[0].percent;
  for (let i = 1; i < pts.length; i++) if (t <= pts[i].temp) {
    const a = pts[i - 1], b = pts[i], span = b.temp - a.temp;
    return span <= 0 ? b.percent : a.percent + (b.percent - a.percent) * (t - a.temp) / span;
  }
  return pts.at(-1).percent;
}
function drawLive(svg, c) {
  const g = svg.querySelector('.live'); if (!g || !c) return;
  const t = liveTemp(c.sourceId);
  if (t == null) { g.innerHTML = ''; return; }
  const x = gx(Math.max(G.tMin, Math.min(G.tMax, t))), y = gy(interp(c, t));
  g.innerHTML = `<line class="live-l" x1="${x}" y1="${G.t}" x2="${x}" y2="${G.h - G.b}"/><circle class="live-p" cx="${x}" cy="${y}" r="3.5"/>
    <text class="axis-t" x="${Math.min(x + 4, G.w - 40)}" y="${G.t + 9}" style="fill:var(--warn)">${fmt(t)}°</text>`;
}
function svgPoint(svg, e) {
  const p = svg.createSVGPoint(); p.x = e.clientX; p.y = e.clientY;
  const q = p.matrixTransform(svg.getScreenCTM().inverse());
  const t = Math.round(G.tMin + (q.x - G.l) / (G.w - G.l - G.r) * (G.tMax - G.tMin));
  const pc = Math.round((G.h - G.b - q.y) / (G.h - G.t - G.b) * 100);
  return { temp: Math.max(G.tMin, Math.min(G.tMax, t)), percent: Math.max(0, Math.min(100, pc)) };
}
let dragging = null;
function redrawGraph(svg, c, tipIdx) {
  svg.innerHTML = graphSvg(c);
  drawLive(svg, c);
  if (tipIdx != null) {
    const p = c.points[tipIdx]; const x = gx(p.temp), y = gy(p.percent);
    const tx = Math.min(Math.max(x - 34, G.l), G.w - G.r - 68), ty = y < 34 ? y + 12 : y - 26;
    svg.querySelector('.tipg').innerHTML = `<rect class="tip-bg" x="${tx}" y="${ty}" width="68" height="17" rx="3"/><text class="tip" x="${tx + 34}" y="${ty + 12}" text-anchor="middle">${p.temp}° → ${p.percent}%</text>`;
    svg.querySelector(`.pt[data-i="${tipIdx}"]`)?.classList.add('drag');
  }
}
document.addEventListener('pointerdown', (e) => {
  const pt = e.target.closest('.pt'); if (!pt || e.button !== 0) return;
  const svg = pt.ownerSVGElement, c = curveById(svg.dataset.graph);
  dragging = { svg, c, i: +pt.dataset.i };
  svg.setPointerCapture(e.pointerId); e.preventDefault();
  redrawGraph(svg, c, dragging.i);
});
document.addEventListener('pointermove', (e) => {
  if (!dragging) return;
  Object.assign(dragging.c.points[dragging.i], svgPoint(dragging.svg, e));
  redrawGraph(dragging.svg, dragging.c, dragging.i);
  commit({ render: false });
});
document.addEventListener('pointerup', () => {
  if (!dragging) return;
  const { svg, c } = dragging; dragging = null;
  redrawGraph(svg, c); commit({ render: false });
});
document.addEventListener('dblclick', (e) => {
  const svg = e.target.closest('[data-graph]'); if (!svg || e.target.closest('.pt')) return;
  const c = curveById(svg.dataset.graph);
  c.points.push(svgPoint(svg, e)); c.points.sort((a, b) => a.temp - b.temp);
  redrawGraph(svg, c); commit({ render: false });
});
document.addEventListener('contextmenu', (e) => {
  e.preventDefault();
  const pt = e.target.closest('.pt'); if (!pt) return;
  const svg = pt.ownerSVGElement, c = curveById(svg.dataset.graph);
  if (c.points.length <= 2) return toast('A curve needs at least two points.');
  c.points.splice(+pt.dataset.i, 1);
  redrawGraph(svg, c); commit({ render: false });
});

// ---------------------------------------------------------------- events
document.addEventListener('click', (e) => {
  const tab = e.target.closest('#tabs button');
  if (tab) { view = tab.dataset.view; renaming = null; closeMenu(); return render(); }
  if (e.target.closest('#profileBtn')) return toggleMenu();
  const pm = e.target.closest('#profileMenu button');
  if (pm) {
    cfg.activeProfileId = pm.dataset.id; closeMenu();
    if (cfg.auto?.enabled) { cfg.auto.enabled = false; toast('Auto switching is off because you picked a profile. Click Auto to turn it back on.'); }
    return commit();
  }
  if (!e.target.closest('#profileMenu')) closeMenu();

  const btn = e.target.closest('[data-act]'); if (!btn || btn.tagName === 'INPUT' || btn.tagName === 'SELECT') return;
  const act = btn.dataset.act;
  const fanEl = btn.closest('[data-fan]'), curveEl = btn.closest('[data-curve]');
  const c = curveEl && curveById(curveEl.dataset.curve);
  switch (act) {
    case 'rename': renaming = btn.dataset.target; return render();
    case 'toggle-all': showAll = !showAll; return render();
    case 'fan-edit': return editFan(hw.fans.find((f) => f.id === fanEl.dataset.fan));
    case 'fan-hide': {
      // A hidden header shouldn't be driven out of sight: hand it back to the BIOS everywhere.
      const id = fanEl.dataset.fan;
      cfg.hiddenFans = [...new Set([...(cfg.hiddenFans ?? []), id])];
      for (const p of cfg.profiles) if (p.controls[id]) p.controls[id].enabled = false;
      return commit();
    }
    case 'fan-unhide': cfg.hiddenFans = (cfg.hiddenFans ?? []).filter((x) => x !== fanEl.dataset.fan); return commit();
    case 'profile-rename': return ask('Rename profile', profile().name, (v) => { profile().name = v; commit(); });
    case 'profile-new': return ask('New profile', uniqueName('New profile', cfg.profiles.map((p) => p.name)), (v) => {
      const p = { id: uid(), name: v, curves: [defaultCurve('CPU')], controls: {} };
      cfg.profiles.push(p); cfg.activeProfileId = p.id; commit();
      toast(`Created “${v}”. Switch fans on under Controls to use it.`);
    });
    case 'profile-dup': return ask('Duplicate profile', uniqueName(profile().name + ' copy', cfg.profiles.map((p) => p.name)), (v) => {
      const p = structuredClone(profile()); p.id = uid(); p.name = v;
      cfg.profiles.push(p); cfg.activeProfileId = p.id; commit();
    });
    case 'profile-del': return confirmBox('Delete profile', `Delete “${profile().name}” and its curves? This can't be undone.`, 'Delete', () => {
      cfg.profiles = cfg.profiles.filter((p) => p.id !== cfg.activeProfileId);
      cfg.activeProfileId = cfg.profiles[0].id; commit();
    });
    case 'ctype': c.type = btn.dataset.v; return commit();
    case 'mixfn': c.function = btn.dataset.v; return commit();
    case 'device-rename': {
      const key = btn.dataset.v, t = hw.temps.find((x) => deviceKey(x) === key);
      return ask('Name this device', deviceName(t), (v) => {
        cfg.deviceNames ??= {};
        if (!v || v === deviceKind(t.device)) delete cfg.deviceNames[key]; else cfg.deviceNames[key] = v;
        commit();
      });
    }
    case 'auto-toggle':
      ensureAutoDefaults(); cfg.auto.enabled = !cfg.auto.enabled;
      toast(cfg.auto.enabled ? 'Auto switching on: FanDeck picks the profile from load. Rules are under Settings.' : 'Auto switching off.');
      return commit();
    case 'rule-add': {
      const cpu = (hw.loads ?? []).find((l) => /cpu/.test(l.device) && /total/i.test(l.name)) ?? hw.loads?.[0];
      cfg.auto.rules.push({ profileId: profile().id, sensorId: cpu?.id ?? null, above: 50 }); return commit();
    }
    case 'rule-del': cfg.auto.rules.splice(+btn.closest('[data-rule]').dataset.rule, 1); return commit();
    case 'rule-up': { const i = +btn.closest('[data-rule]').dataset.rule, r = cfg.auto.rules; if (i > 0) [r[i - 1], r[i]] = [r[i], r[i - 1]]; return commit(); }
    case 'curve-fan': {
      const a = assign(btn.dataset.v);
      if (a.enabled && a.curveId === c.id) { a.enabled = false; toast(`${fanName(hw.fans.find((f) => f.id === btn.dataset.v))} is back on the BIOS curve.`); }
      else { a.curveId = c.id; a.enabled = true; }
      return commit();
    }
    case 'balance': return balanceAirflow();
    case 'ratio-set': c.ratio = +btn.dataset.v; if (!c.minPercent) c.minPercent = 25; return commit();
    case 'curve-new': {
      const n = defaultCurve(uniqueName('Curve', profile().curves.map((x) => x.name)));
      profile().curves.push(n); renaming = 'curve:' + n.id; return commit();
    }
    case 'curve-dup': {
      const n = structuredClone(c); n.id = uid(); n.name = uniqueName(c.name + ' copy', profile().curves.map((x) => x.name));
      profile().curves.splice(profile().curves.indexOf(c) + 1, 0, n); return commit();
    }
    case 'curve-del': {
      const used = usedBy(c.id);
      return confirmBox('Delete curve', `Delete “${c.name}”?` + (used.length ? `\n\nThese fans go back to BIOS control: ${used.join(', ')}.` : ''), 'Delete', () => {
        const p = profile();
        p.curves = p.curves.filter((x) => x.id !== c.id);
        for (const x of p.curves) x.inputs = x.inputs.filter((i) => i !== c.id);
        for (const a of Object.values(p.controls)) if (a.curveId === c.id) { a.curveId = null; a.enabled = false; }
        commit();
      });
    }
    case 'restore-bios': return confirmBox('Hand fans to the BIOS', 'Switch off FanDeck control for every fan in every profile?', 'All to BIOS', () => send({ cmd: 'restoreBios' }));
    case 'open-folder': return send({ cmd: 'openFolder' });
    case 'upd-check': updManual = true; return send({ cmd: 'checkUpdate', silent: false });
    case 'upd-install': return send({ cmd: 'installUpdate' });
    case 'upd-open': return send({ cmd: 'openRelease' });
    case 'upd-skip': upd = null; render(); return send({ cmd: 'skipUpdate' });
    case 'start-service': return send({ cmd: 'startService' });
  }
});

document.addEventListener('change', (e) => {
  const el = e.target, act = el.dataset.act;
  const fanEl = el.closest('[data-fan]'), curveEl = el.closest('[data-curve]');
  const c = curveEl && curveById(curveEl.dataset.curve);
  if (el.dataset.auto) {
    const r = cfg.auto.rules[+el.closest('[data-rule]').dataset.rule];
    r[el.dataset.auto] = el.dataset.auto === 'above' ? Math.max(0, Math.min(100, +el.value || 0)) : el.value;
    return commit();
  }
  if (el.dataset.autoset) {
    const k = el.dataset.autoset;
    cfg.auto[k] = k === 'baseProfileId' ? el.value : Math.max(0, Math.min(600, +el.value || 0));
    return commit({ render: false });
  }
  if (el.dataset.set) { const v = parseFloat(el.value); if (!Number.isNaN(v)) { cfg[el.dataset.set] = v; commit({ render: false }); } return; }
  switch (act) {
    case 'enable': {
      const a = assign(fanEl.dataset.fan);
      if (el.checked && !a.curveId) {
        if (!profile().curves.length) { el.checked = false; return toast('Make a curve first (Curves tab).', true); }
        a.curveId = profile().curves[0].id;
      }
      a.enabled = el.checked; return commit();
    }
    case 'curve': { const a = assign(fanEl.dataset.fan); a.curveId = el.value || null; if (a.curveId) a.enabled = true; return commit(); }
    case 'source': c.sourceId = el.value; return commit();
    case 'mixin': c.inputs = el.checked ? [...c.inputs, el.dataset.v] : c.inputs.filter((i) => i !== el.dataset.v); return commit({ render: false });
    case 'flat': return commit({ render: false });
    case 'ratio': case 'minpct': return commit(); // re-render so the suggestion updates
    case 'auto-enable': ensureAutoDefaults(); cfg.auto.enabled = el.checked; return commit();
    case 'startup': return send({ cmd: 'startup', on: el.checked });
    case 'hide-unconn': cfg.hideUnconnected = el.checked; return commit();
    case 'panic-profile': cfg.panicProfileId = el.value || null; return commit({ render: false });
  }
});
document.addEventListener('input', (e) => {
  const key = { flat: 'flatPercent', ratio: 'ratio', minpct: 'minPercent' }[e.target.dataset.act];
  if (!key) return;
  const c = curveById(e.target.closest('[data-curve]').dataset.curve);
  c[key] = +e.target.value; e.target.nextElementSibling.textContent = c[key] + '%';
  commit({ render: false });
});

// inline rename: Enter/blur saves, Esc cancels
function finishRename(input, save) {
  if (renaming == null) return;
  const [kind, id] = input.dataset.rename.split(/:(.*)/s);
  renaming = null;
  const v = input.value.trim();
  if (save) {
    if (kind === 'fan') { const f = hw.fans.find((x) => x.id === id); if (!v || v === f.defaultName) delete cfg.fanNames[id]; else cfg.fanNames[id] = v; }
    else if (v) curveById(id).name = v;
  }
  commit();
}
document.addEventListener('keydown', (e) => {
  const r = e.target.closest?.('.rename');
  if (r && e.key === 'Enter') finishRename(r, true);
  if (r && e.key === 'Escape') finishRename(r, false);
  if (e.key === 'Escape') closeMenu();
});
document.addEventListener('focusout', (e) => { if (e.target.classList?.contains('rename')) finishRename(e.target, true); });

// ---------------------------------------------------------------- profile menu, modals, toasts
function toggleMenu() {
  const m = $('#profileMenu');
  if (!m.classList.contains('hidden')) return closeMenu();
  m.innerHTML = cfg.profiles.map((p) => {
    const n = Object.values(p.controls).filter((a) => a.enabled).length;
    return `<button data-id="${p.id}" class="${p.id === cfg.activeProfileId ? 'on' : ''}">${esc(p.name)}<span class="pm-meta">${n} fan${n === 1 ? '' : 's'}</span></button>`;
  }).join('');
  const r = $('#profileBtn').getBoundingClientRect();
  m.style.left = r.left + 'px'; m.style.right = 'auto';
  m.classList.remove('hidden');
}
function closeMenu() { $('#profileMenu').classList.add('hidden'); }

function modal(html, onOk) {
  const m = $('#modal');
  m.innerHTML = `<div class="modal-card">${html}</div>`; m.classList.remove('hidden');
  const input = m.querySelector('input');
  const close = () => { m.classList.add('hidden'); m.innerHTML = ''; };
  const ok = () => { const v = input ? input.value.trim() : true; if (input && !v) return input.focus(); close(); onOk(v); };
  m.querySelector('[data-ok]').onclick = ok;
  m.querySelector('[data-cancel]').onclick = close;
  m.onkeydown = (e) => { if (e.key === 'Enter') ok(); if (e.key === 'Escape') close(); };
  m.onclick = (e) => { if (e.target === m) close(); };
  (input ?? m.querySelector('[data-ok]')).focus(); input?.select();
}
const ask = (title, value, onOk) => modal(`<h2>${esc(title)}</h2><input type="text" maxlength="40" value="${esc(value)}">
  <div class="row"><button class="btn" data-cancel>Cancel</button><button class="btn primary" data-ok>Save</button></div>`, onOk);
const confirmBox = (title, text, okLabel, onOk) => modal(`<h2>${esc(title)}</h2><p>${esc(text)}</p>
  <div class="row"><button class="btn" data-cancel>Cancel</button><button class="btn danger" data-ok>${esc(okLabel)}</button></div>`, onOk);
function toast(text, err) {
  const t = document.createElement('div'); t.className = 'toast' + (err ? ' err' : ''); t.textContent = text;
  $('#toasts').append(t); setTimeout(() => t.remove(), 3500);
}

// ---------------------------------------------------------------- demo mode (opened outside FanDeck)
let mock = null;
function mockHost(m) {
  if (m.cmd === 'setConfig') mock.cfg = m.config;
  if (m.cmd === 'checkUpdate') setTimeout(() => onHost({ type: 'update', state: 'none', current: 'demo' }));
  if (m.cmd === 'startup') setTimeout(() => onHost({ type: 'startup', on: m.on }));
  if (m.cmd === 'restoreBios') { mock.cfg.profiles.forEach((p) => Object.values(p.controls).forEach((a) => (a.enabled = false))); onHost({ type: 'config', config: mock.cfg }); }
}
if (!host) {
  const sio = '/lpc/nct6687d/0';
  const names = ['CPU Fan', 'Pump Fan', 'System Fan #1', 'System Fan #2', 'System Fan #3', 'System Fan #4', 'System Fan #5', 'System Fan #6'];
  const rpm0 = [1950, 0, 1480, 1470, 1460, 0, 0, 0];
  const fans = names.map((n, i) => ({ id: `${sio}/control/${i}`, defaultName: n, isGpu: false, hasRpm: true }));
  fans.push({ id: '/gpu-amd/0/control/0', defaultName: 'Radeon RX 580 Series', isGpu: true, hasRpm: true });
  const temps = [
    ['/amdcpu/0/temperature/2', 'Core (Tctl/Tdie)', 'AMD Ryzen 5 5500'],
    [`${sio}/temperature/0`, 'CPU', 'Nuvoton NCT6687D'], [`${sio}/temperature/1`, 'System', 'Nuvoton NCT6687D'],
    [`${sio}/temperature/2`, 'VRM MOS', 'Nuvoton NCT6687D'], [`${sio}/temperature/3`, 'PCH', 'Nuvoton NCT6687D'],
    ['/gpu-amd/0/temperature/0', 'GPU Core', 'Radeon RX 580 Series'],
  ].map(([id, name, group]) => ({ id, name, group, label: `${group} › ${name}`, device: id.split('/temperature')[0] }));
  const cpuId = temps[0].id;
  const loads = [
    ['/amdcpu/0/load/0', 'CPU Total', 'AMD Ryzen 5 5500'], ['/amdcpu/0/load/1', 'CPU Core Max', 'AMD Ryzen 5 5500'],
    ['/gpu-amd/0/load/0', 'GPU Core', 'Radeon RX 580 Series'], ['/gpu-amd/0/load/1', 'GPU Memory', 'Radeon RX 580 Series'],
    ['/ram/load/0', 'Memory', 'Total Memory'], ['/nvme/0/load/0', 'Total Activity', 'NE-1TB 2280'],
  ].map(([id, name, group]) => ({ id, name, group, label: `${group} › ${name}`, device: id.split('/load')[0] }));
  const mk = (name, a, b) => {
    const cc = { id: uid(), name: 'CPU', type: 'Graph', sourceId: cpuId, points: a.map(([t, p]) => ({ temp: t, percent: p })), flatPercent: 50, function: 'Max', inputs: [] };
    const cs = { id: uid(), name: 'Case', type: 'Graph', sourceId: cpuId, points: b.map(([t, p]) => ({ temp: t, percent: p })), flatPercent: 50, function: 'Max', inputs: [] };
    const controls = {};
    fans.filter((f) => !f.isGpu).forEach((f, i) => (controls[f.id] = { enabled: rpm0[i] > 0, curveId: f.defaultName.includes('CPU') ? cc.id : cs.id }));
    return { id: uid(), name, curves: [cc, cs], controls };
  };
  const profiles = [
    mk('Silent', [[40, 25], [60, 35], [72, 55], [82, 80], [88, 100]], [[40, 30], [65, 35], [78, 60], [88, 100]]),
    mk('Balanced', [[35, 30], [55, 45], [68, 65], [78, 85], [85, 100]], [[35, 35], [60, 45], [75, 70], [85, 100]]),
    mk('Performance', [[30, 45], [50, 60], [65, 85], [75, 100]], [[30, 50], [55, 65], [70, 90], [78, 100]]),
  ];
  const greenScene = { id: uid(), name: 'green', effects: [
    { id: uid(), effect: 'CustomGradientWave', enabled: true, zones: ['jrainbow1'], speed: 25, brightness: 43, colors: ['#ff0000', '#ff00e6', '#0000ff', '#00b4ff', '#00aa00', '#aaff00', '#ffaa00', '#ff0000'], randomColors: false, options: { spread: 1 } },
    { id: uid(), effect: 'Fill', enabled: true, zones: ['jrainbow2'], speed: 50, brightness: 100, colors: ['#38ff00'], randomColors: false, options: {} }] };
  const lightingCfg = { enabled: true, brightness: 100, zones: { jrainbow1: { name: 'Case strip', ledCount: 52, reverse: false }, jrainbow2: { name: null, ledCount: 8, reverse: false } },
    scenes: [greenScene, { id: uid(), name: 'Rainbow', effects: [{ id: uid(), effect: 'RainbowWave', enabled: true, zones: ['jrainbow1', 'jrainbow2'], speed: 25, brightness: 100, colors: [], randomColors: false, options: {} }] }],
    activeSceneId: greenScene.id, imported: true };
  mock = { cfg: { version: 2, profiles, lighting: lightingCfg, activeProfileId: profiles[1].id, fanNames: {}, fanMeta: {
    [`${sio}/control/2`]: { role: 'Exhaust', count: 2, note: '2x top fans' }, [`${sio}/control/3`]: { role: 'Exhaust', count: 1, note: null },
    [`${sio}/control/4`]: { role: 'Intake', count: 2, note: '2x bottom fans' } }, hiddenFans: [], hideUnconnected: true, panicTemp: 90, rampDownPerSec: 3, rampUpPerSec: 15 }, t: 0 };
  onHost({ type: 'init', config: mock.cfg,
    hw: { board: 'MSI B550M PRO-VDH WIFI (MS-7C95) — demo data', superIo: 'Nuvoton NCT6687D', cpuTempId: cpuId, fans, temps, loads },
    env: { pawnIo: true, conflicts: ['MSI_Center_Service'], startup: false, version: 'demo', configPath: '%APPDATA%\\FanDeck\\config.json' },
    lcd: { present: true, sensors: [{ id: 'cpu', label: 'CPU', unit: '°C' }, { id: 'gpu', label: 'GPU', unit: '°C' }, { id: 'load', label: 'CPU load', unit: '%' }] },
    lighting: {
      zones: [
        { id: 'jrainbow1', defaultName: 'JRAINBOW1', kind: 'Addressable 5V', maxLeds: 200, defaultLeds: 40, resizable: true },
        { id: 'jrainbow2', defaultName: 'JRAINBOW2', kind: 'Addressable 5V', maxLeds: 240, defaultLeds: 40, resizable: true },
        { id: 'jrgb1', defaultName: 'JRGB1', kind: '12V RGB', maxLeds: 1, defaultLeds: 1, resizable: false },
        { id: 'jrgb2', defaultName: 'JRGB2', kind: '12V RGB', maxLeds: 1, defaultLeds: 1, resizable: false },
        { id: 'onboard', defaultName: 'Onboard', kind: 'Board LEDs', maxLeds: 6, defaultLeds: 6, resizable: false }],
      effects: [
        { id: 'Fill', name: 'Fill', group: 'Static', colors: 1, options: [], hint: 'One solid colour' },
        { id: 'Breathing', name: 'Breathing', group: 'Basic', colors: 2, options: [] },
        { id: 'Paint', name: 'Custom (paint each LED)', group: 'Static', colors: 0, options: [], hint: 'Give every LED its own colour' },
        { id: 'RainbowWave', name: 'Rainbow wave', group: 'Waves', colors: 0, options: [{ key: 'width', label: 'Rainbows across zone', min: 0.25, max: 4, default: 1, step: 0.25 }] },
        { id: 'CustomGradientWave', name: 'Custom gradient wave', group: 'Waves', colors: 6, options: [{ key: 'spread', label: 'Gradients across zone', min: 0.25, max: 4, default: 1, step: 0.25 }, { key: 'reverse', label: 'Reverse', min: 0, max: 1, default: 0, step: 1 }] },
        { id: 'Comet', name: 'Comet', group: 'Motion', colors: 1, options: [{ key: 'tail', label: 'Tail length', min: 5, max: 80, default: 30, step: 1 }] }],
      notAvailable: ['Ambient', 'AudioVisualizer', 'GifPlayer', 'Shaders'], openRgbFound: true } });
  const tick = () => {
    mock.t++;
    const cpu = 52 + 8 * Math.sin(mock.t / 6);
    const tv = { [temps[0].id]: cpu, [temps[1].id]: cpu - 2, [temps[2].id]: 31, [temps[3].id]: 38, [temps[4].id]: 33, [temps[5].id]: 41 };
    const p = mock.cfg.profiles.find((x) => x.id === mock.cfg.activeProfileId);
    const cv = {};
    for (const c of p.curves) cv[c.id] = c.type === 'Flat' ? c.flatPercent : c.type === 'Graph' ? (tv[c.sourceId] ? interp(c, tv[c.sourceId]) : null) : null;
    for (const c of p.curves) if (c.type === 'Mix') { const xs = c.inputs.map((i) => cv[i]).filter((x) => x != null); const m = xs.length ? (c.function === 'Min' ? Math.min(...xs) : c.function === 'Average' ? xs.reduce((a, b) => a + b) / xs.length : Math.max(...xs)) : null; cv[c.id] = m == null ? null : Math.min(100, Math.max(m * (c.ratio ?? 100) / 100, c.minPercent ?? 0)); }
    const lf = {};
    fans.forEach((f, i) => {
      const a = p.controls[f.id]; const managed = !!(a?.enabled && a.curveId);
      const duty = managed ? (cv[a.curveId] ?? 100) : f.isGpu ? 45 : 60;
      const has = f.isGpu || rpm0[i] > 0;
      lf[f.id] = { rpm: has ? Math.round((f.isGpu ? 3200 : names[i].includes('CPU') ? 2600 : 1900) * duty / 100) : 0, duty, managed, seen: has };
    });
    // fake workload: idle → browsing → gaming, on a loop
    const ph = (mock.t % 60) / 60;
    const lv = { [loads[0].id]: ph < .33 ? 6 : ph < .66 ? 38 : 55, [loads[1].id]: ph < .33 ? 15 : 70, [loads[2].id]: ph < .33 ? 3 : ph < .66 ? 12 : 92,
      [loads[3].id]: ph < .66 ? 8 : 60, [loads[4].id]: 46, [loads[5].id]: 2 };
    let autoReason = null;
    const au = mock.cfg.auto;
    if (au?.enabled) { // demo: same rules, no hold delays
      const r = au.rules.find((r) => lv[r.sensorId] > r.above);
      autoReason = r ? `${loads.find((l) => l.id === r.sensorId)?.label} ${Math.round(lv[r.sensorId])}% > ${r.above}%` : 'all loads below their thresholds';
      const want = r ? r.profileId : au.baseProfileId;
      if (want && want !== mock.cfg.activeProfileId && mock.cfg.profiles.some((p) => p.id === want)) { mock.cfg.activeProfileId = want; onHost({ type: 'config', config: mock.cfg }); }
    }
    // demo lighting frame: a rough stand-in for the service's renderer
    const frame = {};
    const L = mock.cfg.lighting, sc = L.scenes.find((x) => x.id === L.activeSceneId) ?? L.scenes[0];
    for (const z of lightDefs.zones) {
      const n = zoneLeds(z), fx = sc?.effects.find((f) => f.enabled && f.zones.includes(z.id));
      frame[z.id] = Array.from({ length: n }, (_, i) => {
        if (!fx) return '#000000';
        const x = (i + 0.5) / n, t = mock.t * fx.speed / 50;
        if (fx.effect === 'Paint') return fx.paint?.[z.id]?.[i] ?? '#000';
        if (fx.effect === 'Fill') return fx.colors[0];
        if (fx.effect === 'CustomGradientWave') return fx.colors[Math.floor(((x - t * 0.15) % 1 + 1) % 1 * fx.colors.length)];
        return `hsl(${Math.round(((x - t * 0.2) % 1 + 1) % 1 * 360)} 100% 50%)`;
      });
    }
    onHost({ type: 'live', cpu, panic: false, activeProfileId: mock.cfg.activeProfileId, fans: lf, temps: tv, curves: cv, loads: lv, autoReason,
      lighting: { connected: true, status: 'running', fps: 30, recoveries: 0, openRgbRunning: false, frame } });
  };
  tick(); setInterval(tick, 1000);
} else {
  send({ cmd: 'ready' });
}

// ---------------------------------------------------------------- lighting (MSI Mystic Light)
var LIGHT_ICON = '<svg viewBox="0 0 24 24"><path d="M9 18h6M10 21h4M12 3a6 6 0 0 0-3.5 10.9c.6.5 1 1.2 1 2V16h5v-.1c0-.8.4-1.5 1-2A6 6 0 0 0 12 3z"/></svg>';
function lcfg() { return (cfg.lighting ??= { enabled: false, brightness: 100, zones: {}, scenes: [], activeSceneId: null }); }
function scene() { const l = lcfg(); return l.scenes.find((s) => s.id === l.activeSceneId) ?? l.scenes[0]; }
function zoneCfg(id) { return (lcfg().zones[id] ??= { name: null, ledCount: 0, reverse: false }); }
function zoneName(z) { return lcfg().zones[z.id]?.name || z.defaultName; }
function zoneLeds(z) { return z.resizable && lcfg().zones[z.id]?.ledCount > 0 ? Math.min(lcfg().zones[z.id].ledCount, z.maxLeds) : z.defaultLeds; }
function fxSpec(id) { return lightDefs?.effects.find((e) => e.id === id); }

// ---- per-LED painter (the "Paint" effect)
var brush = '#ff0000';        // null = off
var stroke = null;            // last pointer position while painting
const MOTIONS = ['Still', 'Go in circles', 'Circles, other way', 'Swing back and forth', 'Fade in and out', 'Blink', 'Wave', 'Twinkle', 'Wipe on and off', 'Chase', 'Cycle through my colours'];
const SWATCHES = ['#ff0000', '#ff8000', '#ffff00', '#00ff00', '#00ffff', '#0000ff', '#8000ff', '#ff00ff', '#ffffff'];

function painter(e) {
  const zones = lightDefs.zones.filter((z) => e.zones.includes(z.id));
  const used = [...new Set(Object.values(e.paint ?? {}).flat().filter(Boolean))].filter((c) => !SWATCHES.includes(c)).slice(0, 12);
  const swatch = (c) => `<button class="swatch ${c === brush ? 'on' : ''} ${c ? '' : 'off'}" data-lact="brush" data-v="${c ?? ''}" style="background:${esc(c ?? '#000')}" title="${c ?? 'Off'}"></button>`;
  const leds = (z) => Array.from({ length: zoneLeds(z) }, (_, k) => {
    const c = e.paint?.[z.id]?.[k];
    return `<button class="led ${c ? 'lit' : ''}" data-led="${k}" style="${c ? `--led:${esc(c)}` : ''}" title="LED ${k + 1}">${k + 1}</button>`;
  }).join('');
  const motion = e.options?.motion ?? 0;
  return `<div class="paint-move"><label>Movement <select data-lopt="motion">${MOTIONS.map((m, i) => `<option value="${i}" ${i === motion ? 'selected' : ''}>${m}</option>`).join('')}</select></label>
      ${motion ? `<label title="For fans or rings chained on one port: each group of this many LEDs moves on its own">LEDs per ring <input type="number" min="0" max="240" value="${e.options?.ring ?? 0}" data-lopt="ring"></label><span class="sub">0 = whole port</span>` : ''}</div>
    <div class="paint-tools"><input type="color" value="${brush ?? '#000000'}" data-lfx="brush" title="Brush colour">
      ${[...SWATCHES, ...used, null].map(swatch).join('')}</div>
    ${zones.length ? zones.map((z) => `<div class="paint-zone" data-zone="${z.id}">
        <div class="paint-head"><span>${esc(zoneName(z))}</span><span class="sp"></span>
          <button class="btn sm" data-lact="paint-all">Fill all</button><button class="btn sm" data-lact="paint-clear">Clear</button></div>
        <div class="leds">${leds(z)}</div></div>`).join('')
      : '<div class="sub">Switch on a port above to paint its LEDs.</div>'}
    <div class="sub">Click or drag to paint. Right-click an LED to pick up its colour.</div>`;
}

function paintLed(cell) {
  const fx = scene()?.effects[+cell.closest('[data-fx]').dataset.fx]; if (!fx) return;
  const zid = cell.closest('[data-zone]').dataset.zone, k = +cell.dataset.led;
  const row = ((fx.paint ??= {})[zid] ??= []);
  while (row.length <= k) row.push(null);
  if (row[k] === brush) return;
  row[k] = brush;
  cell.classList.toggle('lit', !!brush);
  cell.style.setProperty('--led', brush ?? '');
  commit({ render: false });
}

document.addEventListener('pointerdown', (e) => {
  const cell = e.target.closest('[data-led]'); if (!cell || e.button !== 0) return;
  e.preventDefault(); stroke = { x: e.clientX, y: e.clientY }; paintLed(cell);
});
document.addEventListener('pointermove', (e) => {
  if (!stroke) return;
  // Walk the line since the last event so a fast drag doesn't skip LEDs.
  const dx = e.clientX - stroke.x, dy = e.clientY - stroke.y, steps = Math.max(1, Math.ceil(Math.hypot(dx, dy) / 8));
  for (let i = 1; i <= steps; i++) {
    const cell = document.elementFromPoint(stroke.x + (dx * i) / steps, stroke.y + (dy * i) / steps)?.closest('[data-led]');
    if (cell) paintLed(cell);
  }
  stroke = { x: e.clientX, y: e.clientY };
});
// Re-render once the stroke is over so new colours join the swatches.
for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => { if (stroke) { stroke = null; render(); } });
document.addEventListener('keydown', (e) => {
  const cell = e.target.closest?.('[data-led]');
  if (cell && (e.key === 'Enter' || e.key === ' ')) { e.preventDefault(); paintLed(cell); }
});
document.addEventListener('contextmenu', (e) => {
  const cell = e.target.closest('[data-led]'); if (!cell) return;
  e.preventDefault();
  const fx = scene()?.effects[+cell.closest('[data-fx]').dataset.fx];
  brush = fx?.paint?.[cell.closest('[data-zone]').dataset.zone]?.[+cell.dataset.led] ?? null;
  render();
});

function renderLighting() {
  const l = lcfg(), defs = lightDefs;
  if (!defs) { $('#view-lighting').innerHTML = '<div class="sec"><h3>Lighting</h3></div><div class="sub">Lighting needs the FanDeck service 0.5 or newer.</div>'; return; }
  const sc = scene();
  const groups = {};
  for (const e of defs.effects) (groups[e.group] ??= []).push(e);
  const fxOptions = (sel) => Object.entries(groups).map(([g, es]) => `<optgroup label="${esc(g)}">${es.map((e) =>
    `<option value="${e.id}" ${e.id === sel ? 'selected' : ''}>${esc(e.name)}</option>`).join('')}</optgroup>`).join('');
  const port = (z) => `<div class="card port" data-zone="${z.id}">
      <div class="card-head">${LIGHT_ICON}<span class="nm">${esc(zoneName(z))}</span>
        <button class="icon-btn" data-lact="zone-rename" title="Rename this port">${ICON.pencil}</button></div>
      <div class="sub">${esc(z.defaultName)} · ${esc(z.kind)}</div>
      <div class="strip" data-strip="${z.id}">${'<i></i>'.repeat(zoneLeds(z))}</div>
      <div class="port-row">${z.resizable
        ? `<label>LEDs <input type="number" min="1" max="${z.maxLeds}" value="${zoneLeds(z)}" data-lzone="ledCount"></label>`
        : `<span class="sub">${z.defaultLeds} LED${z.defaultLeds === 1 ? '' : 's'}</span>`}
        <label class="chk"><input type="checkbox" data-lzone="reverse" ${zoneCfg(z.id).reverse ? 'checked' : ''}>Reverse</label></div>
    </div>`;
  const effect = (e, i) => {
    const sp = fxSpec(e.effect) ?? { colors: 0, options: [] };
    const colors = sp.colors > 0 ? `<div class="fx-colors">${(e.colors ?? []).map((c, k) =>
        `<span class="sw-col"><input type="color" value="${esc(c)}" data-lfx="color" data-k="${k}">${(e.colors.length > 1) ? `<button data-lact="color-del" data-k="${k}" title="Remove colour">×</button>` : ''}</span>`).join('')}
        <button class="btn sm" data-lact="color-add" title="Add colour">${ICON.plus}</button>
        <label class="chk"><input type="checkbox" data-lfx="randomColors" ${e.randomColors ? 'checked' : ''}>Random</label></div>` : '';
    const opts = (sp.options ?? []).map((o) => {
      const v = e.options?.[o.key] ?? o.default;
      return o.min === 0 && o.max === 1
        ? `<label class="chk"><input type="checkbox" data-lopt="${o.key}" ${v >= 0.5 ? 'checked' : ''}>${esc(o.label)}</label>`
        : `<div class="field"><label>${esc(o.label)}</label><input type="range" min="${o.min}" max="${o.max}" step="${o.step}" value="${v}" data-lopt="${o.key}"><span class="pct rng">${v}</span></div>`;
    }).join('');
    return `<div data-id="${esc(e.id)}" class="card fx ${e.enabled ? 'on' : ''} ${e.effect === 'Paint' ? 'painting' : ''}" data-fx="${i}">
      <div class="card-head"><select data-lfx="effect">${fxOptions(e.effect)}</select>
        <label class="sw" title="Run this effect"><input type="checkbox" data-lfx="enabled" ${e.enabled ? 'checked' : ''}><span></span></label>
        <button class="icon-btn danger" data-lact="fx-del" title="Remove effect">${ICON.trash}</button></div>
      ${sp.hint ? `<div class="sub">${esc(sp.hint)}</div>` : ''}
      <div class="drives"><span class="lbl">On</span>${defs.zones.map((z) =>
        `<button class="fchip ${e.zones.includes(z.id) ? 'on' : ''}" data-lact="fx-zone" data-v="${z.id}">${esc(zoneName(z))}</button>`).join('')}</div>
      ${e.effect === 'Paint' && !e.options?.motion ? '' : `<div class="field"><label>Speed</label><input type="range" min="1" max="100" value="${e.speed}" data-lfx="speed"><span class="pct rng">${fmt(e.speed)}</span></div>`}
      <div class="field"><label>Bright</label><input type="range" min="0" max="100" value="${e.brightness}" data-lfx="brightness"><span class="pct rng">${fmt(e.brightness)}%</span></div>
      ${colors}${opts}${e.effect === 'Paint' ? painter(e) : ''}
    </div>`;
  };
  $('#view-lighting').innerHTML = `
    <div class="sec"><h3>Lighting</h3><span class="count" data-l="light-status">MSI Mystic Light</span><span class="sp"></span>
      ${defs.openRgbFound ? '<button class="btn" data-lact="import" title="Bring in your OpenRGB Effects-plugin profiles and LED counts">Import from OpenRGB</button>' : ''}
      <label class="sw" title="FanDeck drives the RGB"><input type="checkbox" data-lset="enabled" ${l.enabled ? 'checked' : ''}><span></span></label></div>
    <div class="light-bar">
      <span class="pb-label">Scene</span>
      <select data-lset="scene">${l.scenes.map((s) => `<option value="${s.id}" ${s.id === sc?.id ? 'selected' : ''}>${esc(s.name)}</option>`).join('')}</select>
      <button class="icon-btn" data-lact="scene-rename" title="Rename scene">${ICON.pencil}</button>
      <button class="icon-btn" data-lact="scene-dup" title="Duplicate scene">${ICON.dup}</button>
      <button class="icon-btn" data-lact="scene-new" title="New scene">${ICON.plus}</button>
      <button class="icon-btn danger" data-lact="scene-del" title="Delete scene" ${l.scenes.length < 2 ? 'disabled' : ''}>${ICON.trash}</button>
      <span class="sp"></span>
      <div class="field" style="width:260px"><label>Brightness</label><input type="range" min="0" max="100" value="${l.brightness}" data-lset="brightness"><span class="pct rng">${fmt(l.brightness)}%</span></div>
    </div>
    <div class="light-warn" data-l="light-warn"></div>
    <h4 class="light-h">Ports</h4>
    <div class="grid ports">${defs.zones.map(port).join('')}</div>
    <h4 class="light-h">Effects in “${esc(sc?.name ?? '')}”</h4>
    <div class="grid wide">${(sc?.effects ?? []).map(effect).join('')}
      <button class="add-tile" data-lact="fx-add">${ICON.plus}<span>Add effect</span></button></div>
    ${defs.notAvailable?.length ? `<div class="sub" style="margin-top:12px">Not available here (they need your screen, audio or GPU shaders, which a background service can't use): ${defs.notAvailable.map(esc).join(', ')}.</div>` : ''}`;
}

function updateLighting() {
  const L = live?.lighting; if (!L) return;
  const st = $('[data-l=light-status]');
  if (st) st.textContent = !lcfg().enabled ? 'off: the lights keep whatever they last showed'
    : L.connected ? `running · ${fmt(L.fps, 0)} fps` : L.status;
  const w = $('[data-l=light-warn]');
  if (w) w.innerHTML = [
    L.openRgbRunning ? 'OpenRGB is running and will fight FanDeck for the lights. Close it and take it out of startup.' : '',
    env.conflicts?.some((c) => /mystic|ledkeeper/i.test(c)) ? 'MSI Mystic Light service is running: uninstall MSI Center so it can\'t change the lights back.' : '',
  ].filter(Boolean).map((t) => `<div class="banner">${ICON.warn}<span>${t}</span></div>`).join('');
  for (const [zid, cols] of Object.entries(L.frame ?? {})) {
    const s = $(`[data-strip="${zid}"]`); if (!s) continue;
    const cells = s.children;
    for (let i = 0; i < cells.length; i++) cells[i].style.background = cols[i] ?? '#000';
  }
}

document.addEventListener('click', (e) => {
  const b = e.target.closest('[data-lact]'); if (!b) return;
  const l = lcfg(), sc = scene(), act = b.dataset.lact;
  const fxEl = b.closest('[data-fx]'), fx = fxEl && sc.effects[+fxEl.dataset.fx];
  const zEl = b.closest('[data-zone]');
  switch (act) {
    case 'import': return send({ cmd: 'importOpenRgb' });
    case 'zone-rename': {
      const z = lightDefs.zones.find((x) => x.id === zEl.dataset.zone);
      return ask('Name this port', zoneName(z), (v) => { zoneCfg(z.id).name = v && v !== z.defaultName ? v : null; commit(); });
    }
    case 'scene-rename': return ask('Rename scene', sc.name, (v) => { sc.name = v; commit(); });
    case 'scene-new': return ask('New scene', uniqueName('Scene', l.scenes.map((s) => s.name)), (v) => {
      const s = { id: uid(), name: v, effects: [newEffect()] }; l.scenes.push(s); l.activeSceneId = s.id; commit();
    });
    case 'scene-dup': return ask('Duplicate scene', uniqueName(sc.name + ' copy', l.scenes.map((s) => s.name)), (v) => {
      const s = structuredClone(sc); s.id = uid(); s.name = v; s.effects.forEach((x) => (x.id = uid()));
      l.scenes.push(s); l.activeSceneId = s.id; commit();
    });
    case 'scene-del': return confirmBox('Delete scene', `Delete “${sc.name}”?`, 'Delete', () => {
      l.scenes = l.scenes.filter((s) => s !== sc); l.activeSceneId = l.scenes[0]?.id; commit();
    });
    case 'fx-add': sc.effects.push(newEffect()); return commit();
    case 'fx-del': sc.effects.splice(+fxEl.dataset.fx, 1); return commit();
    case 'fx-zone': {
      const z = b.dataset.v;
      fx.zones = fx.zones.includes(z) ? fx.zones.filter((x) => x !== z) : [...fx.zones, z];
      // A zone shows one effect: take it off the others in this scene.
      if (fx.zones.includes(z)) for (const o of sc.effects) if (o !== fx) o.zones = o.zones.filter((x) => x !== z);
      return commit();
    }
    case 'brush': brush = b.dataset.v || null; return render();
    case 'paint-all': case 'paint-clear': {
      const z = lightDefs.zones.find((x) => x.id === zEl.dataset.zone);
      (fx.paint ??= {})[z.id] = act === 'paint-all' ? Array(zoneLeds(z)).fill(brush) : [];
      return commit();
    }
    case 'color-add': fx.colors = [...(fx.colors ?? []), fx.colors?.at(-1) ?? '#22c55e']; return commit();
    case 'color-del': fx.colors.splice(+b.dataset.k, 1); return commit();
  }
});

function newEffect(effect = 'RainbowWave') {
  const sp = fxSpec(effect);
  const base = ['#ff0000', '#00ff00', '#0000ff', '#ffaa00', '#ff00e6', '#00ffaa'];
  return { id: uid(), effect, enabled: true, zones: [], speed: 50, brightness: 100, colors: base.slice(0, Math.max(sp?.colors ?? 0, 1)), randomColors: false, options: {} };
}

document.addEventListener('change', (e) => {
  const el = e.target; if (!lightDefs || !el.closest('#view-lighting')) return;
  const l = lcfg(), sc = scene();
  const fxEl = el.closest('[data-fx]'), fx = fxEl && sc.effects[+fxEl.dataset.fx];
  const zEl = el.closest('[data-zone]');
  if (el.dataset.lset === 'enabled') { l.enabled = el.checked; return commit(); }
  if (el.dataset.lset === 'scene') { l.activeSceneId = el.value; return commit(); }
  if (el.dataset.lzone === 'ledCount') {
    const z = lightDefs.zones.find((x) => x.id === zEl.dataset.zone);
    zoneCfg(z.id).ledCount = Math.max(1, Math.min(z.maxLeds, Math.round(+el.value || 1))); return commit();
  }
  if (el.dataset.lzone === 'reverse') { zoneCfg(zEl.dataset.zone).reverse = el.checked; return commit({ render: false }); }
  if (el.dataset.lfx === 'effect') {
    const sp = fxSpec(el.value); fx.effect = el.value; fx.options = {};
    while ((fx.colors?.length ?? 0) < (sp?.colors ?? 0)) fx.colors.push(newEffect(el.value).colors[fx.colors.length] ?? '#ffffff');
    return commit();
  }
  if (el.dataset.lfx === 'brush') { brush = el.value; return render(); }
  if (el.dataset.lfx === 'enabled') { fx.enabled = el.checked; return commit(); }
  if (el.dataset.lfx === 'randomColors') { fx.randomColors = el.checked; return commit({ render: false }); }
  if (el.dataset.lopt && (el.tagName === 'SELECT' || el.type === 'number')) { (fx.options ??= {})[el.dataset.lopt] = Math.max(0, Math.round(+el.value || 0)); return commit(); }
  if (el.dataset.lopt && el.type === 'checkbox') { (fx.options ??= {})[el.dataset.lopt] = el.checked ? 1 : 0; return commit({ render: false }); }
});
document.addEventListener('input', (e) => {
  const el = e.target; if (!lightDefs || !el.closest('#view-lighting')) return;
  const l = lcfg(), sc = scene();
  const fxEl = el.closest('[data-fx]'), fx = fxEl && sc.effects[+fxEl.dataset.fx];
  const label = (txt) => { const n = el.nextElementSibling; if (n?.classList.contains('rng')) n.textContent = txt; };
  if (el.dataset.lset === 'brightness') { l.brightness = +el.value; label(el.value + '%'); return commit({ render: false }); }
  if (el.dataset.lfx === 'speed') { fx.speed = +el.value; label(el.value); return commit({ render: false }); }
  if (el.dataset.lfx === 'brightness') { fx.brightness = +el.value; label(el.value + '%'); return commit({ render: false }); }
  if (el.dataset.lfx === 'color') { fx.colors[+el.dataset.k] = el.value; return commit({ render: false }); }
  if (el.dataset.lopt && el.type === 'range') { (fx.options ??= {})[el.dataset.lopt] = +el.value; label(el.value); return commit({ render: false }); }
});

// ---------------------------------------------------------------- cooler screen
function scr() { return (cfg.lcd ??= { enabled: false, layout: 'sensors', items: [], background: '#0d0f10', accent: '#22c55e', textColor: '#ffffff', image: null, dim: 35, brightness: 100, rotate: 0, prepared: true }); }

function renderScreen() {
  const el = $('#view-screen');
  if (!lcdDefs) { el.innerHTML = '<div class="sec"><h3>Cooler screen</h3></div><div class="sub">The cooler screen needs a newer FanDeck service.</div>'; return; }
  const l = scr(), max = l.layout === 'gauge' ? 1 : 4;
  const select = (key, value, options) => `<select data-scr="${key}">${options.map(([v, t]) => `<option value="${v}" ${String(value) === String(v) ? 'selected' : ''}>${esc(t)}</option>`).join('')}</select>`;
  const sensorOptions = lcdDefs.sensors.map((s) => [s.id, `${s.label} (${s.unit})`]);
  const slider = (key, label, value) => `<div class="field"><label>${label}</label><input type="range" min="0" max="100" value="${value}" data-scr="${key}"><span class="pct rng">${fmt(value)}%</span></div>`;
  const colour = (key, label) => `<label class="chk"><input type="color" value="${esc(l[key])}" data-scr="${key}">${label}</label>`;
  const readings = l.layout === 'sensors' || l.layout === 'gauge';
  el.innerHTML = `
    <div class="sec"><h3>Cooler screen</h3><span class="count" data-s="status"></span><span class="sp"></span>
      <label class="sw" title="FanDeck drives the screen"><input type="checkbox" data-scr="enabled" ${l.enabled ? 'checked' : ''}><span></span></label></div>
    <div class="light-warn" data-s="warn"></div>
    <div class="screen-cols">
      <div class="card screen-preview"><img data-s="preview" alt="What the screen shows"><div class="sub">Live preview</div></div>
      <div class="card set-card screen-opts">
        <div class="set-row"><span class="lbl">Layout</span>${select('layout', l.layout, [['sensors', 'Sensor readings'], ['gauge', 'One big gauge'], ['clock', 'Clock'], ['picture', 'Picture or GIF only']])}</div>
        ${readings ? l.items.slice(0, max).map((it, i) => `<div class="screen-item" data-item="${i}">${select('sensor', it.sensor, sensorOptions)}
            <input type="text" maxlength="24" placeholder="Label" value="${esc(it.label ?? '')}" data-scr="label">
            <button class="icon-btn danger" data-sact="del" title="Remove">${ICON.trash}</button></div>`).join('')
          + (l.items.length < max ? `<button class="btn sm" data-sact="add">${ICON.plus} Add reading</button>` : '') : ''}
        <div class="set-row"><span class="lbl">Picture or GIF<span class="sub">up to 8 MB, behind any layout</span></span>
          <span class="screen-file"><label class="btn">Choose…<input type="file" accept="image/png,image/jpeg,image/gif,image/bmp" data-scr="file" hidden></label>
          ${l.image ? '<button class="btn" data-sact="noimage">Remove</button>' : ''}</span></div>
        ${l.image && l.layout !== 'picture' ? slider('dim', 'Darken', l.dim) : ''}
        <div class="screen-colours">${colour('background', 'Background')}${colour('accent', 'Accent')}${colour('textColor', 'Text')}</div>
        ${slider('brightness', 'Bright', l.brightness)}
        <div class="set-row"><span class="lbl">Rotation<span class="sub">if it's sideways or upside down on your cooler</span></span>${select('rotate', l.rotate, [[0, '0°'], [90, '90°'], [180, '180°'], [270, '270°']])}</div>
      </div>
    </div>`;
  updateScreen();
}

function updateScreen() {
  const L = live?.lcd, st = $('[data-s=status]'); if (!st || !cfg) return;
  if (!L) { st.textContent = ''; return; }
  st.textContent = !scr().enabled ? 'off: TRCC or the cooler logo has the screen'
    : L.connected ? `running · ${L.width}×${L.height} (type ${L.pm}.${L.sub})` : L.status;
  const img = $('[data-s=preview]');
  if (img && L.preview && img.getAttribute('src') !== L.preview) img.src = L.preview;
  const warn = $('[data-s=warn]');
  const text = !lcdDefs.present ? 'No cooler screen found on USB.'
    : L.trccRunning && scr().enabled ? 'TRCC is running and has the screen. Quit it from the tray and switch off its start-with-Windows option; FanDeck takes over by itself.' : '';
  if (warn.dataset.text !== text) { warn.dataset.text = text; warn.innerHTML = text ? `<div class="banner">${ICON.warn}<span>${text}</span></div>` : ''; }
}

document.addEventListener('click', (e) => {
  const b = e.target.closest('[data-sact]'); if (!b) return;
  const l = scr();
  if (b.dataset.sact === 'add') l.items.push({ sensor: lcdDefs.sensors[0]?.id ?? '', label: null });
  if (b.dataset.sact === 'del') l.items.splice(+b.closest('[data-item]').dataset.item, 1);
  if (b.dataset.sact === 'noimage') l.image = null;
  commit();
});
document.addEventListener('change', (e) => {
  const el = e.target, key = el.dataset?.scr; if (!key) return;
  const l = scr(), item = el.closest('[data-item]');
  if (key === 'file') {
    const file = el.files[0]; if (!file) return;
    if (file.size > 8 * 1024 * 1024) return toast('That file is over 8 MB.', true);
    const reader = new FileReader();
    reader.onload = () => send({ cmd: 'lcdImage', data: reader.result.slice(reader.result.indexOf(',') + 1) });
    return reader.readAsDataURL(file);
  }
  if (key === 'sensor') { l.items[+item.dataset.item].sensor = el.value; return commit(); }
  if (key === 'label') { l.items[+item.dataset.item].label = el.value.trim() || null; return commit({ render: false }); }
  if (key === 'enabled') { l.enabled = el.checked; return commit(); }
  if (key === 'layout') { l.layout = el.value; return commit(); }
  if (key === 'rotate') { l.rotate = +el.value; return commit({ render: false }); }
});
document.addEventListener('input', (e) => {
  const el = e.target, key = el.dataset?.scr;
  if (['dim', 'brightness'].includes(key)) { scr()[key] = +el.value; el.nextElementSibling.textContent = el.value + '%'; return commit({ render: false }); }
  if (['background', 'accent', 'textColor'].includes(key)) { scr()[key] = el.value; return commit({ render: false }); }
});
