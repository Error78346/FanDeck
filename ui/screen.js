// The cooler screen editor. The picture is drawn by the service (so it is exactly what the screen
// shows); the boxes on top of it are for selecting and dragging. Uses helpers from app.js.

var scrSel = null;            // selected element id
var scrShot = null;           // latest rendered preview: { preview, width, height, boxes }
var scrDrag = null;

const SCR_TYPES = { text: 'Text', sensor: 'Sensor', time: 'Time', date: 'Date', weekday: 'Weekday', gauge: 'Gauge', bar: 'Bar' };
const SCR_FORMATS = {
  time: [['HH:mm', '17:49'], ['HH:mm:ss', '17:49:05'], ['h:mm', '5:49'], ['h:mm tt', '5:49 PM']],
  date: [['yyyy/MM/dd', '2026/12/25'], ['dd/MM/yyyy', '25/12/2026'], ['MM/dd/yyyy', '12/25/2026'], ['d MMMM', '25 December'], ['MM/dd', '12/25'], ['dd/MM', '25/12']],
  weekday: [['DDD', 'FRI'], ['ddd', 'Fri'], ['dddd', 'Friday']],
};

function scr() {
  const l = (cfg.lcd ??= { enabled: true, brightness: 100, rotate: 90, defaultFont: 'Segoe UI', activeThemeId: null, themes: [] });
  if (!l.themes.length) l.themes.push(blankTheme('Theme'));
  return l;
}
function scrTheme() { const l = scr(); return l.themes.find((t) => t.id === l.activeThemeId) ?? l.themes[0]; }
function scrElement() { return scrTheme().elements.find((e) => e.id === scrSel); }
function scrSize() { const t = scrTheme(); return { w: t.width || 480, h: t.height || 854 }; }

function blankTheme(name) {
  return { id: uid(), name, width: 480, height: 854, background: '#0d0f10', image: null, cropX: 0, cropY: 0, cropW: 0, cropH: 0, dim: 0, mask: null, maskOn: false, maskX: 240, maskY: 427, shadow: true, elements: [] };
}
function newElementOf(type) {
  const { w, h } = scrSize(), first = lcdDefs.sensors[0]?.id ?? null;
  const size = { gauge: 300, bar: 320, sensor: 80, time: 90, date: 44, weekday: 36, text: 44 }[type];
  return { id: uid(), type, x: w / 2, y: h / 2, size, font: null, bold: false, italic: false, color: '#ffffff', text: type === 'text' ? 'Text' : null,
    sensor: ['sensor', 'gauge', 'bar'].includes(type) ? first : null, format: SCR_FORMATS[type]?.[0][0] ?? null, showUnit: true };
}
function scrName(e) {
  if (e.type === 'text') return e.text || '(empty)';
  if (e.sensor !== null && ['sensor', 'gauge', 'bar'].includes(e.type)) return lcdDefs.sensors.find((s) => s.id === e.sensor)?.label ?? 'sensor not found';
  return SCR_FORMATS[e.type]?.find((f) => f[0] === e.format)?.[1] ?? '';
}

// Edits go out right away while dragging or sliding, so the screen follows the mouse.
var scrSentAt = 0;
function scrLive() {
  if (Date.now() - scrSentAt > 120) { scrSentAt = Date.now(); send({ cmd: 'setConfig', config: cfg }); }
  commit({ render: false });
}

const opt = (value, current, label) => `<option value="${esc(value)}" ${String(value) === String(current ?? '') ? 'selected' : ''}>${esc(label)}</option>`;
const scrRow = (label, control) => `<div class="scr-row"><label>${label}</label>${control}</div>`;
const scrRange = (key, value, min, max, unit = '') => `<input type="range" min="${min}" max="${max}" value="${value}" data-scr="${key}"><span class="val">${Math.round(value)}${unit}</span>`;
const scrNum = (key, value) => `<input type="number" value="${Math.round(value)}" data-scr="${key}">`;
const scrCheck = (key, on, label) => `<label class="chk"><input type="checkbox" data-scr="${key}" ${on ? 'checked' : ''}>${label}</label>`;
const scrFile = (key, label, accept) => `<label class="btn">${label}<input type="file" accept="${accept}" data-scr="${key}" hidden></label>`;
const fontOptions = (current, first) => (first ? opt('', current, first) : '') + lcdDefs.fonts.map((f) => opt(f, current, f)).join('');

function selectedCard() {
  const e = scrElement();
  if (!e) return '<div class="card"><h4>Selected item</h4><div class="sub">Click something on the picture or in the list to change it.</div></div>';
  const timed = !!SCR_FORMATS[e.type], sensed = ['sensor', 'gauge', 'bar'].includes(e.type), worded = !['gauge', 'bar'].includes(e.type);
  return `<div class="card"><h4>${SCR_TYPES[e.type]}</h4>
    ${e.type === 'text' ? scrRow('Words', `<input type="text" maxlength="60" value="${esc(e.text ?? '')}" data-scr="el.text">`) : ''}
    ${sensed ? scrRow('Shows', `<select data-scr="el.sensor">${lcdDefs.sensors.map((s) => opt(s.id, e.sensor, `${s.label} (${s.unit})`)).join('')}</select>`) : ''}
    ${e.type === 'sensor' ? scrRow('', scrCheck('el.showUnit', e.showUnit, 'Show the unit (°C, %, …)')) : ''}
    ${timed ? scrRow('Looks like', `<select data-scr="el.format">${SCR_FORMATS[e.type].map((f) => opt(f[0], e.format, f[1])).join('')}</select>`) : ''}
    ${worded ? scrRow('Font', `<select data-scr="el.font">${fontOptions(e.font, `Default (${scr().defaultFont})`)}</select>`) : ''}
    ${worded ? scrRow('Style', scrCheck('el.bold', e.bold, 'Bold') + scrCheck('el.italic', e.italic, 'Italic')) : ''}
    ${scrRow('Size', scrRange('el.size', e.size, 10, scrMaxSize(e)))}
    ${scrRow('Colour', `<input type="color" value="${esc(e.color)}" data-scr="el.color">`)}
    ${scrRow('Position', `X ${scrNum('el.x', e.x)} Y ${scrNum('el.y', e.y)}`)}
    <div class="scr-btns"><button class="btn" data-sact="center-x">Centre across</button><button class="btn" data-sact="center-y">Centre down</button>
      <button class="btn" data-sact="front">Bring to front</button><button class="btn" data-sact="copy">Duplicate</button><button class="btn danger" data-sact="del">Delete</button></div>
  </div>`;
}

const scrMaxSize = (e) => (e.type === 'gauge' || e.type === 'bar' ? 600 : 400);
// A bar is too thin to pull from above or below, so it only gets the side arrows.
const scrGrips = (e) => (e.type === 'bar' ? ['l', 'r'] : ['l', 'r', 't', 'b'])
  .map((side) => `<i class="scr-grip ${side}" title="Resize">${side === 'l' || side === 'r' ? '↔' : '↕'}</i>`).join('');

function renderScreen() {
  const view = $('#view-screen');
  if (!lcdDefs) { view.innerHTML = '<div class="sec"><h3>Cooler screen</h3></div><div class="sub">The cooler screen needs a newer FanDeck service.</div>'; return; }
  const l = scr(), t = scrTheme(), { w, h } = scrSize();
  const height = Math.min(620, Math.max(360, innerHeight - 280)), width = Math.round(height * w / h);
  const listScroll = view.querySelector('.scr-items')?.scrollTop ?? 0;
  view.innerHTML = `
    <div class="sec"><h3>Cooler screen</h3><span class="count" data-s="status"></span><span class="sp"></span>
      <label class="sw" title="FanDeck drives the screen"><input type="checkbox" data-scr="enabled" ${l.enabled ? 'checked' : ''}><span></span></label></div>
    <div class="light-warn" data-s="warn"></div>
    <div class="scr-bar"><span class="pb-label">Theme</span>
      <select data-scr="theme">${l.themes.map((x) => opt(x.id, t.id, x.name)).join('')}</select>
      <button class="icon-btn" data-sact="theme-rename" title="Rename theme">${ICON.pencil}</button>
      <button class="icon-btn" data-sact="theme-dup" title="Duplicate theme">${ICON.dup}</button>
      <button class="icon-btn" data-sact="theme-new" title="New blank theme">${ICON.plus}</button>
      <button class="icon-btn danger" data-sact="theme-del" title="Delete theme" ${l.themes.length < 2 ? 'disabled' : ''}>${ICON.trash}</button>
      <span class="sp"></span>
      ${lcdDefs.trccFound ? '<button class="btn" data-sact="import">Import from TRCC</button>' : ''}</div>
    <div class="scr-cols">
      <div class="scr-stage-wrap">
        <div class="scr-stage" tabindex="0" style="width:${width}px;height:${height}px">
          <img alt="" ${scrShot ? `src="${scrShot.preview}"` : ''}><div class="scr-guide v"></div><div class="scr-guide h"></div>
          ${t.elements.map((e) => `<div class="scr-h ${e.id === scrSel ? 'on' : ''}" data-el="${esc(e.id)}" title="${esc(SCR_TYPES[e.type])}: ${esc(scrName(e))}">${scrGrips(e)}</div>`).join('')}
        </div>
        <div class="sub">Drag to move, pull an arrow to resize, Del to remove.</div>
      </div>
      <div class="scr-side">
        <div class="card"><h4>Add to the screen</h4>
          <div class="scr-add">${Object.entries(SCR_TYPES).map(([k, v]) => `<button class="btn" data-sact="add" data-v="${k}">${ICON.plus} ${v}</button>`).join('')}</div>
          <div class="scr-items">${t.elements.map((e) => `<button class="scr-item ${e.id === scrSel ? 'on' : ''}" data-sact="pick" data-v="${esc(e.id)}"><b>${SCR_TYPES[e.type]}</b><span>${esc(scrName(e))}</span></button>`).join('')}</div>
        </div>
        ${selectedCard()}
        <div class="card"><h4>Background</h4>
          <div class="scr-btns">${scrFile('image', t.image ? 'Change picture or video…' : 'Choose picture or video…', 'image/png,image/jpeg,image/gif,image/bmp,image/webp,video/*')}
            ${t.image ? '<button class="btn" data-sact="crop">Crop…</button><button class="btn" data-sact="noimage">Remove</button>' : ''}</div>
          ${t.image ? scrRow('Darken', scrRange('dim', t.dim, -100, 100, '%')) + '<div class="sub">Below zero lightens the picture.</div>' : ''}
          ${scrRow('Colour', `<input type="color" value="${esc(t.background)}" data-scr="background"><span class="sub">behind everything</span>`)}
        </div>
        <div class="card"><h4>Overlay picture</h4>
          <div class="scr-btns">${scrFile('mask', t.mask ? 'Change…' : 'Choose a transparent PNG…', 'image/png,image/gif')}${t.mask ? '<button class="btn" data-sact="nomask">Remove</button>' : ''}</div>
          ${t.mask ? scrRow('', scrCheck('maskOn', t.maskOn, 'Show it')) + scrRow('Position', `X ${scrNum('maskX', t.maskX)} Y ${scrNum('maskY', t.maskY)}`) : ''}
        </div>
        <div class="card"><h4>Text and screen</h4>
          ${scrRow('Default font', `<select data-scr="defaultFont">${fontOptions(l.defaultFont)}</select>`)}
          ${scrRow('', '<button class="btn" data-sact="all-default">Use it for everything in this theme</button>')}
          ${scrRow('', scrCheck('shadow', t.shadow, 'Shadow behind text (easier to read)'))}
          ${scrRow('Brightness', scrRange('brightness', l.brightness, 0, 100, '%'))}
          ${scrRow('Mounting', `<select data-scr="rotate">${[0, 90, 180, 270].map((v) => opt(v, l.rotate, v + '°')).join('')}</select><span class="sub">if it's upside down</span>`)}
        </div>
      </div>
    </div>`;
  const list = view.querySelector('.scr-items'); if (list) list.scrollTop = listScroll;
  placeHandles();
  updateScreen();
}

// Where the boxes go: what the service measured, or a guess until its picture arrives.
function placeHandles() {
  const { w, h } = scrSize();
  for (const box of document.querySelectorAll('.scr-h')) {
    const e = scrTheme().elements.find((x) => x.id === box.dataset.el); if (!e) continue;
    // While resizing, grow the box straight away; the service's measurement lags behind.
    const pulled = scrDrag?.grip && scrDrag.id === e.id ? e.size / scrDrag.size : 0;
    const measured = pulled ? [0, 0, scrDrag.w * pulled, scrDrag.h * pulled] : scrShot?.boxes?.[e.id];
    const bw = measured ? measured[2] : (e.type === 'gauge' || e.type === 'bar' ? e.size : e.size * 2.4) / w;
    const bh = measured ? measured[3] : (e.type === 'gauge' ? e.size : e.type === 'bar' ? Math.max(4, e.size / 14) : e.size * 1.2) / h;
    box.style.cssText = `left:${(e.x / w - bw / 2) * 100}%;top:${(e.y / h - bh / 2) * 100}%;width:${bw * 100}%;height:${bh * 100}%`;
  }
}

function onScreenPreview(m) {
  scrShot = m;
  const img = $('.scr-stage img'); if (!img) return;
  img.src = m.preview;
  if (!scrDrag) placeHandles();
}

function updateScreen() {
  const L = live?.lcd, status = $('[data-s=status]'); if (!status || !cfg) return;
  if (!L) { status.textContent = ''; return; }
  status.textContent = !scr().enabled ? 'off: TRCC or the cooler logo has the screen'
    : L.connected ? `running · ${L.width}×${L.height} (type ${L.pm}.${L.sub})` : L.status;
  const warn = $('[data-s=warn]');
  const text = !lcdDefs.present ? 'No cooler screen found on USB.'
    : L.trccRunning && scr().enabled ? 'TRCC is running and has the screen. Quit it from the tray and switch off its start-with-Windows option; FanDeck takes over by itself.' : '';
  if (warn.dataset.text !== text) { warn.dataset.text = text; warn.innerHTML = text ? `<div class="banner">${ICON.warn}<span>${text}</span></div>` : ''; }
}

// ---- selecting and dragging on the picture
document.addEventListener('pointerdown', (ev) => {
  const box = ev.target.closest('.scr-h'); if (!box || ev.button !== 0) return;
  ev.preventDefault();
  const grip = ev.target.closest('.scr-grip')?.classList;
  if (scrSel !== box.dataset.el) { scrSel = box.dataset.el; renderScreen(); }
  const e = scrElement(), stage = $('.scr-stage'); if (!e) return;
  stage.focus({ preventScroll: true });
  scrDrag = { x: ev.clientX, y: ev.clientY, ex: e.x, ey: e.y, scale: scrSize().w / stage.clientWidth, moved: false };
  if (!grip) return;
  // Resizing is about the item's centre: twice as far from it, twice the size.
  const now = $(`.scr-h[data-el="${CSS.escape(e.id)}"]`), r = now.getBoundingClientRect(), side = grip.contains('l') || grip.contains('r');
  const centre = side ? r.left + r.width / 2 : r.top + r.height / 2;
  Object.assign(scrDrag, { grip: side ? 'x' : 'y', id: e.id, size: e.size, w: r.width / stage.clientWidth, h: r.height / stage.clientHeight,
    centre, from: Math.max(8, Math.abs((side ? ev.clientX : ev.clientY) - centre)) });
});
document.addEventListener('pointermove', (ev) => {
  if (!scrDrag) return;
  const e = scrElement(); if (!e) return;
  if (scrDrag.grip) {
    const away = Math.abs((scrDrag.grip === 'x' ? ev.clientX : ev.clientY) - scrDrag.centre);
    e.size = Math.round(Math.max(10, Math.min(scrMaxSize(e), scrDrag.size * away / scrDrag.from)));
    scrDrag.moved = true;
    placeHandles();
    return scrLive();
  }
  const { w, h } = scrSize(), snap = 7 * scrDrag.scale;
  let x = scrDrag.ex + (ev.clientX - scrDrag.x) * scrDrag.scale, y = scrDrag.ey + (ev.clientY - scrDrag.y) * scrDrag.scale;
  const midX = Math.abs(x - w / 2) < snap, midY = Math.abs(y - h / 2) < snap;
  e.x = Math.round(midX ? w / 2 : Math.max(0, Math.min(w, x)));
  e.y = Math.round(midY ? h / 2 : Math.max(0, Math.min(h, y)));
  $('.scr-guide.v').style.display = midX ? 'block' : 'none';
  $('.scr-guide.h').style.display = midY ? 'block' : 'none';
  scrDrag.moved = true;
  placeHandles();
  scrLive();
});
for (const type of ['pointerup', 'pointercancel']) document.addEventListener(type, () => {
  if (!scrDrag) return;
  const { moved, grip, id, size, w, h } = scrDrag, e = scrElement();
  // Keep the resized box until the next picture brings a fresh measurement.
  if (grip && moved && e && scrShot?.boxes) {
    const k = e.size / size, s = scrSize();
    scrShot.boxes[id] = [e.x / s.w - (w * k) / 2, e.y / s.h - (h * k) / 2, w * k, h * k];
  }
  scrDrag = null;
  if (moved) renderScreen();
});
// Del removes the selected item and arrows nudge it, wherever on the Screen tab you last clicked,
// except while typing in a box (or, for the arrows, while a list or slider has the keyboard).
document.addEventListener('keydown', (ev) => {
  if ($('#view-screen').classList.contains('hidden') || !$('#modal').classList.contains('hidden')) return;
  const e = scrSel && scrElement(); if (!e) return;
  if (ev.target.matches?.('input[type=text], input[type=number], textarea')) return;
  if (ev.key === 'Delete' || ev.key === 'Backspace') {
    ev.preventDefault();
    scrTheme().elements = scrTheme().elements.filter((x) => x !== e); scrSel = null; return commit();
  }
  if (ev.target.matches?.('input, select')) return;
  const step = ev.shiftKey ? 10 : 1;
  const move = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step] }[ev.key];
  if (move) { ev.preventDefault(); e.x += move[0]; e.y += move[1]; placeHandles(); scrLive(); }
});

// ---- buttons
document.addEventListener('click', (ev) => {
  const b = ev.target.closest('[data-sact]'); if (!b) return;
  const l = scr(), t = scrTheme(), e = scrElement(), { w, h } = scrSize(), act = b.dataset.sact;
  const take = (theme) => { l.themes.push(theme); l.activeThemeId = theme.id; scrSel = null; commit(); };
  const names = l.themes.map((x) => x.name);
  switch (act) {
    case 'pick': scrSel = b.dataset.v; return renderScreen();
    case 'add': { const n = newElementOf(b.dataset.v); t.elements.push(n); scrSel = n.id; return commit(); }
    case 'del': t.elements = t.elements.filter((x) => x !== e); scrSel = null; return commit();
    case 'copy': { const n = { ...structuredClone(e), id: uid(), x: e.x + 16, y: e.y + 16 }; t.elements.push(n); scrSel = n.id; return commit(); }
    case 'front': t.elements = [...t.elements.filter((x) => x !== e), e]; return commit();
    case 'center-x': e.x = w / 2; return commit();
    case 'center-y': e.y = h / 2; return commit();
    case 'all-default': t.elements.forEach((x) => (x.font = null)); return commit();
    case 'noimage': t.image = null; return commit();
    case 'nomask': t.mask = null; t.maskOn = false; return commit();
    case 'crop': return send({ cmd: 'lcdSource', theme: t.id });
    case 'import': return send({ cmd: 'lcdImport' });
    case 'theme-new': return ask('New theme', uniqueName('Theme', names), (v) => take({ ...blankTheme(v), width: t.width, height: t.height }));
    case 'theme-dup': return ask('Duplicate theme', uniqueName(t.name + ' copy', names), (v) => take({ ...structuredClone(t), id: uid(), name: v }));
    case 'theme-rename': return ask('Rename theme', t.name, (v) => { t.name = v; commit(); });
    case 'theme-del': return confirmBox('Delete theme', `Delete “${t.name}”?`, 'Delete', () => {
      l.themes = l.themes.filter((x) => x !== t); l.activeThemeId = l.themes[0]?.id; scrSel = null; commit();
    });
  }
});

// ---- fields
function setField(el) {
  const key = el.dataset.scr, l = scr(), t = scrTheme();
  const value = el.type === 'checkbox' ? el.checked : ['range', 'number'].includes(el.type) ? +el.value || 0 : el.value;
  if (key.startsWith('el.')) {
    const e = scrElement(); if (!e) return;
    const prop = key.slice(3);
    e[prop] = prop === 'font' ? value || null : value;
  } else if (['enabled', 'brightness', 'defaultFont'].includes(key)) l[key] = value;
  else if (key === 'rotate') l.rotate = +value;
  else t[key] = value;
}
document.addEventListener('input', (ev) => {
  const el = ev.target, key = el.dataset?.scr;
  if (!key || !['range', 'color', 'text'].includes(el.type)) return;
  setField(el);
  if (el.type === 'range' && el.nextElementSibling) el.nextElementSibling.textContent = el.value + (['dim', 'brightness'].includes(key) ? '%' : '');
  placeHandles();
  scrLive();
});
document.addEventListener('change', (ev) => {
  const el = ev.target, key = el.dataset?.scr; if (!key) return;
  if (key === 'theme') { scr().activeThemeId = el.value; scrSel = null; scrShot = null; return commit(); }
  if (key === 'image' || key === 'mask') return upload(el.files[0], key);
  if (['range', 'color'].includes(el.type)) return;
  setField(el);
  commit();
});

// ---- pictures and video
const readBase64 = (blob) => new Promise((done) => { const r = new FileReader(); r.onload = () => done(r.result.slice(r.result.indexOf(',') + 1)); r.readAsDataURL(blob); });

async function upload(file, kind) {
  if (!file) return;
  const theme = scrTheme().id;
  if (file.type.startsWith('video/')) return uploadVideo(file, theme);
  if (file.size > 8 * 1024 * 1024) return toast('That file is over 8 MB.', true);
  send({ cmd: 'lcdUpload', kind, theme, data: await readBase64(file) });
}

// The window can decode video and the service can't, so send it the first 10 seconds as pictures.
async function uploadVideo(file, theme) {
  const video = document.createElement('video');
  video.muted = true; video.preload = 'auto'; video.src = URL.createObjectURL(file);
  try {
    await new Promise((ok, fail) => { video.onloadeddata = ok; video.onerror = fail; });
    const fps = 12, total = Math.max(1, Math.min(120, Math.floor(video.duration * fps)));
    const k = Math.min(1, 854 / Math.max(video.videoWidth, video.videoHeight));
    const canvas = Object.assign(document.createElement('canvas'), { width: Math.round(video.videoWidth * k), height: Math.round(video.videoHeight * k) });
    toast(`Reading the video (${total} frames)…`);
    for (let i = 0; i < total; i++) {
      await new Promise((ok) => { video.onseeked = ok; video.currentTime = i / fps + 0.001; });
      canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
      const data = canvas.toDataURL('image/jpeg', 0.82);
      send({ cmd: 'lcdFrames', theme, index: i, total, delay: Math.round(1000 / fps), data: data.slice(data.indexOf(',') + 1) });
    }
    toast('Video set as the background.');
  } catch { toast("That video couldn't be read. Try an MP4.", true); }
  finally { URL.revokeObjectURL(video.src); }
}

// ---- cropping: the frame is the screen; the picture is dragged and zoomed inside it.
// Zoomed out past the edges, the theme's background colour shows.
function openCrop(m) {
  const t = scr().themes.find((x) => x.id === m.theme); if (!t) return;
  const aspect = (t.width / t.height) / (m.width / m.height); // frame width/height, in picture fractions
  const fillW = Math.min(1, aspect), fillH = fillW / aspect;  // 100%: the picture just fills the screen
  // The crop is the part of the picture the screen covers; bigger than 1 means there's room around it.
  let c = t.cropW > 0 ? { x: t.cropX, y: t.cropY, w: t.cropW, h: t.cropH } : { x: (1 - fillW) / 2, y: (1 - fillH) / 2, w: fillW, h: fillH };
  const frameH = Math.max(240, Math.min(520, innerHeight - 280)), frameW = Math.round(frameH * t.width / t.height);
  const zoomNow = Math.round(fillW / c.w * 100);
  const box = $('#modal');
  box.innerHTML = `<div class="modal-card" style="width:auto;min-width:380px;max-width:92vw"><h2>Crop the background</h2>
    <div class="crop-box" style="width:${frameW}px;height:${frameH}px;background:${esc(t.background)}"><img src="${m.data}" alt=""></div>
    ${scrRow('Zoom', `<input type="range" min="20" max="500" value="${zoomNow}" id="cropZoom"><span class="val">${zoomNow}%</span>`)}
    <div class="row"><button class="btn" data-fit>Whole picture</button><button class="btn" data-fill>Fill screen</button>
      <button class="btn" data-cancel>Cancel</button><button class="btn primary" data-ok>Use this</button></div></div>`;
  box.classList.remove('hidden');
  const img = box.querySelector('.crop-box img'), area = box.querySelector('.crop-box'), slider = box.querySelector('#cropZoom');
  const place = () => {
    // Inside the picture while it covers the screen; inside the screen once it's smaller.
    const hold = (v, size) => Math.max(Math.min(0, 1 - size), Math.min(Math.max(0, 1 - size), v));
    c.x = hold(c.x, c.w); c.y = hold(c.y, c.h);
    img.style.cssText = `left:${(-c.x / c.w) * 100}%;top:${(-c.y / c.h) * 100}%;width:${100 / c.w}%;height:${100 / c.h}%`;
  };
  const zoom = (percent) => {
    const z = Math.max(20, Math.min(500, percent)), cx = c.x + c.w / 2, cy = c.y + c.h / 2;
    c.w = fillW * 100 / z; c.h = fillH * 100 / z;
    c.x = cx - c.w / 2; c.y = cy - c.h / 2;
    slider.value = z; slider.nextElementSibling.textContent = Math.round(z) + '%';
    place();
  };
  place();
  slider.oninput = () => zoom(+slider.value);
  area.onwheel = (ev) => { ev.preventDefault(); zoom(+slider.value * (ev.deltaY < 0 ? 1.08 : 1 / 1.08)); };
  area.onpointerdown = (ev) => {
    ev.preventDefault();
    const from = { x: ev.clientX, y: ev.clientY, cx: c.x, cy: c.y };
    area.setPointerCapture(ev.pointerId);
    area.onpointermove = (mv) => { c.x = from.cx - (mv.clientX - from.x) / frameW * c.w; c.y = from.cy - (mv.clientY - from.y) / frameH * c.h; place(); };
    area.onpointerup = () => (area.onpointermove = null);
  };
  const close = () => { box.classList.add('hidden'); box.innerHTML = ''; };
  box.onclick = null; box.onkeydown = (ev) => { if (ev.key === 'Escape') close(); };
  box.querySelector('[data-fit]').onclick = () => { zoom(Math.min(fillW, fillH) * 100); c.x = (1 - c.w) / 2; c.y = (1 - c.h) / 2; place(); };
  box.querySelector('[data-fill]').onclick = () => { zoom(100); c.x = (1 - c.w) / 2; c.y = (1 - c.h) / 2; place(); };
  box.querySelector('[data-cancel]').onclick = close;
  box.querySelector('[data-ok]').onclick = () => { Object.assign(t, { cropX: c.x, cropY: c.y, cropW: c.w, cropH: c.h }); close(); commit(); };
}
