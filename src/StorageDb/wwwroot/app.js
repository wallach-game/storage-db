'use strict';

const view = document.getElementById('view');
let stopScanner = null;

// ---------- helpers ----------
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

async function api(method, url, body) {
  const opts = { method, headers: {} };
  if (body instanceof Blob) { opts.body = body; opts.headers['Content-Type'] = body.type; }
  else if (body !== undefined) { opts.body = JSON.stringify(body); opts.headers['Content-Type'] = 'application/json'; }
  const res = await fetch(url, opts);
  if (!res.ok) {
    let msg = await res.text(), data = null;
    try { data = JSON.parse(msg); msg = typeof data === 'string' ? data : data.detail || data.message || data.title || msg; } catch { }
    const err = new Error(msg || res.statusText);
    err.status = res.status;
    err.data = data;
    throw err;
  }
  if (res.status === 204) return null;
  const text = await res.text();
  return text ? JSON.parse(text) : null;
}

let toastTimer;
function toast(msg, error = false) {
  const t = document.getElementById('toast');
  t.textContent = msg;
  t.className = 'toast' + (error ? ' error' : '');
  t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => t.hidden = true, error ? 5000 : 2500);
}

function run(fn) {
  return async (...a) => { try { await fn(...a); } catch (e) { toast(e.message, true); } };
}

// like run(), but ignores further calls until the first one finished (and greys out the pressed button):
// a slow request (e.g. a stuck printer) must not let repeated clicks create the same item again and again
function runOnce(fn) {
  let busy = false;
  return async (...a) => {
    const ev = a[0];
    ev?.preventDefault?.();   // a repeated submit must not fall through to a native form submit
    if (busy) return;
    busy = true;
    const btn = ev?.submitter ?? (ev?.currentTarget?.tagName === 'BUTTON' ? ev.currentTarget : null);
    if (btn) btn.disabled = true;
    try { await fn(...a); } catch (e) { toast(e.message, true); }
    finally { busy = false; if (btn) btn.disabled = false; }
  };
}

function parseHash() {
  const [path, query = ''] = location.hash.replace(/^#/, '').split('?');
  return { parts: path.split('/').filter(Boolean), params: new URLSearchParams(query) };
}

// amount / max amount (both optional)
const num = n => Number.isInteger(n) ? String(n) : String(+n.toFixed(3));
const hasAmount = it => it.quantity != null || it.maxQuantity != null;
const amountText = it => `${num(it.quantity ?? 0)}${it.maxQuantity != null ? ` / ${num(it.maxQuantity)}` : ''}`;
// occupancy: how full a box is (%, over 100 = overfilled); size: an item's share of a box, typed or estimated
const pctText = v => `${num(Math.round(v * 10) / 10)} %`;
const missingBadge = it => it.missingAt
  ? `<span class="missing-badge">⚠ ${it.seenIn ? `misplaced (seen in ${esc(it.seenInName ?? '?')})` : 'missing'}</span> ` : '';
const occupancyMeta = it => it.occupancy != null
  ? ` · <span class="${it.occupancy > 100 ? 'amount-empty' : ''}" title="Occupancy">▣ ${pctText(it.occupancy)}</span>` : '';
const amountMeta = it => hasAmount(it)
  ? ` · <span class="${(it.quantity ?? 0) <= 0 ? 'amount-empty' : ''}">${amountText(it)}</span>` : '';
const materialsMeta = it => (it.tags?.length ? ` · ${it.tags.map(t => '#' + esc(t)).join(' ')}` : '')
  + (it.materials?.length ? ` · ${it.materials.map(esc).join(', ')}` : '');

const thumb = it => it.photoId
  ? `<img class="thumb" src="/api/photos/${it.photoId}" loading="lazy" alt="">`
  : `<span class="thumb">${it.childCount ? '📦' : '▫'}</span>`;

function itemList(items, emptyText) {
  if (!items.length) return `<div class="empty">${emptyText}</div>`;
  return `<ul class="list">${items.map(it => `
    <li><a href="#/item/${it.id}">
      ${thumb(it)}
      <span class="info">
        <div class="name">${esc(it.name)}</div>
        <div class="meta">${missingBadge(it)}<span class="code">${esc(it.code)}</span>${amountMeta(it)}${occupancyMeta(it)}${materialsMeta(it)}${it.childCount ? ` · ${it.childCount} inside` : ''}${it.printedAt || it.codes?.length ? '' : ' · <span title="Sticker not printed yet">🖨 not printed</span>'}</div>
      </span>
      <span class="chev">›</span>
    </a></li>`).join('')}</ul>`;
}

function crumbs(path, current) {
  const links = [`<a href="#/">Home</a>`, ...path.map(p => `<a href="#/item/${p.id}">${esc(p.name)}</a>`)];
  if (current) links.push(`<span>${esc(current)}</span>`);
  return `<div class="crumbs">${links.join('<span class="sep">/</span>')}</div>`;
}

// In-app confirmation for big actions. message is HTML (escape names). Esc / outside = cancel.
function confirmBox(message, { ok = 'OK', danger = false } = {}) {
  return new Promise(resolve => {
    const d = document.createElement('div');
    d.className = 'modal-backdrop';
    d.innerHTML = `<div class="modal card" role="dialog" aria-modal="true">
        <div class="modal-text">${message}</div>
        <div class="actions" style="margin-bottom:0">
          <button type="button" class="btn ${danger ? 'danger-solid' : 'primary'}" data-ok>${esc(ok)}</button>
          <button type="button" class="btn" data-cancel>Cancel</button>
        </div>
      </div>`;
    const key = e => { if (e.key === 'Escape') { e.preventDefault(); done(false); } };
    const done = v => { d.remove(); document.removeEventListener('keydown', key, true); resolve(v); };
    d.querySelector('[data-ok]').onclick = () => done(true);
    d.querySelector('[data-cancel]').onclick = () => done(false);
    d.onclick = e => { if (e.target === d) done(false); };
    document.addEventListener('keydown', key, true);
    document.body.appendChild(d);
    d.querySelector('[data-cancel]').focus();   // Enter alone never confirms
  });
}
const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;

// our sticker is used unless the item has its own EAN; if one was printed anyway, keep it current
const usesSticker = it => !it.codes?.length || !!it.printedAt;

// last state of "Print sticker after saving" on this device (null = never set, defaults to on)
function lastPrintChoice() {
  try { const v = localStorage.getItem('printNew'); return v === null ? null : v === '1'; } catch { return null; }
}

async function renameItem(id, name, all, reprint, typeCount = 1) {
  if (all && typeCount > 1 && !await confirmBox(
    `Rename <b>${plural(typeCount, 'item')}</b> of this type to <b>${esc(name)}</b>${reprint ? ' and reprint their stickers' : ''}?`,
    { ok: 'Rename all' })) return false;
  const renamed = await api('POST', `/api/items/${id}/rename`, { name, all });
  const toPrint = reprint ? renamed.filter(usesSticker).map(i => i.id) : [];
  const what = renamed.length > 1 ? `Renamed ${renamed.length} items` : 'Renamed';
  if (!toPrint.length) { toast(what); return; }
  try {
    await printItems(toPrint, { confirmed: true });
    toast(`${what} · ${toPrint.length} sticker${toPrint.length === 1 ? '' : 's'} reprinted`);
  } catch (err) { toast(`${what}, but printing failed: ${err.message}`, true); }
}

async function duplicateItem(id, { print = true } = {}) {
  const copy = await api('POST', `/api/items/${id}/duplicate`);
  if (copy.codes.length || !print) toast(`Duplicated as ${copy.code}`);   // has its own EAN: no sticker needed
  else try {
    await printItems([copy.id]);
    toast(`Duplicated as ${copy.code} · sticker printed`);
  } catch (e) {
    toast(`Duplicated as ${copy.code}, but printing failed: ${e.message}`, true);
  }
  refreshBadge();
  location.hash = `#/item/${copy.id}`;
}

async function printItems(ids, { confirmed = false } = {}) {
  if (!confirmed && ids.length >= 3 && !await confirmBox(`Print <b>${plural(ids.length, 'sticker')}</b>?`, { ok: 'Print' })) return false;
  const r = await api('POST', '/api/print', { ids });
  toast(`Printed ${r.printed} sticker${r.printed === 1 ? '' : 's'}`);
  refreshBadge();
  return true;
}

async function refreshBadge() {
  try {
    const items = await api('GET', '/api/items/unprinted');
    const b = document.getElementById('unprinted-badge');
    b.textContent = items.length;
    b.hidden = !items.length;
  } catch { }
}

// Resize photos on the phone before upload (keeps the DB small)
async function shrinkImage(file, max = 1600) {
  const bmp = await createImageBitmap(file);
  const scale = Math.min(1, max / Math.max(bmp.width, bmp.height));
  const canvas = document.createElement('canvas');
  canvas.width = Math.round(bmp.width * scale);
  canvas.height = Math.round(bmp.height * scale);
  canvas.getContext('2d').drawImage(bmp, 0, 0, canvas.width, canvas.height);
  return new Promise(res => canvas.toBlob(res, 'image/jpeg', 0.85));
}

// ---------- capture card / webcam ----------
// Live preview from a video device (HDMI capture card with DSLR on a tripod) with one Capture button.
// The chosen device is remembered per browser; a device named "capture" is preferred by default.
async function openCapture(container, onBlob) {
  closeCapture();
  container.innerHTML = `
    <div class="capture card">
      <video playsinline muted autoplay></video>
      <div class="capture-bar">
        <select aria-label="Camera"></select>
        <button type="button" class="btn primary capture-btn">📸 Capture</button>
        <button type="button" class="btn capture-close">Close</button>
      </div>
    </div>`;
  const video = container.querySelector('video');
  const select = container.querySelector('select');
  const btn = container.querySelector('.capture-btn');
  let stream;

  const start = async deviceId => {
    stream?.getTracks().forEach(t => t.stop());
    stream = await navigator.mediaDevices.getUserMedia({
      video: { deviceId: deviceId ? { exact: deviceId } : undefined, width: { ideal: 1920 }, height: { ideal: 1080 } },
    });
    video.srcObject = stream;
    const id = stream.getVideoTracks()[0].getSettings().deviceId;
    try { localStorage.setItem('captureDevice', id); } catch { }
    return id;
  };

  if (!navigator.mediaDevices?.getUserMedia) throw new Error('Camera needs HTTPS or localhost.');
  let saved = null;
  try { saved = localStorage.getItem('captureDevice'); } catch { }
  let current;
  try { current = await start(saved); } catch { current = await start(null); }

  // labels are only available after permission was granted
  const devices = (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'videoinput');
  if (!saved) {
    const card = devices.find(d => /capture|hdmi|cam link|elgato/i.test(d.label));
    if (card && card.deviceId !== current) current = await start(card.deviceId);
  }
  select.innerHTML = devices.map((d, i) =>
    `<option value="${d.deviceId}" ${d.deviceId === current ? 'selected' : ''}>${esc(d.label || `Camera ${i + 1}`)}</option>`).join('');
  select.onchange = run(() => start(select.value));

  btn.onclick = run(async () => {
    if (!video.videoWidth) return;
    btn.disabled = true;
    try {
      const canvas = document.createElement('canvas');
      canvas.width = video.videoWidth;
      canvas.height = video.videoHeight;
      canvas.getContext('2d').drawImage(video, 0, 0);
      const blob = await new Promise(res => canvas.toBlob(res, 'image/jpeg', 0.9));
      container.querySelector('.capture').animate([{ opacity: .3 }, { opacity: 1 }], 250);
      await onBlob(blob);
    } finally { btn.disabled = false; }
  });

  const close = () => { stream?.getTracks().forEach(t => t.stop()); container.innerHTML = ''; stopCapture = null; };
  container.querySelector('.capture-close').onclick = close;
  stopCapture = close;
}
let stopCapture = null;
function closeCapture() { if (stopCapture) stopCapture(); }

// Chips + text box for a list of values (materials, product codes). Enter or comma adds.
function chipEditor(box, initial, { ignoreCase = false, onChange } = {}) {
  const input = box.querySelector('input');
  const list = [...initial];
  const same = (a, b) => ignoreCase ? a.toLowerCase() === b.toLowerCase() : a === b;
  const changed = () => onChange?.(list);
  const render = () => {
    box.querySelectorAll('.chip').forEach(c => c.remove());
    input.insertAdjacentHTML('beforebegin', list.map((v, i) =>
      `<span class="chip">${esc(v)}<button type="button" data-rm="${i}" aria-label="Remove ${esc(v)}">×</button></span>`).join(''));
    box.querySelectorAll('[data-rm]').forEach(b => b.onclick = () => { list.splice(+b.dataset.rm, 1); render(); changed(); });
  };
  const add = text => {
    let added = false;
    for (const part of String(text).split(',')) {
      const v = part.trim().replace(/\s+/g, ' ');
      if (v && !list.some(x => same(x, v))) { list.push(v); added = true; }
    }
    render();
    if (added) changed();
  };
  const flush = () => { if (input.value.trim()) add(input.value); input.value = ''; };
  input.addEventListener('keydown', e => {
    if (e.key === 'Enter' || e.key === ',') { e.preventDefault(); flush(); }
    else if (e.key === 'Backspace' && !input.value && list.length) { list.pop(); render(); changed(); }
  });
  input.addEventListener('change', flush);   // picked from suggestions / left the field
  box.addEventListener('click', e => { if (e.target === box) input.focus(); });
  render();
  return { add, values: () => { flush(); return [...list]; } };
}

// Full-screen camera that reads one code, then closes (e.g. EAN into the edit form).
// A scan made on the phone is accepted too, so it also works on a PC without a camera.
async function scanOnce(onCode) {
  const d = document.createElement('div');
  d.className = 'scan-overlay';
  d.innerHTML = `<div class="scanner"><video playsinline muted></video><div class="frame"></div></div>
    <div class="scan-overlay-hint">Scan here or with the phone</div>
    <button type="button" class="btn">Cancel</button>`;
  document.body.appendChild(d);
  let stop = null, done = false;
  const release = waitForRemoteScans(ev => got(ev.code));
  const close = () => { if (done) return; done = true; release(); try { stop?.(); } catch { } d.remove(); };
  const got = code => {
    if (done || !code) return;
    navigator.vibrate?.(60);
    close();
    onCode(code);
  };
  d.querySelector('button').onclick = close;
  try {
    stop = await startCamera(d.querySelector('video'), got);
    if (done) stop();
    else addTorchButton(d.querySelector('.scanner'), d.querySelector('video'));
  } catch (e) {
    if (!done) d.querySelector('.scanner').innerHTML =
      `<div class="empty" style="height:100%;display:grid;place-items:center;padding:16px">${esc(e.message)}<br><br>Scan with the phone instead.</div>`;
  }
}

function lightbox(src) {
  const d = document.createElement('div');
  d.className = 'lightbox';
  d.innerHTML = `<img src="${src}" alt="">`;
  d.onclick = () => d.remove();
  document.body.appendChild(d);
}

// ---------- views ----------
async function homeView(params) {
  const q = params.get('q') || '';
  const material = params.get('material') || '';
  const tag = params.get('tag') || '';
  const type = params.get('type') || '';
  document.querySelector('#search input').value = q;
  const query = type ? `?type=${encodeURIComponent(type)}` : material ? `?material=${encodeURIComponent(material)}` : tag ? `?tag=${encodeURIComponent(tag)}`
    : q ? `?q=${encodeURIComponent(q)}` : '';
  const filtered = q || material || tag || type;
  const [items, materials, tags, missing] = await Promise.all([
    api('GET', '/api/items' + query),
    filtered ? [] : api('GET', '/api/materials'),
    filtered ? [] : api('GET', '/api/tags'),
    filtered ? [] : api('GET', '/api/items/missing'),
  ]);
  const title = type ? `Type: ${esc(items[0]?.name ?? '')} (${items.length})` : material ? `Material: ${esc(material)}` : tag ? `Tag: #${esc(tag)}` : q ? `Results for “${esc(q)}”` : 'All locations';
  view.innerHTML = `
    ${material ? crumbs([], `Material: ${material}`) : tag ? crumbs([], `Tag: #${tag}`) : ''}
    <div class="toolbar">
      <h1>${title}</h1>
      <a class="btn primary" href="#/new">+ New item</a>
    </div>
    ${missing.length ? `<div class="chips browse"><a class="chip missing-badge" href="#/missing">⚠ Missing <span>${missing.length}</span></a></div>` : ''}
    ${tags.length ? `<div class="chips browse">${tags.map(t =>
      `<a class="chip tag" href="#/?tag=${encodeURIComponent(t.name)}">#${esc(t.name)} <span>${t.count}</span></a>`).join('')}</div>` : ''}
    ${materials.length ? `<div class="chips browse">${materials.map(m =>
      `<a class="chip" href="#/?material=${encodeURIComponent(m.name)}">${esc(m.name)} <span>${m.count}</span></a>`).join('')}</div>` : ''}
    ${itemList(items, filtered ? 'Nothing found.' : 'No items yet. Create a first location, e.g. “Garage” or “Shelf A”.')}`;
}

const tagChips = list => list?.length
  ? `<div class="chips">${list.map(t => `<a class="chip tag" href="#/?tag=${encodeURIComponent(t)}">#${esc(t)}</a>`).join('')}</div>`
  : '';
const materialChips = list => list.length
  ? `<div class="chips">${list.map(m => `<a class="chip" href="#/?material=${encodeURIComponent(m)}">${esc(m)}</a>`).join('')}</div>`
  : '';

async function itemView(id) {
  const { item, path, children, photos } = await api('GET', `/api/items/${id}`);
  view.innerHTML = `
    ${crumbs(path)}
    <div class="detail">
      <div>
        <div id="capture-panel"></div>
        <div id="photos"></div>
        <h2>Sticker</h2>
        <img class="sticker-preview" src="/api/items/${id}/sticker.png?v=${encodeURIComponent(item.updatedAt)}" alt="Sticker preview">
      </div>
      <div>
        <div class="card">
          <div class="code">${esc(item.code)}${item.printedAt || item.codes.length ? '' : ' · not printed'}${item.typeCount > 1
            ? ` · <a href="#/?type=${item.typeId}" title="Items linked as the same type (duplicates)">type: ${item.typeCount} items</a>` : ''}</div>
          ${item.missingAt ? `<div class="missing-banner">
            <span>${item.seenIn ? `⚠ Not where recorded: seen in <a href="#/item/${item.seenIn}">${esc(item.seenInName ?? '?')}</a>` : '⚠ Missing'}
              since ${new Date(item.missingAt).toLocaleDateString()}</span>
            <span class="actions" style="margin:0">
              ${item.seenIn ? `<button type="button" class="btn" id="move-to-seen">Move into ${esc(item.seenInName ?? '?')}</button>` : ''}
              <button type="button" class="btn" id="found-again">✓ Found it</button></span></div>` : ''}
          <div id="title"><h1>${esc(item.name)}</h1></div>
          ${item.description ? `<p class="desc">${esc(item.description)}</p>` : ''}
          ${tagChips(item.tags)}
          ${materialChips(item.materials)}
          ${item.codes.length ? `<div class="chips">${item.codes.map(c => `<span class="chip code-chip" title="Product code (EAN)">▥ ${esc(c)}</span>`).join('')}</div>` : ''}
          <div id="amount"></div>
          <div id="occupancy"></div>
        </div>
        <div class="actions">
          <button class="btn primary" id="print">🖨 Print sticker</button>
          <button class="btn" id="rename">✎ Rename</button>
          <button class="btn" id="capture">📸 Capture photo</button>
          <label class="btn">📷 Add photo<input type="file" accept="image/*" multiple hidden id="photo-upload"></label>
          <a class="btn" href="#/edit/${id}">✎ Edit</a>
          <button class="btn" id="duplicate">⧉ Duplicate</button>
          ${item.codes.length ? '' : '<button class="btn" id="duplicate-noprint">⧉ Duplicate without print</button>'}
          ${item.typeCount > 1 ? `<button class="btn" id="unlink" title="This item stops sharing its name with the others">⛓ Unlink from type</button>` : ''}
          <a class="btn" href="#/new?parent=${id}">+ Add inside</a>
          <button class="btn" id="mark-missing" ${item.missingAt ? 'hidden' : ''}>⚠ Mark missing</button>
          ${item.childCount ? `<a class="btn" href="#/check/${id}" title="Stocktaking: scan everything inside and see what is missing">📋 Inventura</a>` : ''}
          <a class="btn" href="#/scan?into=${id}">⇣ Scan items into</a>
          ${children.length ? `<a class="btn" href="#/scan?empty=${id}">⤓ Empty into (scan target)</a>` : ''}
          <a class="btn" href="#/scan?move=${id}">⇡ Move (scan target)</a>
          <button class="btn" id="move-out" ${item.parentId ? '' : 'disabled'}>↑ Move to top level</button>
        </div>
        <div class="toolbar">
          <h2 style="margin:8px 0">Inside (${children.length})</h2>
          ${children.length ? `<button class="btn" id="print-children">🖨 Print all inside</button>` : ''}
        </div>
        ${itemList(children, 'Empty.')}
        <div class="actions" style="margin-top:28px">
          <button class="btn danger" id="delete">Delete item</button>
        </div>
      </div>
    </div>`;

  const renderPhotos = () => {
    document.getElementById('photos').innerHTML = photos.length
      ? `<div class="photos main">${photos.map(p => `<img src="/api/photos/${p}" alt="" data-full="/api/photos/${p}">`).join('')}</div>`
      : `<div class="empty">No photo</div>`;
    view.querySelectorAll('[data-full]').forEach(img => img.onclick = () => lightbox(img.dataset.full));
  };
  renderPhotos();
  document.getElementById('capture').onclick = run(() =>
    openCapture(document.getElementById('capture-panel'), async blob => {
      photos.push((await api('POST', `/api/items/${id}/photos`, blob)).id);
      renderPhotos();
      toast('Photo saved');
    }));
  document.getElementById('photo-upload').onchange = run(async e => {
    for (const f of e.target.files) {
      photos.push((await api('POST', `/api/items/${id}/photos`, await shrinkImage(f))).id);
      renderPhotos();
    }
    e.target.value = '';
    toast('Photo saved');
  });
  const renderAmount = it => {
    const box = document.getElementById('amount');
    if (!hasAmount(it)) { box.innerHTML = ''; return; }
    const q = it.quantity ?? 0, max = it.maxQuantity;
    const pct = max > 0 ? Math.min(100, q / max * 100) : null;
    box.innerHTML = `
      <div class="amount">
        <button class="btn" data-delta="-1" aria-label="Decrease">−</button>
        <div class="amount-value ${q <= 0 ? 'amount-empty' : ''}">${amountText(it)}</div>
        <button class="btn" data-delta="1" aria-label="Increase">+</button>
      </div>
      ${pct != null ? `<div class="amount-bar"><span style="width:${pct}%"></span></div>` : ''}
      ${it.unitPrice != null ? `<div class="hint">${num(it.unitPrice)} CZK / piece · in stock ${num(Math.round(q * it.unitPrice * 100) / 100)} CZK</div>` : ''}`;
    box.querySelectorAll('[data-delta]').forEach(b => b.onclick = run(async () => {
      renderAmount(await api('POST', `/api/items/${id}/quantity`, { delta: Number(b.dataset.delta) }));
    }));
  };
  renderAmount(item);
  // what the contents should take up, from their relative sizes and this box's learned capacity
  const contentsPct = it => it.capacity > 0 && children.length
    ? children.reduce((sum, ch) => sum + (ch.relSize ?? ch.relLearned ?? 1), 0) / it.capacity * 100 : null;
  const renderOccupancy = it => {
    const box = document.getElementById('occupancy');
    const occ = it.occupancy;
    box.innerHTML = `
      <div class="occupancy">
        <span class="field-label">Occupancy</span>
        <button class="btn" data-occ="-10" aria-label="10 % less">−10</button>
        <label class="occ-value ${occ > 100 ? 'amount-empty' : ''}"><input id="occ-set" type="number" min="0" step="any" inputmode="decimal" enterkeyhint="done" value="${occ != null ? Math.round(occ * 10) / 10 : ''}" placeholder="—" aria-label="Occupancy in %"> %</label>
        <button class="btn" data-occ="10" aria-label="10 % more">+10</button>
      </div>
      ${occ != null ? `<div class="amount-bar ${occ > 100 ? 'over' : ''}"><span style="width:${Math.min(100, occ)}%"></span></div>` : ''}
      ${it.size != null ? `<div class="hint">Size: ${it.sizeManual ? '' : '≈ '}${pctText(it.size)} of a box${it.sizeManual ? '' : ' (estimated)'}</div>` : ''}
      ${it.relSize != null ? `<div class="hint">Relative size: ${num(it.relSize)} (typed)</div>`
        : it.relLearned != null ? `<div class="hint">Relative size ≈ ${num(Math.round(it.relLearned * 100) / 100)} (learned from ${plural(it.observations, 'snapshot')})</div>` : ''}
      ${it.capacity != null ? `<div class="hint">Capacity ≈ ${num(Math.round(it.capacity * 10) / 10)} relative units (learned)${contentsPct(it) != null ? ` · contents suggest ≈ ${pctText(contentsPct(it))}` : ''}</div>` : ''}`;
    const save = async v => renderOccupancy(await api('PUT', `/api/items/${id}/occupancy`, { occupancy: v }));
    box.querySelectorAll('[data-occ]').forEach(b => b.onclick = run(() => save(Math.max(0, (occ ?? 0) + Number(b.dataset.occ)))));
    const input = box.querySelector('#occ-set');
    input.onchange = run(() => save(input.value.trim() === '' ? null : Math.max(0, Number(input.value))));
    input.onkeydown = e => { if (e.key === 'Enter') input.blur(); };
  };
  renderOccupancy(item);
  document.getElementById('print').onclick = runOnce(async () => { await printItems([id]); itemView(id); });
  const q1 = sel => view.querySelector(sel);
  setHotkeys([
    [q1('#print'), 'p'], [q1('#rename'), 'r'], [q1('#capture'), 'c'],
    [document.getElementById('photo-upload')?.parentElement, 'f'],
    [q1(`a[href="#/edit/${id}"]`), 'e'], [q1('#duplicate'), 'd'], [q1('#duplicate-noprint'), 'shift+d'],
    [q1('a[href^="#/new?parent="]'), 'a'], [q1('#mark-missing'), 'm'],
    [q1('a[href^="#/scan?into="]'), 'i'], [q1('a[href^="#/scan?move="]'), 'v'],
    [q1('a[href^="#/scan?empty="]'), 'o'], [q1('#move-out'), 't'],
  ]);
  // Rename in place; saving reprints the sticker so the label matches
  document.getElementById('rename').onclick = () => {
    const reprint = usesSticker(item);
    document.getElementById('title').innerHTML = `
      <form class="rename" id="rename-form">
        <input name="name" value="${esc(item.name)}" required autocomplete="off" enterkeyhint="done">
        ${item.typeCount > 1 ? `<label class="check" style="margin-top:8px"><input type="checkbox" name="all" checked> Rename all ${item.typeCount} items of this type</label>` : ''}
        <div class="actions" style="margin:8px 0 0">
          <button class="btn primary">${reprint ? '💾 Save & reprint' : '💾 Save'}</button>
          ${reprint ? '<button type="submit" class="btn" name="noprint" value="1">💾 Save without print</button>' : ''}
          <button type="button" class="btn" id="rename-cancel">Cancel</button>
        </div>
      </form>`;
    const f = document.getElementById('rename-form');
    f.name.focus();
    f.name.select();
    document.getElementById('rename-cancel').onclick = () => itemView(id);
    f.onsubmit = runOnce(async e => {
      e.preventDefault();
      const name = f.name.value.trim();
      if (!name || name === item.name) { itemView(id); return; }
      const print = e.submitter?.name !== 'noprint';
      await renameItem(id, name, !!f.all?.checked, print, item.typeCount);
      itemView(id);
    });
  };

  document.getElementById('duplicate').onclick = runOnce(() => duplicateItem(id));
  const setMissing = async missing => { await api('POST', '/api/items/missing', { ids: [id], missing }); itemView(id); };
  const foundAgain = document.getElementById('found-again');
  if (foundAgain) foundAgain.onclick = run(() => setMissing(false));
  const moveToSeen = document.getElementById('move-to-seen');
  if (moveToSeen) moveToSeen.onclick = run(async () => {
    await api('PUT', `/api/items/${id}/parent`, { parentId: item.seenIn });   // moving clears the mark
    toast(`Moved into ${item.seenInName}`);
    itemView(id);
  });
  document.getElementById('mark-missing').onclick = run(async () => {
    if (await confirmBox(`Mark <b>${esc(item.name)}</b> as missing?`, { ok: 'Mark missing', danger: true })) await setMissing(true);
  });
  const dupNoPrint = document.getElementById('duplicate-noprint');
  if (dupNoPrint) dupNoPrint.onclick = runOnce(() => duplicateItem(id, { print: false }));
  const unlink = document.getElementById('unlink');
  if (unlink) unlink.onclick = run(async () => {
    await api('POST', `/api/items/${id}/unlink`);
    toast('Unlinked from type');
    itemView(id);
  });
  const pc = document.getElementById('print-children');
  if (pc) pc.onclick = runOnce(() => printItems(children.map(c => c.id)));
  document.getElementById('move-out').onclick = run(async () => {
    if (children.length && !await confirmBox(
      `Move <b>${esc(item.name)}</b> with ${plural(children.length, 'item')} inside to the top level?`, { ok: 'Move' })) return;
    await api('PUT', `/api/items/${id}/parent`, { parentId: null });
    toast('Moved to top level');
    itemView(id);
  });
  document.getElementById('delete').onclick = run(async () => {
    if (!await confirmBox(`Delete <b>${esc(item.name)}</b> (${esc(item.code)})?<br>Its photos are deleted too. This can't be undone.`,
      { ok: 'Delete', danger: true })) return;
    await api('DELETE', `/api/items/${id}`);
    toast('Deleted');
    location.hash = item.parentId ? `#/item/${item.parentId}` : '#/';
  });
}

async function editView(id, params) {
  const isNew = id == null;
  let item = {
    name: '', description: '', parentId: params.get('parent') ? Number(params.get('parent')) : null,
    materials: [], tags: [], codes: params.get('code') ? [params.get('code')] : [],
  };
  let photos = [];
  if (!isNew) {
    const d = await api('GET', `/api/items/${id}`);
    item = d.item; photos = d.photos;
  }
  let parentId = item.parentId;
  const pending = [];   // photos picked before a new item is saved

  const parentLabel = async () => {
    if (!parentId) return 'Top level (no parent)';
    const p = await api('GET', `/api/items/${parentId}`);
    return `${p.item.code} · ${p.item.name}`;
  };

  view.innerHTML = `
    ${crumbs([], isNew ? 'New item' : `Edit ${item.name}`)}
    <h1>${isNew ? 'New item' : 'Edit item'}</h1>
    <form class="form" id="edit-form">
      <label>Name <input name="name" required value="${esc(item.name)}" autocomplete="off"></label>
      ${isNew ? '<div id="similar"></div>' : ''}
      <label>Description <textarea name="description">${esc(item.description)}</textarea></label>
      <div class="field-row">
        <label>Amount <input name="quantity" type="number" min="0" step="any" inputmode="decimal" value="${item.quantity ?? ''}" placeholder="—"></label>
        <label>Max amount <input name="maxQuantity" type="number" min="0" step="any" inputmode="decimal" value="${item.maxQuantity ?? ''}" placeholder="—"></label>
      </div>
      <div class="field-row">
        <label>Price per piece (CZK) <input name="unitPrice" type="number" min="0" step="any" inputmode="decimal" value="${item.unitPrice ?? ''}" placeholder="—" title="Purchase price of one piece"></label>
      </div>
      <div class="field-row">
        <label>Occupancy % <input name="occupancy" type="number" min="0" step="any" inputmode="decimal" value="${item.occupancy ?? ''}" placeholder="—" title="How full this box is; over 100 = overfilled"></label>
        <label>Relative size <input name="relSize" type="number" min="0" step="any" inputmode="decimal" value="${item.relSize ?? ''}" placeholder="1" title="Compared to other items: 1 = normal, 2 = twice as big, 0.5 = half"></label>
      </div>
      <div class="field-row">
        <label>Size % of a box <input name="size" type="number" min="0" step="any" inputmode="decimal" value="${item.sizeManual ? item.size : ''}" placeholder="${item.size != null && !item.sizeManual ? '≈ ' + num(Math.round(item.size * 10) / 10) : '—'}" title="Empty = estimated from the box occupancy"></label>
      </div>
      <div class="field"><span class="field-label">Tags</span>
        <div class="chip-input" id="tags"><input list="tag-list" placeholder="Add tag…" enterkeyhint="done" autocomplete="off"></div>
        <datalist id="tag-list"></datalist>
      </div>
      <div class="field"><span class="field-label">Materials</span>
        <div class="chip-input" id="materials"><input list="material-list" placeholder="Add material…" enterkeyhint="done" autocomplete="off"></div>
        <datalist id="material-list"></datalist>
        <span class="hint">Enter or comma adds it, e.g. gasoline, hydrocarbon.</span>
      </div>
      <div class="field"><span class="field-label">Product codes (EAN)</span>
        <div class="code-row">
          <div class="chip-input" id="codes"><input data-wedge="type" placeholder="Add code…" inputmode="numeric" enterkeyhint="done" autocomplete="off"></div>
          <button type="button" class="btn" id="scan-code">📷 Scan</button>
          <button type="button" class="btn" id="ean-lookup" title="Find name and pictures on the web (DuckDuckGo)">🔎 Look up</button>
        </div>
        <div id="ean-results"></div>
        <span class="hint">Scanning this code finds the item too. Items with a code don't need a printed sticker.
          With a keyboard scanner or the phone, just scan: a product code lands here, a location sticker sets “Inside”.</span>
      </div>
      <div class="field"><span class="field-label">Inside</span>
        <div class="parent-row">
          <span class="current" id="parent-label">…</span>
          <button type="button" class="btn" id="parent-scan" title="Scan the location's sticker">📷</button>
          <button type="button" class="btn" id="parent-clear">Top level</button>
        </div>
        <input type="search" id="parent-search" class="parent-search" placeholder="Find location…" autocomplete="off">
        <div id="parent-picks"></div>
      </div>
      <div class="field"><span class="field-label">Photos</span>
        <div class="photo-edit" id="photo-edit"></div>
        <div id="capture-panel"></div>
        <div class="actions" style="margin:4px 0 0">
          <button type="button" class="btn" id="capture" style="font-weight:400">📸 Capture</button>
          <label class="btn" style="font-weight:400">📷 Take photo<input type="file" accept="image/*" capture="environment" hidden id="photo-camera"></label>
          <label class="btn" style="font-weight:400">🖼 Choose files<input type="file" accept="image/*" multiple hidden id="photo-files"></label>
        </div>
      </div>
      ${isNew ? `<label class="check"><input type="checkbox" name="print" ${item.codes.length || lastPrintChoice() === false ? '' : 'checked'}> Print sticker after saving</label>`
        : `<div id="reprint-row" class="field" hidden>
            <label class="check"><input type="checkbox" name="reprint" ${usesSticker(item) ? 'checked' : ''}> Reprint sticker (name changed)</label>
            ${item.typeCount > 1 ? `<label class="check"><input type="checkbox" name="renameAll" checked> Rename all ${item.typeCount} items of this type</label>` : ''}
          </div>`}
      <div class="actions">
        <button class="btn primary" type="submit">Save</button>
        <a class="btn" href="${isNew ? (parentId ? `#/item/${parentId}` : '#/') : `#/item/${id}`}">Cancel</a>
      </div>
    </form>`;

  const materials = chipEditor(document.getElementById('materials'), item.materials || [], { ignoreCase: true });
  const tags = chipEditor(document.getElementById('tags'), item.tags || [], { ignoreCase: true });
  api('GET', '/api/tags').then(list => {
    document.getElementById('tag-list').innerHTML = list.map(t => `<option value="${esc(t.name)}">`).join('');
  }).catch(() => { });
  api('GET', '/api/materials').then(list => {
    document.getElementById('material-list').innerHTML = list.map(m => `<option value="${esc(m.name)}">`).join('');
  }).catch(() => { });

  // codes: adding one unticks "print sticker" (unless the user already chose)
  const printBox = view.querySelector('input[name=print]');
  if (printBox) printBox.addEventListener('change', () => printBox.dataset.touched = '1');
  const codes = chipEditor(document.getElementById('codes'), item.codes || [], {
    onChange: list => { if (printBox && !printBox.dataset.touched) printBox.checked = list.length === 0; },
  });
  document.getElementById('scan-code').onclick = run(() => scanOnce(code => codes.add(code)));
  // keyboard scanner / phone while this form is open: our sticker picks the location, anything else is a product code
  formScan = run(async code => {
    if (ownSticker(code)) {
      const p = await api('GET', `/api/lookup?code=${encodeURIComponent(code)}`);
      if (p.id === id) throw new Error('An item cannot be inside itself.');
      setParent(p.id);
      toast(`Inside ${p.name}`);
    } else {
      codes.add(code);
      toast(`Code ${code} added`);
    }
  });
  scanCleanup.push(() => formScan = null);

  // "Inside" picker: recent / most used locations, search, or scan a sticker
  const picks = document.getElementById('parent-picks');
  let suggest = { recent: [], frequent: [] }, found = null;
  const pickRow = (label, list) => {
    list = list.filter(p => p.id !== id);   // an item can't be inside itself
    return list.length ? `<div class="pick-row"><span class="pick-label">${label}</span>${list.map(p =>
      `<button type="button" class="chip pick ${p.id === parentId ? 'selected' : ''}" data-pick="${p.id}" title="${esc(p.code)}">${esc(p.name)}</button>`).join('')}</div>` : '';
  };
  const renderPicks = () => {
    picks.innerHTML = found
      ? (pickRow('Found', found) || '<div class="hint" style="margin-top:6px">No location found.</div>')
      : pickRow('Recent', suggest.recent) + pickRow('Most used', suggest.frequent);
    picks.querySelectorAll('[data-pick]').forEach(b => b.onclick = () => setParent(Number(b.dataset.pick)));
  };
  const renderParent = async () => document.getElementById('parent-label').textContent = await parentLabel();
  const setParent = pid => { parentId = pid; renderParent(); renderPicks(); };
  renderParent();
  api('GET', '/api/parents/suggest').then(r => { suggest = r; renderPicks(); }).catch(() => { });
  document.getElementById('parent-clear').onclick = () => setParent(null);
  let searchTimer;
  const search = document.getElementById('parent-search');
  search.addEventListener('keydown', e => { if (e.key === 'Enter') e.preventDefault(); });
  search.addEventListener('input', () => {
    clearTimeout(searchTimer);
    searchTimer = setTimeout(run(async () => {
      const q = search.value.trim();
      found = q ? (await api('GET', `/api/items?q=${encodeURIComponent(q)}`)).slice(0, 12) : null;
      renderPicks();
    }), 200);
  });
  document.getElementById('parent-scan').onclick = run(() => scanOnce(run(async code => {
    const p = await api('GET', `/api/lookup?code=${encodeURIComponent(code)}`);
    if (p.id === id) throw new Error('An item cannot be inside itself.');
    setParent(p.id);
    toast(`Inside ${p.name}`);
  })));

  const renderPhotos = () => {
    document.getElementById('photo-edit').innerHTML =
      photos.map(p => `<div><img src="/api/photos/${p}" alt=""><button type="button" data-del="${p}" title="Remove">×</button></div>`).join('') +
      pending.map((b, i) => `<div><img src="${URL.createObjectURL(b)}" alt=""><button type="button" data-pend="${i}" title="Remove">×</button></div>`).join('');
    view.querySelectorAll('[data-del]').forEach(b => b.onclick = run(async () => {
      if (!await confirmBox('Delete this photo?', { ok: 'Delete', danger: true })) return;
      await api('DELETE', `/api/photos/${b.dataset.del}`);
      photos = photos.filter(p => p != b.dataset.del);
      renderPhotos();
    }));
    view.querySelectorAll('[data-pend]').forEach(b => b.onclick = () => { pending.splice(+b.dataset.pend, 1); renderPhotos(); });
  };
  renderPhotos();

  const addFiles = run(async e => {
    for (const f of e.target.files) {
      const blob = await shrinkImage(f);
      if (isNew) pending.push(blob);
      else photos.push((await api('POST', `/api/items/${id}/photos`, blob)).id);
      renderPhotos();
    }
    e.target.value = '';
  });
  document.getElementById('capture').onclick = run(() =>
    openCapture(document.getElementById('capture-panel'), async blob => {
      if (isNew) pending.push(blob);
      else photos.push((await api('POST', `/api/items/${id}/photos`, blob)).id);
      renderPhotos();
    }));
  document.getElementById('photo-camera').onchange = addFiles;

  // EAN -> name and picture suggestions from the web
  const addBlob = async blob => {
    if (isNew) pending.push(blob);
    else photos.push((await api('POST', `/api/items/${id}/photos`, blob)).id);
    renderPhotos();
  };
  const eanBox = document.getElementById('ean-results');
  const lookup = run(async () => {
    const code = codes.values()[0];
    if (!code) { toast('Add or scan a code first', true); return; }
    eanBox.innerHTML = `<div class="ean card"><span class="hint">Searching for ${esc(code)}…</span></div>`;
    let r;
    try { r = await api('GET', `/api/ean/lookup?code=${encodeURIComponent(code)}`); }
    catch (e) { eanBox.innerHTML = `<div class="ean card"><span class="hint">${esc(e.message)}</span></div>`; return; }
    if (!r.names.length && !r.images.length) {
      eanBox.innerHTML = `<div class="ean card"><span class="hint">Nothing found for ${esc(code)}.</span></div>`;
      return;
    }
    eanBox.innerHTML = `
      <div class="ean card">
        ${r.names.length ? `<div class="pick-row"><span class="pick-label">Name</span>${r.names.map((n, i) =>
          `<button type="button" class="chip pick" data-name="${i}">${esc(n)}</button>`).join('')}</div>` : ''}
        ${r.images.length ? `<div class="pick-label" style="margin-top:10px">Pictures (tap to add)</div>
          <div class="ean-images">${r.images.map((u, i) =>
            `<button type="button" data-img="${i}"><img src="/api/ean/image?url=${encodeURIComponent(u)}" alt="" loading="lazy"
              onerror="this.parentElement.remove()"></button>`).join('')}</div>` : ''}
        <div class="actions" style="margin:10px 0 0"><button type="button" class="btn" id="ean-close">Close</button></div>
      </div>`;
    eanBox.querySelectorAll('[data-name]').forEach(b => b.onclick = () => {
      const name = view.querySelector('input[name=name]');
      name.value = r.names[+b.dataset.name];
      name.dispatchEvent(new Event('input'));
      eanBox.querySelectorAll('[data-name]').forEach(x => x.classList.toggle('selected', x === b));
    });
    eanBox.querySelectorAll('[data-img]').forEach(b => b.onclick = run(async () => {
      if (b.disabled) return;
      b.disabled = true;
      const res = await fetch(b.querySelector('img').src);
      if (!res.ok) throw new Error('Could not download that picture.');
      await addBlob(await res.blob());
      b.classList.add('added');
      toast('Picture added');
    }));
    document.getElementById('ean-close').onclick = () => eanBox.innerHTML = '';
  });
  document.getElementById('ean-lookup').onclick = lookup;
  if (isNew && params.get('code')) lookup();   // new item from a scanned EAN: search right away
  document.getElementById('photo-files').onchange = addFiles;

  document.getElementById('edit-form').onsubmit = runOnce(async e => {
    e.preventDefault();
    const f = e.target;
    const optNum = v => v.trim() === '' ? null : Number(v);
    const body = {
      name: f.name.value, description: f.description.value, parentId,
      quantity: optNum(f.quantity.value), maxQuantity: optNum(f.maxQuantity.value), unitPrice: optNum(f.unitPrice.value),
      occupancy: optNum(f.occupancy.value), size: optNum(f.size.value), relSize: Number(f.relSize.value) > 0 ? Number(f.relSize.value) : null,
    };
    body.materials = materials.values();   // includes text still typed in the field
    body.codes = codes.values();
    body.tags = tags.values();
    const renamed = !isNew && body.name.trim() !== item.name;
    if (renamed) body.name = item.name;   // the name goes through rename below (one item or the whole type)
    const saved = isNew ? await api('POST', '/api/items', body) : await api('PUT', `/api/items/${id}`, body);
    for (const b of pending) await api('POST', `/api/items/${saved.id}/photos`, b);
    // remember the choice for the next new item (items with an EAN skip the sticker, don't let them flip it)
    if (isNew && !body.codes.length) try { localStorage.setItem('printNew', f.print.checked ? '1' : '0'); } catch { }
    // the item exists now: a failed print must not leave the form open (saving again would create a duplicate)
    if (isNew && f.print.checked) try { await printItems([saved.id]); } catch (err) { toast(`Saved, but printing failed: ${err.message}`, true); }
    else if (renamed) await renameItem(saved.id, f.name.value.trim(), !!f.renameAll?.checked, f.reprint.checked, item.typeCount);
    else toast('Saved');
    refreshBadge();
    location.hash = `#/item/${saved.id}`;
  });
  if (isNew) {
    const nameInput = view.querySelector('input[name=name]');
    nameInput.focus();
    // similar existing items while typing, to avoid creating the same thing twice
    const box = document.getElementById('similar');
    let timer, lastQuery = '';
    const showSimilar = run(async () => {
      const q = nameInput.value.trim();
      if (q === lastQuery) return;
      lastQuery = q;
      if (q.length < 2) { box.innerHTML = ''; return; }
      const list = await api('GET', `/api/items/similar?name=${encodeURIComponent(q)}`);
      if (nameInput.value.trim() !== q) return;   // typed on meanwhile
      box.innerHTML = list.length ? `
        <div class="similar card">
          <div class="pick-label">Similar items already stored</div>
          <ul class="list">${list.map(({ item: it, path }) => `
            <li><div class="similar-row">
              ${thumb(it)}
              <span class="info">
                <div class="name">${esc(it.name)}</div>
                <div class="meta"><span class="code">${esc(it.code)}</span>${path.length ? ' · ' + path.map(p => esc(p.name)).join(' / ') : ''}${amountMeta(it)}</div>
              </span>
              <a class="btn" href="#/item/${it.id}">Open</a>
              <button type="button" class="btn" data-copy="${it.id}" title="Fill this form with its description, amount, size, tags and materials">Copy</button>
              <button type="button" class="btn" data-dup="${it.id}" title="Create a copy with a new ID">⧉</button>
            </div></li>`).join('')}</ul>
        </div>` : '';
      box.querySelectorAll('[data-dup]').forEach(b => b.onclick = runOnce(() => duplicateItem(Number(b.dataset.dup))));
      box.querySelectorAll('[data-copy]').forEach(b => b.onclick = run(async () => {
        const { item: src } = await api('GET', `/api/items/${b.dataset.copy}`);
        const f = document.getElementById('edit-form');
        f.description.value = src.description || f.description.value;
        if (src.quantity != null) f.quantity.value = src.quantity;
        if (src.maxQuantity != null) f.maxQuantity.value = src.maxQuantity;
        if (src.unitPrice != null) f.unitPrice.value = src.unitPrice;
        if (src.size != null) f.size.value = Math.round(src.size * 100) / 100;
        if (src.relSize != null) f.relSize.value = src.relSize;
        if (src.tags.length) tags.add(src.tags.join(','));
        if (src.materials.length) materials.add(src.materials.join(','));
        toast(`Copied properties of ${src.name}`);
      }));
    });
    nameInput.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(showSimilar, 250); });
  } else {
    const nameInput = view.querySelector('input[name=name]');
    const row = document.getElementById('reprint-row');
    nameInput.addEventListener('input', () => row.hidden = nameInput.value.trim() === item.name);
  }
}

async function missingView() {
  const items = await api('GET', '/api/items/missing');
  view.innerHTML = `<h1>Missing &amp; misplaced</h1>${itemList(items, 'Nothing is missing.')}`;
}

async function unprintedView() {
  const items = await api('GET', '/api/items/unprinted');
  view.innerHTML = `
    <div class="toolbar">
      <h1>Stickers to print (${items.length})</h1>
      ${items.length ? `<button class="btn primary" id="print-all">🖨 Print all</button>` : ''}
    </div>
    ${itemList(items, 'All stickers are printed.')}`;
  const b = document.getElementById('print-all');
  if (b) b.onclick = runOnce(async () => { await printItems(items.map(i => i.id)); unprintedView(); });
}

async function settingsView() {
  const [s, server] = await Promise.all([api('GET', '/api/settings'), api('GET', '/api/server')]);
  view.innerHTML = `
    <h1>Settings</h1>
    <form class="form" id="settings-form">
      <label>Printer (Windows printer name) <input name="printer" value="${esc(s.printer)}"></label>

      <label>Sticker type
        <select name="stickerMode">
          <option value="classic" ${s.stickerMode !== 'label' ? 'selected' : ''}>Classic (continuous roll, cut after each)</option>
          <option value="label" ${s.stickerMode === 'label' ? 'selected' : ''}>Label roll / tear stickers (experimental)</option>
        </select>
      </label>

      <div id="label-settings" class="form" ${s.stickerMode === 'label' ? '' : 'hidden'}>
      <h2>Label roll</h2>
      <label>Label width (mm) <input name="labelWidthMm" type="number" step="0.1" min="1" value="${s.labelWidthMm}"></label>
      <label>Label height (mm) <input name="labelHeightMm" type="number" step="0.1" min="1" value="${s.labelHeightMm}"></label>
      <label>Side margin (mm) <input name="labelSideMm" type="number" step="0.1" min="0" value="${s.labelSideMm}">
        <span class="hint">Inset from the label's left and right edge.</span>
      </label>
      <label>Gap between labels (mm) <input name="labelGapMm" type="number" step="0.1" min="0" value="${s.labelGapMm}">
        <span class="hint">Reproduced in the print so consecutive labels stay aligned without a gap sensor.</span>
      </label>
      <label>Printer resolution (dpi) <input name="dpi" type="number" step="1" min="50" max="600" value="${Math.round(s.dotsPerMm * 25.4)}">
        <span class="hint">203 for the Sewoo. Labels are sized from this.</span>
      </label>
      <label>Label left offset (mm) <input name="labelLeftMm" type="number" step="0.5" value="${s.labelLeftMm}">
        <span class="hint">How far the label's left edge sits from dot 0 of the head. A 45 mm label centred in the 72 mm printable area is 13.5.</span>
      </label>
      <label>Label top offset (mm) <input name="labelTopMm" type="number" step="0.5" value="${s.labelTopMm}">
        <span class="hint">From the calibration ruler: positive if the label's top edge sits below the head (feeds that much first); negative if it sits above the head (content moves into the visible part).</span>
      </label>

      </div>

      <h2>Cutting</h2>
      <label>Cut mode
        <select name="cutMode">
          <option value="each" ${s.cutMode === 'each' ? 'selected' : ''}>Cut every label</option>
          <option value="end" ${s.cutMode === 'end' ? 'selected' : ''}>Cut once at the end</option>
          <option value="none" ${s.cutMode === 'none' ? 'selected' : ''}>No cut (tear at the blade)</option>
        </select>
        <span class="hint">“No cut” never sends a cut: stickers come out with a 3 mm space and the last one is fed to the tear bar.</span>
      </label>
      <label>Head-to-blade distance (mm)
        <input name="cutterOffsetMm" type="number" step="0.5" min="0" value="${s.cutterOffsetMm ?? ''}">
        <span class="hint">Classic: empty = each sticker fed and cut separately. Label roll: needed for “Cut every label”; with “No cut” the last label is fed this far to the tear bar. Print the calibration ruler and enter the mm number where the cut lands.</span>
      </label>

      <h2>Item codes</h2>
      <label>ID prefix <input name="idPrefix" value="${esc(s.idPrefix)}"></label>
      <label>ID digits <input name="idDigits" type="number" min="1" max="12" value="${s.idDigits}"></label>

      <div class="actions">
        <button class="btn primary" type="submit">Save</button>
        <button class="btn" type="button" id="calibrate">Print calibration ruler</button>
        <button class="btn" type="button" id="test-print">Test sticker</button>
      </div>
      <label>Feed / reverse amount (mm) <input name="feedMm" type="number" step="1" min="1" max="200" value="10">
        <span class="hint">Use Feed to bring a label's top edge to the print head; use Reverse only if the printer supports it.</span>
      </label>
      <div class="actions">
        <button class="btn" type="button" id="feed">Feed</button>
        <button class="btn" type="button" id="cut">Cut</button>
        <button class="btn" type="button" id="reverse">Reverse (test)</button>
      </div>
    </form>
    <h2>Install on a phone</h2>
    <div class="card install">
      ${server.addresses.length ? `<img class="qr" src="/api/qr.png?text=${encodeURIComponent(server.httpAddresses[0] + 'ca.crt')}" alt="QR code">` : ''}
      <ol>
        <li><b>Trust this server</b> (once per phone): scan the QR code, or open
          ${server.httpAddresses.map(a => `<a href="${a}ca.crt">${a}ca.crt</a>`).join(' / ') || '—'} and install the certificate.
          <div class="hint">Android: Settings → Security → Encryption &amp; credentials → Install a certificate → CA certificate.<br>
          iPhone: Settings → Profile downloaded → Install, then Settings → General → About → Certificate Trust Settings → turn on “storage-db local CA”.</div></li>
        <li><b>Open the app</b>: ${server.addresses.map(a => `<a href="${a}">${a}</a>`).join(' / ') || 'no network address found'}</li>
        <li><b>Add to home screen</b>: browser menu → “Install app” / “Add to Home screen” (iPhone: Share → Add to Home Screen).
          <div class="actions" style="margin:8px 0 0"><button class="btn primary" id="install" hidden>Install this app</button></div></li>
      </ol>
      <div class="hint">If the phone cannot connect, allow storage-db in Windows Firewall on the PC.</div>
    </div>`;
  const modeSelect = document.querySelector('[name=stickerMode]');
  modeSelect.onchange = () => { document.getElementById('label-settings').hidden = modeSelect.value !== 'label'; };
  const ib = document.getElementById('install');
  if (installPrompt) ib.hidden = false;
  ib.onclick = async () => { installPrompt?.prompt(); installPrompt = null; ib.hidden = true; };
  document.getElementById('settings-form').onsubmit = run(async e => {
    e.preventDefault();
    const f = e.target;
    await api('PUT', '/api/settings', {
      printer: f.printer.value,
      cutterOffsetMm: f.cutterOffsetMm.value === '' ? null : Number(f.cutterOffsetMm.value),
      idPrefix: f.idPrefix.value,
      idDigits: Number(f.idDigits.value),
      labelWidthMm: Number(f.labelWidthMm.value),
      labelHeightMm: Number(f.labelHeightMm.value),
      labelSideMm: Number(f.labelSideMm.value),
      labelGapMm: Number(f.labelGapMm.value),
      dotsPerMm: Number(f.dpi.value) / 25.4,
      labelLeftMm: Number(f.labelLeftMm.value),
      labelTopMm: Number(f.labelTopMm.value),
      cutMode: f.cutMode.value,
      stickerMode: f.stickerMode.value,
    });
    toast('Settings saved');
  });
  document.getElementById('calibrate').onclick = run(async () => {
    await api('POST', '/api/print/calibrate');
    toast('Ruler printed');
  });
  document.getElementById('test-print').onclick = run(async () => {
    await api('POST', '/api/print/test');
    toast('Test sticker printed');
  });
  document.getElementById('feed').onclick = run(async () => {
    const mm = Number(document.querySelector('[name=feedMm]').value) || 10;
    await api('POST', '/api/print/feed', { mm });
    toast(`Fed ${mm} mm`);
  });
  document.getElementById('cut').onclick = run(async () => {
    await api('POST', '/api/print/cut');
    toast('Cut');
  });
  document.getElementById('reverse').onclick = run(async () => {
    const mm = Number(document.querySelector('[name=feedMm]').value) || 5;
    await api('POST', '/api/print/reverse', { mm });
    toast(`Reverse ${mm} mm sent`);
  });
}

// ---------- scanner ----------
// 🔦 button for the camera's flash, shown only when the browser can switch it (Android Chrome; iPhone mostly not)
async function addTorchButton(container, video) {
  let track = null;
  for (let i = 0; i < 15 && !track; i++) {   // the stream is attached a moment after the camera starts
    track = video.srcObject?.getVideoTracks?.()[0] ?? null;
    if (!track) await new Promise(r => setTimeout(r, 200));
  }
  let caps = {};
  try { caps = track?.getCapabilities?.() ?? {}; } catch { }
  if (!track || !caps.torch || !container.isConnected) return;
  let on = false;
  const b = document.createElement('button');
  b.type = 'button';
  b.className = 'btn torch';
  b.textContent = '🔦 Flash';
  b.onclick = run(async () => {
    await track.applyConstraints({ advanced: [{ torch: !on }] });
    on = !on;
    b.classList.toggle('on', on);
  });
  container.appendChild(b);
}

// Tell the server window about camera / decoder problems on phones (nothing else shows them)
function reportProblem(msg) {
  try {
    const body = JSON.stringify({ msg: String(msg), where: 'camera', page: location.href, ua: navigator.userAgent });
    navigator.sendBeacon?.('/api/client-log', new Blob([body], { type: 'application/json' }));
  } catch { }
}

const SCAN_FORMATS = ['data_matrix', 'qr_code', 'ean_13', 'ean_8', 'upc_a', 'upc_e', 'code_128'];

// Barcode decoder: the browser's own when it reads DataMatrix (Android Chrome), otherwise zxing-cpp compiled
// to WebAssembly (bundled, works offline; iPhone, PC). Much better at our small DataMatrix than the old JS decoder.
async function makeDetector() {
  if ('BarcodeDetector' in window) {
    try {
      const supported = await BarcodeDetector.getSupportedFormats();
      if (supported.includes('data_matrix'))
        return new BarcodeDetector({ formats: SCAN_FORMATS.filter(f => supported.includes(f)) });
    } catch { }
  }
  if (window.BarcodeDetectionAPI && window.WebAssembly) {
    if (!makeDetector.configured) {
      BarcodeDetectionAPI.setZXingModuleOverrides({
        locateFile: (path, prefix) => path.endsWith('.wasm') ? '/vendor/zxing_reader.wasm' : prefix + path,
      });
      makeDetector.configured = true;
    }
    return new BarcodeDetectionAPI.BarcodeDetector({ formats: SCAN_FORMATS });
  }
  return null;
}

async function startCamera(video, onCode) {
  if (!window.isSecureContext) throw new Error('Camera needs HTTPS. Open the https:// address from Settings.');
  const constraints = { video: { facingMode: 'environment', width: { ideal: 1920 }, height: { ideal: 1080 } } };

  const detector = await makeDetector();
  if (detector) {
    let stream;
    try { stream = await navigator.mediaDevices.getUserMedia(constraints); }
    catch (e) { reportProblem(`getUserMedia: ${e.name} ${e.message}`); throw e; }
    video.srcObject = stream;
    await video.play();
    // small codes need sharp focus
    try { await stream.getVideoTracks()[0].applyConstraints({ advanced: [{ focusMode: 'continuous' }] }); } catch { }
    let active = true, reported = false;
    (async function loop() {
      while (active) {
        try {
          if (video.readyState >= 2) {
            const codes = await detector.detect(video);
            if (codes.length && active) onCode(codes[0].rawValue);
          }
        } catch (e) {
          if (!reported) { reported = true; reportProblem(`detect: ${e.name} ${e.message}`); toast(`Scanner problem: ${e.message}`, true); }
          await new Promise(r => setTimeout(r, 1000));
        }
        await new Promise(r => setTimeout(r, 100));
      }
    })();
    return () => { active = false; stream.getTracks().forEach(t => t.stop()); };
  }

  // Last resort (no WebAssembly): the older JS decoder
  const hints = new Map([
    [ZXing.DecodeHintType.POSSIBLE_FORMATS, [ZXing.BarcodeFormat.DATA_MATRIX, ZXing.BarcodeFormat.QR_CODE,
      ZXing.BarcodeFormat.EAN_13, ZXing.BarcodeFormat.EAN_8, ZXing.BarcodeFormat.UPC_A, ZXing.BarcodeFormat.UPC_E,
      ZXing.BarcodeFormat.CODE_128]],
    [ZXing.DecodeHintType.TRY_HARDER, true],
  ]);
  const reader = new ZXing.BrowserMultiFormatReader(hints, 150);
  await reader.decodeFromConstraints(constraints, video, result => { if (result) onCode(result.getText()); });
  return () => reader.reset();
}

let idPrefix = 'SDB-';
const ownSticker = code => idPrefix && code.toUpperCase().startsWith(idPrefix.toUpperCase());

async function scanView(params) {
  api('GET', '/api/settings').then(s => idPrefix = s.idPrefix).catch(() => { });
  const moveId = params.get('move');
  const intoId = params.get('into');
  const emptyId = params.get('empty');
  let source = null;   // item being emptied / moved (for confirmations)
  let modeHtml = `<h1>Scan a sticker</h1><div class="hint" style="color:var(--muted)">Opens the item.</div>
    <div class="actions" style="justify-content:center;margin:10px 0 0"><a class="btn" href="#/remote">📟 Scanner for other devices</a></div>`;
  if (emptyId) {
    const d = source = await api('GET', `/api/items/${emptyId}`);
    modeHtml = `<h1>Empty “${esc(d.item.name)}”</h1><div style="color:var(--muted)">Scan where to put its ${d.children.length} item${d.children.length === 1 ? '' : 's'}.</div>`;
  } else if (moveId) {
    const d = source = await api('GET', `/api/items/${moveId}`);
    modeHtml = `<h1>Move “${esc(d.item.name)}”</h1><div style="color:var(--muted)">Scan the sticker of the place to put it in.</div>`;
  } else if (intoId) {
    const d = await api('GET', `/api/items/${intoId}`);
    modeHtml = `<h1>Into “${esc(d.item.name)}”</h1><div style="color:var(--muted)">Scan items one after another to put them inside.</div>`;
  }

  view.innerHTML = `
    <div class="scan-mode">${modeHtml}</div>
    <div class="scanner"><video playsinline muted></video><div class="frame"></div></div>
    <form class="manual" id="manual"><input name="code" data-wedge="type" placeholder="…or type ID / code" autocomplete="off"><button class="btn">Go</button></form>
    <div id="scan-result" class="scan-log"></div>
    ${intoId ? `<div class="scan-log"><ul class="list" id="scan-log"></ul><div class="actions"><a class="btn primary" href="#/item/${intoId}">Done</a></div></div>` : ''}`;

  const mode = moveId || intoId || emptyId;
  let busy = false;

  // What a scanned item does on this page (same for own camera and scans from other devices)
  const apply = async it => {
    if (emptyId) {
      const n = source?.children.length ?? 0;
      if (!await confirmBox(`Move all <b>${plural(n, 'item')}</b> from <b>${esc(source?.item.name ?? '')}</b> into <b>${esc(it.name)}</b>?`,
        { ok: 'Move all' })) return;
      const r = await api('POST', `/api/items/${emptyId}/empty-into`, { targetId: it.id });
      toast(`Moved ${r.moved} item${r.moved === 1 ? '' : 's'} into ${it.name}`);
      location.hash = `#/item/${it.id}`;
    } else if (moveId) {
      const n = source?.children.length ?? 0;
      if (n && !await confirmBox(`Move <b>${esc(source.item.name)}</b> with ${plural(n, 'item')} inside into <b>${esc(it.name)}</b>?`,
        { ok: 'Move' })) return;
      await api('PUT', `/api/items/${moveId}/parent`, { parentId: it.id });
      toast(`Moved into ${it.name}`);
      location.hash = `#/item/${moveId}`;
    } else if (intoId) {
      await api('PUT', `/api/items/${it.id}/parent`, { parentId: Number(intoId) });
      toast(`${it.name} → inside`);
      document.getElementById('scan-log').insertAdjacentHTML('afterbegin',
        `<li><a href="#/item/${it.id}">${thumb(it)}<span class="info"><div class="name">${esc(it.name)}</div><div class="meta">✓ moved in</div></span></a></li>`);
    } else {
      location.hash = `#/item/${it.id}`;
    }
  };

  let last = '', lastAt = 0;
  const handle = run(async (code, fromOther = false) => {
    code = String(code).trim();
    const now = Date.now();
    if (!code || busy || (code === last && now - lastAt < 2500)) return;
    last = code; lastAt = now; busy = true;
    try {
      let it = null, err = null;
      try { it = await api('GET', `/api/lookup?code=${encodeURIComponent(code)}`); } catch (e) { err = e; }
      if (!fromOther) {
        navigator.vibrate?.(it ? 60 : 30);
        // tell other open browsers; if one waits for a scan (PC form, move / into), it takes it and we stay here
        const r = await api('POST', '/api/scan-event', {
          itemId: mode ? Number(mode) : it?.id ?? null, scannedId: it?.id ?? null, code, client: clientId, fromMode: !!mode,
        }).catch(() => ({ claimed: false }));
        if (!mode && r.claimed) { toast(`Sent: ${it?.name ?? code}`); return; }
      }
      if (err) {
        if (err.status === 409) {   // same product code on several items
          if (mode) throw new Error(`${err.data.matches.length} items have code ${err.data.code}. Scan their own sticker instead.`);
          toast(`${err.data.matches.length} items have this code`);
          location.hash = `#/?q=${encodeURIComponent(err.data.code)}`;
          return;
        }
        if (err.status === 404 && !mode && !ownSticker(code)) {   // unknown product code: offer to create the item
          document.getElementById('scan-result').innerHTML = `
            <div class="card">Unknown code <b class="code">${esc(code)}</b>
              <div class="actions" style="margin-bottom:0"><a class="btn primary" href="#/new?code=${encodeURIComponent(code)}">+ Create item with this code</a></div>
            </div>`;
          return;
        }
        throw err;
      }
      document.getElementById('scan-result').innerHTML = '';
      await apply(it);
    } finally { busy = false; }
  });

  document.getElementById('manual').onsubmit = e => { e.preventDefault(); last = ''; handle(e.target.code.value); };

  // While waiting in move / into / empty mode, take scans made on other devices (e.g. the phone) too
  if (mode) scanCleanup.push(waitForRemoteScans(ev => handle(ev.code, true)));
  else { pageScan = handle; scanCleanup.push(() => pageScan = null); }

  cameraPanel(view.querySelector('.scanner'), handle, mode ? 'Scan with the phone instead.' : '');
}

// ---------- inventura (stocktaking) ----------
// Lists what is directly inside a box (not the contents of boxes inside it). Scans tick items off; what is left is missing.
// Scans of things that belong elsewhere can be moved here. Progress is kept on this device until "Start over".
async function checkView(id) {
  const d = await api('GET', `/api/items/${id}`);
  const all = [...d.children];
  const key = `check-${id}`;
  const byId = new Map(all.map(i => [i.id, i]));
  const names = new Map([[id, d.item.name], ...all.map(i => [i.id, i.name])]);
  let found = new Set();
  try { found = new Set((JSON.parse(localStorage.getItem(key)) || []).filter(x => byId.has(x))); } catch { }
  const extra = new Map();   // scanned, but stored somewhere else
  const save = () => { try { localStorage.setItem(key, JSON.stringify([...found])); } catch { } };

  view.innerHTML = `
    <div class="scan-mode"><h1>Inventura “${esc(d.item.name)}”</h1>
      <div style="color:var(--muted)">Scan everything inside. Tap an item to tick it by hand.</div></div>
    <div class="scanner"></div>
    <form class="manual" id="manual"><input name="code" data-wedge="type" placeholder="…or type ID / code" autocomplete="off"><button class="btn">Go</button></form>
    <div class="scan-log">
      <div class="check-progress"><b id="check-count"></b><div class="amount-bar"><span id="check-bar"></span></div></div>
      <div id="check-extra"></div>
      <div class="pick-label" id="missing-label"></div><ul class="list" id="check-missing"></ul>
      <div class="pick-label" id="found-label"></div><ul class="list" id="check-found"></ul>
      <div class="actions"><button type="button" class="btn danger" id="check-mark-missing" hidden></button><button type="button" class="btn" id="check-reset">↺ Start over</button><a class="btn primary" href="#/item/${id}">Done</a></div>
    </div>`;

  const where = it => it.parentId !== id ? ` · in ${esc(names.get(it.parentId) ?? '?')}` : '';
  const row = (it, mark) => `
    <li><div class="similar-row check-row" data-tick="${it.id}">
      ${thumb(it)}
      <span class="info"><div class="name">${esc(it.name)}</div>
        <div class="meta">${missingBadge(it)}<span class="code">${esc(it.code)}</span>${where(it)}</div></span>
      <span class="check-mark">${mark}</span>
    </div></li>`;
  const render = () => {
    const missing = all.filter(i => !found.has(i.id)), ok = all.filter(i => found.has(i.id));
    document.getElementById('check-count').textContent = `${ok.length} / ${all.length} found` + (missing.length ? '' : ' · all here ✓');
    document.getElementById('check-bar').style.width = `${all.length ? ok.length / all.length * 100 : 100}%`;
    document.getElementById('missing-label').textContent = missing.length ? `Missing (${missing.length})` : '';
    document.getElementById('found-label').textContent = ok.length ? `Found (${ok.length})` : '';
    document.getElementById('check-missing').innerHTML = missing.map(i => row(i, '○')).join('');
    document.getElementById('check-found').innerHTML = ok.map(i => row(i, '✓')).join('');
    view.querySelectorAll('[data-tick]').forEach(r => r.onclick = () => {
      const x = Number(r.dataset.tick);
      if (found.has(x)) found.delete(x); else { found.add(x); unmiss(byId.get(x)); }
      save(); render();
    });
    const markBtn = document.getElementById('check-mark-missing');
    const toMark = missing.filter(i => !i.missingAt);
    markBtn.hidden = !toMark.length;
    markBtn.textContent = `⚠ Mark ${toMark.length} missing`;
    markBtn.onclick = run(async () => {
      if (!await confirmBox(`Mark <b>${plural(toMark.length, 'item')}</b> that were not found as missing?`, { ok: 'Mark missing', danger: true })) return;
      await api('POST', '/api/items/missing', { ids: toMark.map(i => i.id), missing: true });
      const now = new Date().toISOString();
      toMark.forEach(i => i.missingAt = now);
      render();
      toast(`${plural(toMark.length, 'item')} marked missing`);
    });
    document.getElementById('check-extra').innerHTML = extra.size ? `
      <div class="pick-label">Not stored here (${extra.size})</div>
      <ul class="list">${[...extra.values()].map(({ it, path }) => `
        <li><div class="similar-row">
          ${thumb(it)}
          <span class="info"><div class="name">${esc(it.name)}</div>
            <div class="meta"><span class="code">${esc(it.code)}</span> · ${path.length ? 'in ' + path.map(p => esc(p.name)).join(' / ') : 'top level'}</div></span>
          <button type="button" class="btn" data-here="${it.id}" title="Move it here and clear the mark">Move here</button>
        </div></li>`).join('')}</ul>` : '';
    view.querySelectorAll('[data-here]').forEach(b => b.onclick = run(async () => {
      const it = extra.get(Number(b.dataset.here)).it;
      await api('PUT', `/api/items/${it.id}/parent`, { parentId: id });
      extra.delete(it.id);
      const moved = { ...it, parentId: id };
      all.push(moved); byId.set(it.id, moved); names.set(it.id, it.name);
      found.add(it.id); save(); render();
      toast(`${it.name} moved here`);
    }));
  };

  const tick = it => {
    navigator.vibrate?.(60);
    if (found.has(it.id)) { toast(`Already checked: ${it.name}`); return; }
    found.add(it.id); save(); render();
    toast(`✓ ${it.name}`);
    unmiss(it);
  };
  // something marked missing turned up: clear the mark
  const unmiss = it => {
    if (!byId.get(it.id)?.missingAt && !it.missingAt) return;
    api('POST', '/api/items/missing', { ids: [it.id], missing: false }).catch(() => { });
    const x = byId.get(it.id); if (x) x.missingAt = null;
    toast(`✓ ${it.name} found again`);
  };
  let last = '', lastAt = 0;
  const handle = run(async code => {
    code = String(code).trim();
    const now = Date.now();
    if (!code || (code === last && now - lastAt < 2500)) return;
    last = code; lastAt = now;
    let it;
    try { it = await api('GET', `/api/lookup?code=${encodeURIComponent(code)}`); }
    catch (err) {
      if (err.status === 409) {   // a product code on several items: tick the next one expected here
        const next = err.data.matches.find(m => byId.has(m.id) && !found.has(m.id)) ?? err.data.matches.find(m => byId.has(m.id));
        if (next) return tick(next);
        throw new Error(`None of the ${err.data.matches.length} items with code ${err.data.code} belong here.`);
      }
      if (err.status === 404) throw new Error(`Unknown code ${code}`);
      throw err;
    }
    if (byId.has(it.id)) return tick(it);
    if (it.id === id) { toast('That is the box itself'); return; }
    navigator.vibrate?.([40, 60, 40]);
    if (!extra.has(it.id)) {
      extra.set(it.id, { it, path: (await api('GET', `/api/items/${it.id}`)).path });
      api('POST', '/api/items/missing', { ids: [it.id], missing: true, seenIn: id }).catch(() => { });
    }
    render();
    toast(`${it.name} is not stored here: marked misplaced`, true);
  });

  document.getElementById('manual').onsubmit = e => { e.preventDefault(); last = ''; handle(e.target.code.value); e.target.code.value = ''; };
  document.getElementById('check-reset').onclick = run(async () => {
    if (found.size && !await confirmBox(`Clear <b>${plural(found.size, 'checked item')}</b> and start over?`, { ok: 'Start over', danger: true })) return;
    found.clear(); extra.clear(); save(); render();
  });
  render();
  // keyboard scanner and scans from other devices (the phone) come here too
  scanCleanup.push(waitForRemoteScans(ev => handle(ev.code)));
  cameraPanel(view.querySelector('.scanner'), handle, 'Scan with the phone instead.');
}

// Camera in a .scanner box: phones start it right away; a PC (keyboard scanner, phone as scanner) only
// when asked. The choice is remembered per device.
function cameraPanel(box, onCode, fallbackHint = '', offText = 'Scan with a keyboard scanner or the phone.') {
  let pref = null;
  try { pref = localStorage.getItem('scanCamera'); } catch { }
  const remember = on => { try { localStorage.setItem('scanCamera', on ? '1' : '0'); } catch { } };
  const cameraOff = () => {
    if (stopScanner) { try { stopScanner(); } catch { } stopScanner = null; }
    box.classList.add('off');
    box.innerHTML = `<div class="cam-off">
        <div>${offText}</div>
        <button type="button" class="btn primary" data-cam-start>📷 Start camera</button>
      </div>`;
    box.querySelector('[data-cam-start]').onclick = () => { remember(true); cameraOn(); };
  };
  const cameraOn = async () => {
    box.classList.remove('off');
    box.innerHTML = `<video playsinline muted></video><div class="frame"></div>
      <button type="button" class="btn cam-stop" data-cam-stop>Camera off</button>`;
    box.querySelector('[data-cam-stop]').onclick = () => { remember(false); cameraOff(); };
    try {
      stopScanner = await startCamera(box.querySelector('video'), onCode);
      addTorchButton(box, box.querySelector('video'));
    } catch (e) {
      box.innerHTML = `<div class="empty" style="height:100%;display:grid;place-items:center;padding:16px">${esc(e.message)}${fallbackHint ? '<br><br>' + fallbackHint : ''}</div>`;
    }
  };
  if (pref == null ? !matchMedia('(pointer: fine)').matches : pref === '1') cameraOn(); else cameraOff();
}
const scanCleanup = [];

// Something on this page waits for a scan (move / into / empty mode, a 📷 Scan button):
// scans made on other devices (the phone) go to it, and the phone is told so.
let remoteCode = null;
function waitForRemoteScans(handler) {
  const prev = remoteCode;
  remoteCode = handler;
  const claim = active => api('POST', '/api/scan-claim', { client: clientId, active }).catch(() => { });
  claim(true);
  const heartbeat = setInterval(() => claim(true), 10000);
  return () => { clearInterval(heartbeat); remoteCode = prev; if (!prev) claim(false); };
}

// ---------- this device as scanner for the others ----------
// Every scan (keyboard scanner, camera, typed) is only sent to the other open devices: one waiting for a scan
// (move / into / empty / a form) takes it, devices with "Following scans" open the item. Nothing happens here.
async function remoteScannerView() {
  api('GET', '/api/settings').then(s => idPrefix = s.idPrefix).catch(() => { });
  view.innerHTML = `
    <div class="scan-mode">
      <h1>📟 Scanner for other devices</h1>
      <div style="color:var(--muted)">Scans here go to the other open devices: a phone waiting in Move, Into or a form takes them;
        devices with 📡 <i>Following scans</i> open the item. Nothing happens on this device.</div>
    </div>
    <div class="scanner"></div>
    <form class="manual" id="manual"><input name="code" data-wedge="type" placeholder="…or type ID / code" autocomplete="off"><button class="btn">Send</button></form>
    <div class="scan-log"><ul class="list" id="sent-log"></ul>
      <div class="actions"><a class="btn" href="#/scan">Back to normal scanning</a></div></div>`;

  let last = '', lastAt = 0;
  const send = run(async code => {
    code = String(code).trim();
    const now = Date.now();
    if (!code || (code === last && now - lastAt < 2500)) return;
    last = code; lastAt = now;
    navigator.vibrate?.(60);
    let it = null;
    try { it = await api('GET', `/api/lookup?code=${encodeURIComponent(code)}`); } catch { }
    const r = await api('POST', '/api/scan-event', { itemId: it?.id ?? null, scannedId: it?.id ?? null, code, client: clientId, fromMode: false });
    const others = Math.max(0, (r.listeners ?? 1) - 1);
    const status = r.claimed ? '✓ taken by a waiting device' : others ? `→ sent to ${plural(others, 'device')}` : '⚠ no other device open';
    document.getElementById('sent-log').insertAdjacentHTML('afterbegin', `
      <li><div class="similar-row">${it ? thumb(it) : '<span class="thumb">▥</span>'}
        <span class="info"><div class="name">${esc(it?.name ?? code)}</div>
        <div class="meta"><span class="code">${esc(it?.code ?? code)}</span> · ${status}</div></span></div></li>`);
  });
  document.getElementById('manual').onsubmit = e => { e.preventDefault(); last = ''; send(e.target.code.value); e.target.code.value = ''; };
  pageScan = send;
  scanCleanup.push(() => pageScan = null);
  cameraPanel(view.querySelector('.scanner'), send, '', 'Scan with a keyboard scanner here, or start the camera.');
}

// ---------- router ----------
async function route() {
  if (stopScanner) { try { stopScanner(); } catch { } stopScanner = null; }
  while (scanCleanup.length) { try { scanCleanup.pop()(); } catch { } }
  closeCapture();
  hotkeys.clear();
  const { parts, params } = parseHash();
  document.getElementById('scan-fab').hidden = ['scan', 'remote', 'check'].includes(parts[0]);
  // + New always creates a top-level item ("+ Add inside" on an item page is the explicit way to nest)
  document.getElementById('new-fab').hidden = ['scan', 'remote', 'new', 'edit', 'check'].includes(parts[0]);
  // explicit "+ New in <last parent>" button: the location used most recently (from the server, so every device agrees)
  const lastFab = document.getElementById('new-last-fab');
  if (document.getElementById('new-fab').hidden) lastFab.hidden = true;
  else api('GET', '/api/parents/suggest').then(s => {
    const last = s.recent?.[0];
    lastFab.hidden = !last || document.getElementById('new-fab').hidden;
    if (!last) return;
    lastFab.href = `#/new?parent=${last.id}`;
    lastFab.title = `New item inside ${last.name} (B)`;
    lastFab.querySelector('.label').textContent = `in ${last.name}`;
  }).catch(() => { lastFab.hidden = true; });
  window.scrollTo(0, 0);
  try {
    switch (parts[0]) {
      case 'item': await itemView(Number(parts[1])); break;
      case 'new': await editView(null, params); break;
      case 'edit': await editView(Number(parts[1]), params); break;
      case 'scan': await scanView(params); break;
      case 'check': await checkView(Number(parts[1])); break;
      case 'remote': await remoteScannerView(); break;
      case 'unprinted': await unprintedView(); break;
      case 'missing': await missingView(); break;
      case 'settings': await settingsView(); break;
      default: await homeView(params);
    }
  } catch (e) {
    view.innerHTML = `<div class="empty">${esc(e.message)}</div>`;
  }
}

// Keyboard shortcuts for the floating buttons: N = New, B = New in the last box, S = Scan.
// Keyboard scanners type into the page too (our codes start with "SDB-"), so a shortcut only fires when
// no other key follows within 150 ms; a scanner burst keeps cancelling it.
const SHORTCUTS = { n: 'new-fab', b: 'new-last-fab', s: 'scan-fab' };
// per-page shortcuts: setHotkeys([[element, 'p'], [element, 'shift+d']]) also shows the key on the button
const hotkeys = new Map();
function setHotkeys(list) {
  hotkeys.clear();
  for (const [el, key] of list) {
    if (!el || hotkeys.has(key)) continue;
    hotkeys.set(key, el);
    const kbd = document.createElement('kbd');
    kbd.className = 'key';
    kbd.textContent = key.replace('shift+', '⇧');
    el.append(' ', kbd);
    el.title = `${el.title ? el.title + ' ' : ''}(${key.startsWith('shift+') ? 'Shift+' : ''}${key.slice(-1).toUpperCase()})`;
  }
}
let shortcutTimer;
document.addEventListener('keydown', e => {
  clearTimeout(shortcutTimer);
  if (e.ctrlKey || e.altKey || e.metaKey || e.isComposing || e.repeat) return;
  const t = e.target;
  if (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT|BUTTON)$/.test(t.tagName)) return;
  if (document.querySelector('.modal-backdrop')) return;   // a confirm box is open
  const letter = (e.code || '').replace(/^Key/, '').toLowerCase();
  if (letter.length !== 1) return;
  const key = (e.shiftKey ? 'shift+' : '') + letter;
  const fab = e.shiftKey ? null : SHORTCUTS[letter];
  if (!fab && !hotkeys.has(key)) return;
  shortcutTimer = setTimeout(() => {
    const el = fab ? document.getElementById(fab) : hotkeys.get(key);
    if (el && el.isConnected && !el.hidden && !el.disabled) el.click();
  }, 150);
}, true);

document.getElementById('search').onsubmit = e => {
  e.preventDefault();
  const q = e.target.q.value.trim();
  location.hash = q ? `#/?q=${encodeURIComponent(q)}` : '#/';
};

// ---------- remote scanning ----------
// Scans from any device are broadcast by the server; with "Follow scans" on, this browser opens the scanned item.
const clientId = Math.random().toString(36).slice(2);
let follow;
try { follow = localStorage.getItem('followScans'); } catch { }
follow = follow == null ? matchMedia('(pointer: fine)').matches : follow === '1';   // default: on for PC, off for phones

function applyFollow() {
  const b = document.getElementById('follow-toggle');
  b.innerHTML = `${follow ? '📡' : '<span style="opacity:.45">📡</span>'}<span class="label"> ${follow ? 'Following scans' : 'Not following'}</span>`;
  b.title = follow ? 'Scans from other devices open here (click to turn off)' : 'Click to open items scanned on other devices here';
}
applyFollow();
document.getElementById('follow-toggle').onclick = () => {
  follow = !follow;
  try { localStorage.setItem('followScans', follow ? '1' : '0'); } catch { }
  applyFollow();
  toast(follow ? 'Scans from other devices will open here' : 'Not following scans');
};

const events = new EventSource('/api/events');
events.onmessage = e => {
  const ev = JSON.parse(e.data);
  if (ev.type !== 'scan' || ev.client === clientId) return;
  if (remoteCode) { if (!ev.fromMode) remoteCode({ ...ev, code: ev.code ?? String(ev.scannedId ?? ev.itemId) }); return; }
  if (!follow) return;
  // a form being filled in takes the scan (location or product code) instead of being left
  if (formScan) { formScan(ev.code ?? String(ev.scannedId ?? ev.itemId)); return; }
  if (!ev.itemId) { openCode(ev.code); return; }   // several items share the code, or it's new
  toast(`Scanned: ${ev.name}`);
  const target = `#/item/${ev.itemId}`;
  if (location.hash === target) route(); else location.hash = target;
};

// theme: auto (system) -> dark -> light
const themes = { auto: ['◐', 'Auto'], dark: ['☾', 'Dark'], light: ['☀', 'Light'] };
function applyTheme(t) {
  if (t === 'auto') delete document.documentElement.dataset.theme;
  else document.documentElement.dataset.theme = t;
  const b = document.getElementById('theme-toggle');
  b.innerHTML = `${themes[t][0]}<span class="label"> ${themes[t][1]}</span>`;
  b.title = `Theme: ${themes[t][1]} (click to change)`;
}
let theme = 'auto';
try { theme = localStorage.getItem('theme') || 'auto'; } catch { }
if (!themes[theme]) theme = 'auto';
applyTheme(theme);
document.getElementById('theme-toggle').onclick = () => {
  theme = { auto: 'dark', dark: 'light', light: 'auto' }[theme];
  try { localStorage.setItem('theme', theme); } catch { }
  applyTheme(theme);
};

// ---------- add to home screen ----------
let installPrompt = null;
window.addEventListener('beforeinstallprompt', e => { e.preventDefault(); installPrompt = e; });
if ('serviceWorker' in navigator && window.isSecureContext) navigator.serviceWorker.register('/sw.js').catch(() => { });

// Open whatever a scanned code means: the item, a list when several share it, or a new item for an unknown EAN
async function openCode(code) {
  try {
    const it = await api('GET', `/api/lookup?code=${encodeURIComponent(code)}`);
    location.hash = `#/item/${it.id}`;
  } catch (err) {
    if (err.status === 409) { toast(`${err.data.matches.length} items have this code`); location.hash = `#/?q=${encodeURIComponent(code)}`; }
    else if (err.status === 404 && !ownSticker(code)) { toast(`New code ${code}`); location.hash = `#/new?code=${encodeURIComponent(code)}`; }
    else toast(err.message, true);
  }
}

// ---------- keyboard scanners (USB / Bluetooth "keyboard wedge") ----------
// They type the code very fast and end with Enter. Such a burst is treated as a scan:
// it goes to whatever waits for one, the scan page, the edit form's product codes, or opens the code.
// In fields marked data-wedge="type" (code fields) the scanner simply types.
let pageScan = null;   // scan page handler
let formScan = null;   // edit form: add product code
let wedge = { text: '', typed: '', last: 0 };
const WEDGE_GAP = 45;  // ms between keys; people type slower

function wedgeScan(code) {
  if (remoteCode) return remoteCode({ code });
  if (pageScan) return pageScan(code);
  if (formScan) return formScan(code);
  openCode(code);
}

// Scanners send US-keyboard keys. Read the physical key, so a Czech (or any) layout doesn't garble the code.
const US_SHIFTED_DIGITS = ')!@#$%^&*(';
const US_KEYS = {
  Minus: '-_', Equal: '=+', BracketLeft: '[{', BracketRight: ']}', Backslash: '\|', Semicolon: ';:', Quote: `'"`,
  Comma: ',<', Period: '.>', Slash: '/?', Backquote: '`~', Space: '  ',
  NumpadDivide: '//', NumpadMultiply: '**', NumpadSubtract: '--', NumpadAdd: '++', NumpadDecimal: '..',
};
function usChar(e) {
  const c = e.code || '';
  let m;
  if ((m = /^Key([A-Z])$/.exec(c))) return e.shiftKey !== !!e.getModifierState?.('CapsLock') ? m[1] : m[1].toLowerCase();
  if ((m = /^Digit(\d)$/.exec(c))) return e.shiftKey ? US_SHIFTED_DIGITS[+m[1]] : m[1];
  if ((m = /^Numpad(\d)$/.exec(c))) return m[1];
  if (US_KEYS[c]) return US_KEYS[c][e.shiftKey ? 1 : 0];
  return e.key.length === 1 ? e.key : '';
}

document.addEventListener('keydown', e => {
  if (e.ctrlKey || e.altKey || e.metaKey || e.isComposing) return;
  const t = e.target;
  const editable = t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName);
  const typeHere = editable && t.dataset?.wedge === 'type';   // code fields: the scanner types into them
  // when the key was pressed, not when it was handled: a busy page (camera decoding) must not split a scan
  const now = e.timeStamp;
  const gap = now - wedge.last;
  wedge.last = now;
  if (e.key === 'Enter' || e.key === 'Tab') {
    const code = wedge.text.trim(), typed = wedge.typed;
    wedge.text = wedge.typed = '';
    if (!(gap < 100 && code.length >= (editable && !typeHere ? 6 : 4))) return;
    if (typeHere) {
      // replace what the keyboard layout made of it with the real code; Enter then does its usual job
      if (typed && t.value.endsWith(typed) && typed !== code) {
        t.value = t.value.slice(0, -typed.length) + code;
        t.dispatchEvent(new Event('input', { bubbles: true }));
      }
      return;
    }
    e.preventDefault();                       // don't submit the form / move focus
    if (editable && 'value' in t && typed && t.value.endsWith(typed)) {
      t.value = t.value.slice(0, -typed.length);   // take the scanned text back out of the field
      t.dispatchEvent(new Event('input', { bubbles: true }));
    }
    wedgeScan(code);
    return;
  }
  const ch = usChar(e);
  if (!ch) return;
  if (gap > WEDGE_GAP) wedge.text = wedge.typed = '';   // a pause starts a new burst
  wedge.text += ch;
  if (e.key.length === 1) wedge.typed += e.key;
}, true);

api('GET', '/api/settings').then(s => idPrefix = s.idPrefix).catch(() => { });

window.addEventListener('hashchange', route);
route();
refreshBadge();
