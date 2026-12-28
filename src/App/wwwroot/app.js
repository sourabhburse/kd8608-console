import { patch, esc } from './patch.js';

// ---- state: `ses` and `set` come from the program, the rest belongs to the screens -----------------------------
let ses = null, set = null, online = false, first = true;
const ui = {
  screen: 'Network', dialog: '', ports: [], busy: {}, note: {},
  nw: { node: null, q: '', filter: 'all', sort: 'id', log: false, remove: false },
  cn: { kind: 'serial', port: '', baud: '115200', frame: '8N1', flow: 'none', host: '', tcpPort: '5001', auto: true },
  msg: { text: '', hex: false, all: false, from: '0xF0B2', to: '0xF0B2' },
  su: null, plan: null, planError: '',
  rg: { list: null, group: 'Not default', q: '', pick: '', kept: '', draft: '', mac: 'false', reg: '0x11', index: '0' },
  co: { log: [], sel: null, parts: [], filter: 'all', q: '', routine: false, cmd: '14', mid: '46', body: '', out: '', outError: '' },
  fw: null, up: { folder: '', found: null, plan: null, mac: '', phy: '', pdt: '', mip: '', again: false, confirm: false, browse: null, path: '' },
};
const expert = () => !!set?.expert, live = () => ses?.link.state === 'live', hex4 = (n) => '0x' + n.toString(16).toUpperCase().padStart(4, '0');

// ---- calls to the program -----------------------------------------------------------------------------------------
let ws, nextId = 1; const waiting = new Map();
function open() {
  ws = new WebSocket(`ws://${location.host}/ws?key=${location.hash.slice(1)}`);
  ws.onopen = () => { online = true; };
  ws.onmessage = (m) => {
    const d = JSON.parse(m.data);
    if (d.event) return onEvent(d.event, d.data);
    const w = waiting.get(d.id); waiting.delete(d.id);
    if (w) d.ok ? w.resolve(d.data) : w.reject(new Error(d.error));
  };
  ws.onclose = () => { online = false; for (const w of waiting.values()) w.reject(new Error('The app has stopped.')); waiting.clear(); render(); setTimeout(open, 1000); };
}
const call = (cmd, args = {}) => new Promise((resolve, reject) => {
  if (!online) return reject(new Error('The app has stopped.'));
  const id = nextId++; waiting.set(id, { resolve, reject }); ws.send(JSON.stringify({ id, cmd, args }));
});
/** Runs one action: marks it busy, then shows its result or its error under `key`. */
async function run(key, work, done) {
  if (ui.busy[key]) return;
  ui.busy[key] = true; ui.note[key] = null; render();
  try { const r = await work(); const text = typeof done === 'function' ? done(r) : done; ui.note[key] = text ? { text } : null; }
  catch (e) { ui.note[key] = { text: e.message, bad: true }; }
  ui.busy[key] = false; render();
}
function onEvent(name, data) {
  if (name === 'state') {
    const was = ses?.link.state, wasUp = ses?.update?.running; ses = data.session; set = data.settings;
    if (first) { first = false; const l = set.link; Object.assign(ui.cn, { ...l, baud: String(l.baud), tcpPort: String(l.tcpPort), auto: set.auto }); ui.up.folder = set.firmware ?? ''; document.title = 'KD8608 console'; if (ses.link.state === 'idle') openDialog(); }
    if (ses.link.state === 'idle' && ses.link.errorTitle && ui.dialog !== 'link') openDialog();
    if (was !== ses.link.state && ses.link.state !== 'live') { ui.rg.list = null; ui.fw = null; ui.up.plan = null; ui.up.confirm = false; ui.su = null; ui.plan = null; ui.note = {}; }
    if (was !== 'live' && live() && ui.up.found) replan();
    if (!expert() && ui.screen === 'Console') ui.screen = 'Network';
    if (wasUp && !ses.update?.running) { Object.assign(ui.up, { plan: null, confirm: false, again: false }, ses.update?.phase === 'done' ? { mac: '', phy: '', pdt: '', mip: '' } : {}); ui.fw = null; ui.note.fw = null; if (live()) replan(); }
    if (live()) enter(false);
  } else if (name === 'log') { ui.co.log.push(data); if (ui.co.log.length > 3000) ui.co.log.splice(0, 500); if (ui.screen !== 'Console') return; }
  else if (name === 'history') ui.co.log = data;
  render();
}

// ---- loading what a screen needs when it opens ------------------------------------------------------------------
function enter(force) {
  if (!live()) return;
  if (ui.screen === 'Registers' && (force || (!ui.rg.list && !ui.busy.rg && !ui.note.rg?.bad))) run('rg', async () => { ui.rg.list = await call('registers'); if (!picked()) pick(ui.rg.list.find(differs) ?? ui.rg.list[0]); }, force ? () => `Read ${ui.rg.list.length} registers.` : null);
  if (ui.screen === 'Firmware' && !ses.update?.running && (force || (!ui.fw && !ui.busy.fw && !ui.note.fw?.bad))) run('fw', async () => { ui.fw = await call('firmware'); });
  if (ui.screen === 'Firmware' && !ses.update?.running && ui.up.folder && !ui.up.found && !ui.busy.up && !ui.note.up?.bad) scan();
  if (ui.screen === 'Setup' && !ui.su) {
    const m = ses.modem;
    ui.su = { role: m.role === 'node' ? 'node' : 'coordinator', band: m.band || 'FCC', any: 'false', panHex: m.pan !== 0xffff ? hex4(m.pan).slice(2) : '4406', key: 'seed', seed: '01020304', power: String(m.power), modulation: String(m.modulation), adapt: m.adapt };
    preview();
  }
  if (ui.screen === 'Console' && !ui.co.out) compose();
}
async function openDialog() {
  ui.dialog = 'link'; render();
  const look = async () => {
    if (ui.dialog !== 'link') return;
    try { ui.ports = await call('ports'); } catch { /* shown by the connection itself */ }
    if (!ui.cn.port && ui.ports[0]) ui.cn.port = ui.ports[0].name;
    render(); setTimeout(look, 3000);
  };
  await look();
}
const setupArgs = () => { const s = ui.su; return { coordinator: s.role === 'coordinator', band: s.band, anyNetwork: s.role === 'node' && s.any === 'true', panHex: s.panHex, keyFromSeed: s.key === 'seed', seed: s.seed, powerBackoff: Number(s.power) || 0, modulation: Number(s.modulation), adapt: s.adapt }; };
async function preview() {
  try { ui.plan = await call('previewSetup', setupArgs()); ui.planError = ''; } catch (e) { ui.planError = e.message; }
  render();
}
/** Lists what a folder holds. The only complete pair is chosen; MIP and PDT never are. */
const scan = () => run('up', async () => {
  const u = ui.up; Object.assign(u, { found: null, plan: null, confirm: false });
  const f = await call('scan', { folder: u.folder }); Object.assign(u, { found: f, folder: f.folder, mac: f.mac, phy: f.phy, pdt: '', mip: '', again: false }); replan();
});
const chosen = () => { const u = ui.up; return { folder: u.folder, mac: u.mac, phy: u.phy, pdt: u.pdt, mip: u.mip, again: u.again }; };
let planNo = 0, planning = Promise.resolve();
/** Asks what the chosen files would change. Only the newest choice counts, and the modem is asked one question at a time. */
function replan() {
  const u = ui.up, no = ++planNo; u.confirm = false; ui.note.plan = null;
  if (!u.mac && !u.phy && !u.pdt && !u.mip) { u.plan = null; ui.busy.plan = false; return; }
  ui.busy.plan = true;
  planning = planning.then(async () => {
    if (no !== planNo) return;
    let plan = null, bad = null;
    try { plan = await call('planUpdate', chosen()); } catch (e) { bad = { text: e.message, bad: true }; }
    if (no !== planNo) return;
    u.plan = plan; ui.note.plan = bad; ui.busy.plan = false; render();
  });
}
const message = () => ui.co.cmd === 'other' ? { mid: ui.co.mid, body: ui.co.body } : { mid: ui.co.cmd, body: '' };
async function compose() { try { ui.co.out = await call('compose', message()); ui.co.outError = ''; } catch (e) { ui.co.out = e.message; ui.co.outError = e.message; } render(); }
const download = (name, type, text) => { const a = document.createElement('a'); a.href = URL.createObjectURL(new Blob([text], { type })); a.download = name; a.click(); setTimeout(() => URL.revokeObjectURL(a.href), 1000); };
const stamp = () => new Date().toLocaleString('sv').replace(/[: ]/g, '-');

// ---- actions, named by data-a ---------------------------------------------------------------------------------
const act = {
  go: (d) => { ui.screen = d.to; enter(false); },
  link: openDialog,
  close: () => { ui.dialog = ''; },
  kind: (d) => { ui.cn.kind = d.to; ui.note.cn = null; },
  connect: () => { const c = ui.cn; run('cn', async () => { await call('connect', { link: { kind: c.kind, port: c.port, baud: Number(c.baud), frame: c.frame, flow: c.flow, host: c.host.trim(), tcpPort: Number(c.tcpPort) || 0 }, auto: c.auto }); ui.dialog = ''; }); },
  disconnect: () => run('cn', () => call('disconnect')),
  mode: (d) => call('expert', { on: d.to === 'expert' }),
  view: (d) => call('view', { to: d.to }),
  theme: () => call('theme', { to: set.theme === 'Light' ? 'Dark' : 'Light' }),
  node: (d) => { ui.nw.node = Number(d.at); ui.nw.remove = false; ui.note.sd = null; },
  only: (d) => { ui.nw.filter = ui.nw.filter === d.to ? 'all' : d.to; },
  sort: (d) => { ui.nw.sort = d.to; },
  log: () => { ui.nw.log = !ui.nw.log; },
  ping: () => { const at = ui.nw.node; run('n' + at, () => call('ping', { at }), (ms) => `${hex4(at)} answered in ${ms} ms.`); },
  pingAll: () => { ui.note.rm = null; run('all', () => call('pingAll'), (t) => t); },
  path: () => { const at = ui.nw.node; run('n' + at, () => call('path', { at }), (p) => `Path confirmed, ${p.length - 1} ${p.length === 2 ? 'hop' : 'hops'}.`); },
  send: () => { const m = ui.msg, at = m.all ? 0xffff : ui.nw.node; if (!m.text) return; run('sd', async () => { await call('send', { at, text: m.text, hex: expert() && m.hex, from: m.from, to: m.to }); m.text = ''; }); },
  remove: () => { if (!ui.nw.remove) { ui.nw.remove = true; return; } const at = ui.nw.node; ui.nw.remove = false; ui.note.all = null; run('rm', () => call('remove', { at }), `${hex4(at)} was removed.`); },
  setup: () => run('su', () => call('setup', setupArgs()), () => ui.su.role === 'coordinator' ? 'Started. Nodes appear on the Network screen as they join.' : 'Started. The top of the window shows when the modem has joined.'),
  group: (d) => { Object.assign(ui.rg, { group: d.to, q: '', kept: '' }); const r = inGroup(d.to)[0]; if (r) pick(r); },
  readAll: () => enter(true),
  reg: (d) => pick(ui.rg.list.find((r) => r.name === d.name)),
  save: () => { if (fits(picked(), ui.rg.draft)) write(Number(ui.rg.draft)); },
  toDefault: () => write(picked().def),
  readAny: () => run('any', () => call('readAny', { mac: ui.rg.mac === 'true', reg: ui.rg.reg, index: Number(ui.rg.index) || 0 }), (r) => r.text ? `${r.text}   (bytes ${r.raw})` : r.raw || 'Empty'),
  csv: () => download(`registers-${stamp()}.csv`, 'text/csv', ['Group,Setting,Register,Layer,ID,Value,Unit,Default,Bytes', ...ui.rg.list.map((r) => [r.group, r.what, r.name, r.mac ? 'MAC' : '6LoWPAN', r.id, r.text, r.unit, r.def ?? '', r.raw].map((x) => `"${String(x).replaceAll('"', '""')}"`).join(','))].join('\r\n')),
  firmware: () => enter(true),
  browse: (d) => { ui.dialog = 'folder'; run('br', async () => { const b = await call('browse', { path: d.path ?? ui.up.folder }); ui.up.browse = b; ui.up.path = b.path; }); },
  goFolder: () => {
    const typed = ui.up.path.trim(), plain = (t) => t.replace(/[\\/]+$/, '').toLowerCase();
    run('br', async () => { const b = await call('browse', { path: typed }); ui.up.browse = b; ui.up.path = b.path; return b.path; }, (got) => plain(got) === plain(typed) ? null : 'That folder does not exist. This is the nearest one.');
  },
  takeFolder: () => { ui.up.folder = ui.up.browse.path; ui.dialog = ''; scan(); },
  rescan: () => { enter(true); if (ui.up.folder) scan(); },
  ask: () => { ui.up.confirm = true; wantFocus = 'go'; },
  back: () => { ui.up.confirm = false; },
  update: () => run('go', async () => { await call('update', chosen()); ui.up.confirm = false; }),
  stopUpdate: () => call('stopUpdate'),
  filter: (d) => { ui.co.filter = d.to; },
  pickLog: async (d) => { const e = ui.co.log.find((x) => x.n === Number(d.n)); ui.co.sel = e; ui.co.parts = []; try { ui.co.parts = await call('explain', { hex: e.hex, sent: e.sent }); } catch { /* the list entry stays readable */ } render(); },
  clearLog: () => { ui.co.sel = null; call('clearLog'); },
  saveLog: () => download(`messages-${stamp()}.txt`, 'text/plain', ui.co.log.map((e) => `${e.time}  ${e.sent ? 'Sent    ' : 'Received'}  ${e.name}  |  ${e.sum}  |  ${e.hex}`).join('\r\n')),
  raw: () => { ui.co.reply = undefined; run('raw', async () => { ui.co.reply = await call('raw', message()); }); },
};
const after = {
  su: () => preview(), cn: () => { ui.note.cn = null; }, rg: (k) => { if (k === 'draft') ui.note.wr = null; },
  co: (k) => { if (['cmd', 'mid', 'body'].includes(k)) { ui.co.reply = undefined; ui.note.raw = null; compose(); } },
  up: (k) => { const u = ui.up; if (k === 'path') return; if (k === 'mac') { const mate = u.found.images.find((i) => i.path === u.mac)?.mate; if (mate) u.phy = mate; } replan(); },
};

document.addEventListener('click', (e) => { const b = e.target.closest('[data-a]'); if (!b || b.disabled) return; act[b.dataset.a](b.dataset); render(); });
document.addEventListener('submit', (e) => { e.preventDefault(); act[e.target.dataset.s](); render(); });
for (const type of ['input', 'change']) document.addEventListener(type, (e) => {
  const path = e.target.dataset?.m; if (!path) return;
  const [a, k] = path.split('.'); ui[a][k] = e.target.type === 'checkbox' ? e.target.checked : e.target.value;
  if (type === 'input' || e.target.matches('select, [type=checkbox], [type=radio]')) after[a]?.(k);
  render();
});
window.addEventListener('beforeunload', (e) => { if (ses?.update?.running) e.preventDefault(); });
document.addEventListener('keydown', (e) => {
  if (e.key === 'Escape' && ui.dialog) { act.close(); render(); }
});

// ---- pieces ---------------------------------------------------------------------------------------------------------
const btn = (label, a, o = {}) => `<button type="button" class="btn ${o.cls ?? ''}" ${o.id ? `id="${o.id}"` : ''} data-a="${a}" ${o.data ?? ''} ${o.off ? 'disabled' : ''}>${esc(label)}</button>`;
const submit = (label, o = {}) => `<button type="submit" class="btn ${o.cls ?? ''}" ${o.off ? 'disabled' : ''}>${esc(label)}</button>`;
const input = (id, label, m, o = {}) => { const [a, k] = m.split('.'); return `<label class="field ${o.cls ?? ''}" for="${id}"><span>${label}</span><input id="${id}" class="in" data-m="${m}" value="${esc(ui[a][k])}" ${o.attr ?? ''} autocomplete="off" spellcheck="false"></label>`; };
const find = (id, label, m) => { const [a, k] = m.split('.'); return `<input id="${id}" class="in find" data-m="${m}" value="${esc(ui[a][k])}" aria-label="${label}" placeholder="${label}" autocomplete="off" spellcheck="false">`; };
const options = (list, now) => list.map(([v, t]) => `<option value="${esc(v)}" ${String(v) === String(now) ? 'selected' : ''}>${esc(t)}</option>`).join('');
const select = (id, label, m, list, cls = '') => { const [a, k] = m.split('.'); return `<label class="field ${cls}" for="${id}"><span>${label}</span><select id="${id}" class="in" data-m="${m}">${options(list, ui[a][k])}</select></label>`; };
const check = (m, label) => { const [a, k] = m.split('.'); return `<label class="check"><input type="checkbox" data-m="${m}" ${ui[a][k] ? 'checked' : ''}><span>${label}</span></label>`; };
const radios = (legend, m, list) => { const [a, k] = m.split('.'); return `<fieldset><legend>${legend}</legend><div class="picks">${list.map(([v, t, d]) => `<label class="pick"><input type="radio" name="${m}" value="${v}" data-m="${m}" ${ui[a][k] === v ? 'checked' : ''}><b>${t}</b>${d}</label>`).join('')}</div></fieldset>`; };
const seg = (label, a, now, list) => `<div class="seg" role="group" aria-label="${label}">${list.map(([v, t]) => `<button type="button" data-a="${a}" data-to="${v}" aria-pressed="${now === v}">${t}</button>`).join('')}</div>`;
const chip = (a, v, now, t) => `<button type="button" class="chip" data-a="${a}" data-to="${v}" aria-pressed="${now === v}">${t}</button>`;
const note = (key, idle = '', busy = 'Working…') => { const n = ui.note[key]; return `<p role="status" class="wrap ${n?.bad ? 'bad' : n ? '' : 'soft'}" style="min-height:20px">${ui.busy[key] ? busy : esc(n?.text ?? idle)}</p>`; };
const plural = (n, one) => `${n} ${one}${n === 1 ? '' : 's'}`;

// ---- top ------------------------------------------------------------------------------------------------------------
function top() {
  const l = ses.link, m = ses.modem, on = l.state === 'live', u = ses.update;
  const link = { live: expert() ? l.full : l.label, idle: 'Not connected', opening: 'Connecting to ' + l.label, lost: 'Reconnecting to ' + l.label }[l.state];
  const state = !on ? '' : !m.answering ? '<span class="warn">Modem not answering</span>' : m.status === 4 ? `<span>PAN ${hex4(m.pan)}</span><span>${m.role === 'coordinator' ? 'Coordinator' : 'Node ' + hex4(m.shortAddress)}</span>` : `<span class="warn">${{ 0: 'Not started', 1: 'Not started', 2: 'Looking for a network', 3: 'Joining' }[m.status] ?? 'State unknown'}</span>`;
  const tabs = [['Network', 'Network'], ['Firmware', 'Firmware'], ['Registers', 'Registers'], ...(expert() ? [['Console', 'Console']] : []), ['Setup', 'Set up']];
  return `<header class="top"><span class="brand">KD8608</span><nav aria-label="Sections">${tabs.map(([id, t]) => `<button type="button" data-a="go" data-to="${id}" ${ui.screen === id ? 'aria-current="page"' : ''}>${t}</button>`).join('')}</nav>
<div class="state">${u?.running && ui.screen !== 'Firmware' ? `<button type="button" class="text" data-a="go" data-to="Firmware">Updating, ${Math.floor(u.sent / u.total * 100)}%</button>` : ''}${state}<button type="button" class="text" data-a="link">${esc(link)}</button><button type="button" class="text" data-a="theme">${set.theme === 'Light' ? 'Dark mode' : 'Light mode'}</button>${seg('How much to show', 'mode', expert() ? 'expert' : 'simple', [['simple', 'Simple'], ['expert', 'Expert']])}</div></header>`;
}

// ---- popups -----------------------------------------------------------------------------------------------------------
const popup = (title, body, cls = '') => `<div class="veil"><div class="dialog ${cls}" role="dialog" aria-modal="true" aria-labelledby="pt"><div class="row spread"><h2 id="pt">${title}</h2><button type="button" class="text" data-a="close">Close</button></div>${body}</div></div>`;
function linkPopup() {
  const c = ui.cn, serial = c.kind === 'serial', l = ses.link, busy = ui.busy.cn || l.state === 'opening', err = !busy && l.state !== 'live' && l.errorTitle;
  const ports = ui.ports.map((p) => [p.name, `${p.name}, ${p.description}`]);
  if (c.port && !ui.ports.some((p) => p.name === c.port)) ports.unshift([c.port, `${c.port}, not plugged in`]);
  if (!ports.length) ports.push(['', 'No ports found']);
  const bauds = [2400, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600].map((b) => [b, b]);
  return popup('Connect to a modem', `<div class="row">${seg('How', 'kind', c.kind, [['serial', 'Serial cable'], ['tcp', 'TCP through the DCU']])}</div>
<form class="col" data-s="connect">${serial ? `${select('cp', 'Port', 'cn.port', ports)}${select('cb', 'Speed (baud)', 'cn.baud', bauds)}${expert() ? `<div class="row">${select('cf', 'Frame', 'cn.frame', ['8N1', '8E1', '8O1', '8N2', '7E1', '7O1'].map((f) => [f, f]))}${select('cw', 'Flow control', 'cn.flow', [['none', 'None'], ['rtscts', 'RTS/CTS']])}</div>` : ''}`
    : `<div class="row">${input('ch', 'DCU address', 'cn.host', { cls: 'wide', attr: 'placeholder="192.168.1.10"' })}${input('ct', 'Port', 'cn.tcpPort', { attr: 'inputmode="numeric"' })}</div>
<details><summary>ser2net settings for the DCU</summary><pre>connection: &amp;kd8608
  accepter: tcp,${esc(c.tcpPort)}
  connector: serialdev,[DCU SERIAL DEVICE],115200n81,local</pre><p class="soft">Plain tcp, with no telnet and no banner, so the bytes arrive unchanged.</p></details>`}
${check('cn.auto', 'Connect by itself next time')}
${err ? `<p role="alert" class="warn wrap"><strong>${esc(l.errorTitle)}</strong> ${esc(l.errorText)}</p>` : ui.note.cn?.bad ? `<p role="alert" class="warn wrap">${esc(ui.note.cn.text)}</p>` : ''}
<div class="row">${submit(busy ? 'Connecting…' : live() ? 'Reconnect' : 'Connect', { cls: 'primary grow', off: busy || (serial && !c.port) })}${l.state !== 'idle' ? btn(live() ? 'Disconnect' : 'Stop trying', 'disconnect', { cls: 'grow' }) : ''}</div></form>`);
}
function folderPopup() {
  const b = ui.up.browse, go = (path, name, files) => `<li><button type="button" data-a="browse" data-path="${esc(path)}"><span class="wrap">${esc(name)}</span>${files ? '<small>Has firmware files</small>' : ''}</button></li>`;
  return popup('Choose the firmware folder', `<form class="row end" data-s="goFolder">${input('fp', 'Folder', 'up.path', { cls: 'wide' })}${submit('Open')}</form>
${b ? `<ul class="folders" id="folders">${b.parent ? go(b.parent, 'Up one folder') : b.drives.filter((d) => d !== b.path).map((d) => go(d, d)).join('')}${b.folders.map((f) => go(f.path, f.name, f.files)).join('')}${!b.folders.length ? '<li class="soft" style="padding:12px">No folders in here.</li>' : ''}</ul>` : ''}${note('br', 'Folders inside the one you choose are searched too.')}
<div class="row">${btn('Use this folder', 'takeFolder', { cls: 'primary grow', off: !b || ui.busy.br || b.path !== ui.up.path })}</div>`, 'wide');
}

// ---- network ---------------------------------------------------------------------------------------------------------
/** How a node is doing: its kind for the filter, a word for it, and its colour. */
function health(n) {
  if (!n.reachable) return { kind: 'silent', word: 'No route', cls: 'bad' };
  if (n.sent && !n.answered) return { kind: 'silent', word: 'No answer', cls: 'bad' };
  if (n.weak || n.lqi != null && n.lqi < ses.modem.weakBelow) return { kind: 'weak', word: 'Weak', cls: 'warn' };
  return { kind: 'good', word: n.lqi == null ? 'Relayed' : 'Good', cls: 'soft' };
}
const direct = (n) => n.via == null || n.via === n.at;
const by = (radio) => radio == null ? 'Unknown' : radio ? 'RF' : 'PLC';
/** What carries the last hop to a node. Behind another node only Find path tells. */
const medium = (n) => !ses.modem.hybrid || !n.reachable ? '' : by(direct(n) ? n.radio : n.pathRadio?.at(-1));
const shown = (n) => { const w = ui.nw, q = w.q.trim().toLowerCase().replace(/^0x0*/, ''); return (w.filter === 'all' || health(n).kind === w.filter || medium(n) === w.filter) && (!q || n.at.toString(16).startsWith(q) || (q.includes(':') && (n.mac ?? '').includes(q))); };

function parents(nodes, self) {
  const has = new Set(nodes.map((n) => n.at)), up = new Map();
  for (const n of nodes) { const p = n.path?.length > 1 ? n.path.at(-2) : direct(n) ? self : n.via; up.set(n.at, has.has(p) ? p : self); }
  // A route table can be half updated; a loop must not hang the screen.
  for (const n of nodes) { const seen = new Set(); let at = n.at; while (at !== self && !seen.has(at)) { seen.add(at); at = up.get(at); } if (at !== self) up.set(n.at, self); }
  return up;
}

/** Drawn like a metro map: a node sits in line with its first relay child, the others branch off below. */
function map() {
  const all = ses.nodes, self = ses.modem.shortAddress, on = all.filter((n) => n.reachable), off = all.filter((n) => !n.reachable), up = parents(on, self), kids = new Map();
  for (const n of on) { const p = up.get(n.at); (kids.get(p) ?? kids.set(p, []).get(p)).push(n.at); }
  const W = 194, H = 52, X = 40, trunk = kids.get(self) ?? [], gap = trunk.length > 1 ? Math.min(10, 60 / (trunk.length - 1)) : 0, at = new Map(); let rows = 0, deep = 0;
  const place = (id, d) => { deep = Math.max(deep, d); const k = kids.get(id) ?? [], y = rows; if (!k.length) rows++; for (const c of k) place(c, d + 1); at.set(id, { x: X + d * W, y: 48 + y * H }); };
  place(self, 0);
  const look = { PLC: ['var(--map1)', 'solid'], RF: ['var(--map3)', 'dashed'], Unknown: ['var(--dim)', 'dotted'], '': ['var(--map1)', 'solid'] };
  const box = (l, t, w, h, css, dim) => `<div aria-hidden="true" style="left:${l}px;top:${t}px;width:${w}px;height:${h}px;${css}${dim ? ';opacity:.18' : ''}"></div>`;
  const stop = (n, p, color) => { const h = health(n), c = h.kind === 'good' ? color : h.kind === 'weak' ? 'var(--amber)' : 'var(--red)'; return `<button type="button" class="halt" data-key="m${n.at}" data-a="node" data-at="${n.at}" aria-pressed="${ui.nw.node === n.at}" style="left:${p.x - 15}px;top:${p.y - 34}px${shown(n) ? '' : ';opacity:.25'}"><span>${hex4(n.at)}${medium(n) ? ` <small>${medium(n)}</small>` : ''}${h.kind === 'good' ? '' : ' ' + h.word}</span><i style="border-color:${c}${h.kind !== 'good' && ui.nw.node !== n.at ? `;background:${c}` : ''}"></i></button>`; };
  let lines = '', stops = '';
  for (const n of on) {
    const c = at.get(n.at), p = at.get(up.get(n.at)), i = trunk.indexOf(n.at), [color, style] = look[medium(n)], dim = !shown(n), w = `6px ${style} ${color}`;
    if (c.y === p.y) lines += box(p.x, p.y - 3, c.x - p.x, 0, `border-top:${w}`, dim);
    else if (up.get(n.at) === self) {
      const y = p.y + i * gap, x = p.x + 92 - i * gap;
      lines += box(p.x, y - 3, x - p.x + 6, 26, `border-top:${w};border-right:${w};border-radius:0 16px 0 0`, dim) + box(x, y + 18, c.x - x, c.y - y - 15, `border-left:${w};border-bottom:${w};border-radius:0 0 0 16px`, dim);
    } else {
      // Several nodes share the upright, so it stays neutral; the stretch to each node shows what carries it.
      lines = box(p.x + 92, p.y, 0, c.y - p.y + 1, 'border-left:3px solid var(--edge)', dim) + lines + box(p.x + 92, c.y - 3, c.x - p.x - 92, 0, `border-top:${w}`, dim);
    }
    stops += stop(n, c, color);
  }
  let height = 48 + Math.max(1, rows) * H; const perRow = Math.max(1, deep);
  off.forEach((n, i) => { stops += stop(n, { x: X + (i % perRow) * W, y: height + 24 + Math.floor(i / perRow) * H }, 'var(--red)'); });
  if (off.length) height += 24 + Math.ceil(off.length / perRow) * H;
  const used = ['PLC', 'RF', 'Unknown'].filter((k) => on.some((n) => medium(n) === k));
  return `${used.length ? `<p class="legend">${used.map((k) => `<span><i aria-hidden="true" style="border-top:4px ${look[k][1]} ${look[k][0]}"></i>${{ PLC: 'Power line (PLC)', RF: 'Radio (RF)', Unknown: 'Not known, use Find path' }[k]}</span>`).join('')}</p>` : ''}<div class="scroll" id="map"><div class="map" style="width:${X + Math.max(1, deep) * W + 170}px;height:${height}px">${lines}<div class="root" style="height:${36 + Math.max(0, trunk.length - 1) * gap}px"></div><span class="rootn">This modem</span>${stops}</div></div>`;
}

function table() {
  const w = ui.nw, key = { id: (n) => n.at, link: (n) => health(n).kind === 'silent' ? -1 : n.lqi ?? 999, via: (n) => -(n.hops ?? (direct(n) ? 1 : 2)), ms: (n) => n.ms == null ? 1 : -n.ms }[w.sort], hy = ses.modem.hybrid;
  const list = ses.nodes.filter(shown).sort((a, b) => key(a) - key(b) || a.at - b.at), th = (id, t, dir, width) => `<th scope="col" style="width:${width}" aria-sort="${w.sort === id ? dir : 'none'}"><button type="button" data-a="sort" data-to="${id}">${t}${w.sort === id ? (dir === 'ascending' ? ' ↑' : ' ↓') : ''}</button></th>`;
  return `<div class="scroll" id="table"><table style="min-width:${hy ? 760 : 680}px"><thead><tr>${th('id', 'Node', 'ascending', '13%')}${th('link', 'Link', 'ascending', '26%')}${hy ? '<th scope="col" style="width:11%">PLC / RF</th>' : ''}${th('via', 'Through', 'descending', '15%')}<th scope="col" style="width:12%">Pings</th>${th('ms', 'Last', 'descending', '12%')}<th scope="col" style="width:19%">MAC address</th></tr></thead><tbody>${list.map((n) => { const h = health(n); return `<tr data-key="n${n.at}" class="${n.at === w.node ? 'on' : ''}"><th scope="row"><button type="button" class="rowb mono" data-a="node" data-at="${n.at}" aria-pressed="${n.at === w.node}">${hex4(n.at)}</button></th><td><div class="link ${h.cls}">${n.lqi == null ? '' : `<i aria-hidden="true"><b style="width:${Math.min(100, Math.round(n.lqi / 160 * 100))}%"></b></i><span class="mono small">${n.lqi}</span>`}<span>${h.word}</span></div></td>${hy ? `<td class="${medium(n) === 'Unknown' ? 'dim' : ''}">${medium(n)}</td>` : ''}<td class="mono soft">${!n.reachable ? '' : direct(n) ? 'Direct' : hex4(n.via)}</td><td class="soft">${n.sent ? `${n.answered} of ${n.sent}` : ''}</td><td class="mono soft">${n.ms != null ? n.ms + ' ms' : ''}</td><td class="mono small dim" style="white-space:nowrap">${esc(n.mac ?? 'Not known yet')}</td></tr>`; }).join('')}</tbody></table>${list.length ? '' : '<p class="idle dim">No node matches. Clear the search or choose All.</p>'}</div>`;
}

const line = (a) => `<span class="mono dim">${a.time}</span> &nbsp;<span class="${a.attention ? 'warn' : 'soft'}">${esc(a.text)}</span>`;
const activity = () => { const a = ses.activity; return a.length ? `<div class="acts">${ui.nw.log ? `<ul aria-label="Activity" id="acts">${a.map((x) => `<li><span class="mono dim">${x.time}</span><span class="wrap ${x.attention ? 'warn' : 'soft'}">${esc(x.text)}</span></li>`).join('')}</ul>` : ''}<div><span class="last">${ui.nw.log ? '' : line(a[0])}</span><button type="button" class="text" data-a="log" aria-expanded="${ui.nw.log}">${ui.nw.log ? 'Hide activity' : 'Show activity'}</button></div></div>` : ''; };

/** The way to a node with PLC or RF on each hop, as far as the modem has said. */
function way(n) {
  if (!n.reachable) return 'No path known';
  const self = ses.modem.shortAddress, arrow = (r) => !ses.modem.hybrid || r == null ? ' → ' : ` –${by(r)}→ `;
  if (n.path) return n.path.map((a, i) => (i ? arrow(i === 1 ? n.radio : n.pathRadio?.[i - 1]) : '') + hex4(a)).join('');
  return direct(n) ? hex4(self) + arrow(n.radio) + hex4(n.at) : `${hex4(self)}${arrow(n.radio)}${hex4(n.via)} → … → ${hex4(n.at)}`;
}

function network() {
  const m = ses.modem, nodes = ses.nodes, w = ui.nw;
  if (m.status !== 4) {
    const t = { 0: ['This modem has not started', 'It restarted and waits for its settings.'], 1: ['This modem is not in a network yet', 'It is ready. Start a network with it, or let it join one.'], 2: ['Looking for a network', 'The modem is scanning the power line by itself. It joins when a coordinator answers.'], 3: ['Joining a network', 'This can take a minute or two.'] }[m.status] ?? ['Waiting for the modem', 'It has not reported its state yet.'];
    return `<main id="s-state" class="one"><div class="empty" style="flex:1 1 auto"><h1>${t[0]}</h1><p class="soft">${t[1]}</p>${btn('Set up this modem', 'go', { data: 'data-to="Setup"', cls: 'primary' })}</div>${activity()}</main>`;
  }
  const coord = m.role === 'coordinator';
  if (!nodes.length) return `<main id="s-none" class="one"><div class="empty" style="flex:1 1 auto"><h1>No nodes yet</h1><p class="soft">${coord ? 'They appear here when they join. Switch on a node with the same band and join key.' : 'They appear here when they join or send something.'}</p></div>${activity()}</main>`;
  if (!nodes.some((n) => n.at === w.node)) { w.node = nodes[0].at; w.remove = false; }
  const n = nodes.find((x) => x.at === w.node), h = health(n), kinds = nodes.map((x) => health(x).kind), count = (k) => kinds.filter((x) => x === k).length, isMap = set.view === 'Map', x = expert(), bytes = new TextEncoder().encode(ui.msg.text).length;
  const k = 'n' + n.at, talk = ses.talk.filter((t) => t.at === n.at || t.at === 0xffff);
  return `<main id="s-Network"><section class="left" aria-label="Nodes"><div class="bar"><h1>${plural(nodes.length, 'node')}</h1>${seg('View', 'view', isMap ? 'Map' : 'Table', [['Table', 'Table'], ['Map', 'Map']])}${find('nq', 'Find address', 'nw.q')}${chip('only', 'all', w.filter, 'All ' + nodes.length)}${chip('only', 'weak', w.filter, 'Weak ' + count('weak'))}${chip('only', 'silent', w.filter, 'No answer ' + count('silent'))}${m.hybrid ? ['PLC', 'RF'].map((t) => chip('only', t, w.filter, `${t} ${nodes.filter((x) => medium(x) === t).length}`)).join('') : ''}<span role="status" class="${(ui.note.rm ?? ui.note.all)?.bad ? 'bad' : 'soft'}">${esc((ui.note.rm ?? ui.note.all)?.text ?? '')}</span>${btn(ui.busy.all ? 'Pinging…' : 'Ping all', 'pingAll', { cls: 'right', off: ui.busy.all })}</div>
${isMap ? map() : table()}${activity()}</section>
<section class="side" aria-label="Node ${hex4(n.at)}"><div class="who col"><div class="row spread"><h2>${hex4(n.at)}</h2><span class="${h.cls}" style="font-weight:600">${h.word}${n.lqi == null ? '' : ' ' + n.lqi}</span></div>
<p class="mono soft wrap">${way(n)}</p>${m.hybrid && direct(n) && n.lineLqi != null && n.radioLqi != null ? `<p class="soft">Heard over both: PLC ${n.lineLqi}${n.radio === false ? ' (in use)' : ''}, RF ${n.radioLqi}${n.radio ? ' (in use)' : ''}</p>` : ''}${m.hybrid && n.reachable && medium(n) === 'Unknown' && !direct(n) ? '<p class="dim">Use Find path to see whether PLC or RF carries each hop.</p>' : ''}${x ? `<p class="mono small dim wrap">${esc(n.mac ?? 'MAC address not known yet')}<br>${esc(n.ip)}</p>` : ''}
<div class="row">${btn('Ping', 'ping', { cls: 'primary grow', off: ui.busy[k] })}${btn('Find path', 'path', { cls: 'grow', off: ui.busy[k] })}${coord ? btn(w.remove ? 'Click again to remove' : 'Remove', 'remove', { cls: 'grow', off: ui.busy.rm }) : ''}</div>${note(k, '', 'Waiting for an answer, up to 20 s.')}</div>
<div class="talk" id="talk" data-last="${n.at}:${talk.at(-1)?.n ?? 0}">${talk.length ? talk.map((t) => `<div class="say ${t.sent ? 'me' : ''}" data-key="t${t.n}"><small>${t.time}${t.at === 0xffff ? ', to all nodes' : ''}</small>${esc(t.text)}${t.failed ? '<small class="bad">Not sent</small>' : ''}</div>`).join('') : '<p class="dim">Nothing sent to this node yet.</p>'}</div>
<form class="send" data-s="send">${check('msg.all', 'Send to all nodes')}${x ? `${input('sp', 'From port', 'msg.from')}${input('dp', 'To port', 'msg.to')}${check('msg.hex', 'These are hex bytes')}` : ''}${((l) => `<input id="msg" class="in" data-m="msg.text" value="${esc(ui.msg.text)}" aria-label="${l}" placeholder="${l}" autocomplete="off">`)(ui.msg.all ? 'Message to all nodes' : 'Message to ' + hex4(n.at))}${submit('Send', { cls: 'primary', off: ui.busy.sd || !ui.msg.text })}${ui.note.sd?.bad ? `<p class="bad" role="alert" style="flex:1 1 100%">${esc(ui.note.sd.text)}</p>` : ''}${bytes > 1232 && !(x && ui.msg.hex) ? `<p class="bad" style="flex:1 1 100%">${bytes} bytes. The most is 1232.</p>` : ''}</form></section></main>`;
}

// ---- set up -----------------------------------------------------------------------------------------------------------
function setup() {
  const s = ui.su; if (!s) return '<main class="one"></main>';
  const coord = s.role === 'coordinator', running = ses.setup.running, done = ses.setup.steps, steps = done.length ? done : ui.plan ?? [], x = expert();
  return `<main id="s-Setup"><section class="form" aria-label="Choices"><h1>Set up this modem</h1>
${radios('What is this modem?', 'su.role', [['coordinator', 'Coordinator', 'Runs the network. One per network.'], ['node', 'Node', 'Joins a network that already exists.']])}
${radios('Frequency band', 'su.band', [['FCC', 'FCC', '155 to 488 kHz'], ['CENELEC-A', 'CENELEC-A', '36 to 91 kHz'], ['ARIB', 'ARIB', '155 to 403 kHz']])}
${coord ? '' : radios('Which network should it join?', 'su.any', [['true', 'Any it can find', 'Takes the first one that accepts it.'], ['false', 'One network only', 'Ignores every other network.']])}
${coord || s.any === 'false' ? `<div style="max-width:320px">${input('pan', 'Network ID (PAN), 4 hex digits', 'su.panHex', { attr: 'maxlength="4"' })}<p class="dim" style="margin-top:6px">Must match on every modem in the network.</p></div>` : ''}
${coord ? radios('Network key', 'su.key', [['seed', 'From a seed', 'The coordinator can restart and nodes stay joined.'], ['random', 'Random each start', 'Every node joins again after a restart.']]) + (s.key === 'seed' ? `<div style="max-width:320px">${input('seed', 'Seed, 8 hex digits', 'su.seed', { attr: 'maxlength="8"' })}</div>` : '') : ''}
${x ? `<div class="row end" style="max-width:720px">${input('pwr', 'Power back-off, 4 to −30 dB', 'su.power', { attr: 'type="number" min="-30" max="4"' })}${select('mod', 'Starting modulation', 'su.modulation', ['ROBO', 'DBPSK', 'DQPSK', 'D8PSK', '16QAM', 'Super ROBO'].map((t, i) => [i, t]))}${check('su.adapt', 'Adapt modulation to the line')}</div>` : ''}</section>
<section class="side pad" aria-label="Start"><h2>${done.length ? 'Progress' : 'What will happen'}</h2><ol class="plan">${steps.map((t) => `<li><div class="row spread"><span class="${t.state ? 'strong' : ''}">${esc(t.name)}</span><span class="${t.state === 'failed' ? 'bad' : 'soft'}">${{ done: 'Done', working: 'Working', failed: 'Failed' }[t.state] ?? ''}</span></div>${t.note ? `<span class="${t.state === 'failed' ? 'bad' : 'soft'}">${esc(t.note)}</span>` : ''}${x && t.hex ? `<code>${t.hex}</code>` : ''}</li>`).join('')}</ol>
<div class="col" style="margin-top:auto">${ui.planError ? `<p class="bad" role="alert">${esc(ui.planError)}</p>` : note('su', (ses.modem.status === 4 ? 'Starting again drops the network this modem is in now. ' : '') + 'Register values are kept. Nothing is written to flash.')}${btn(running ? 'Starting…' : coord ? 'Start as coordinator' : 'Start as node', 'setup', { cls: 'primary big', off: running || !!ui.planError })}</div></section></main>`;
}

// ---- registers --------------------------------------------------------------------------------------------------------
const differs = (r) => r.editable && r.value != null && r.value !== r.def;
const fits = (r, t) => /^\d+$/.test(t) && Number(t) >= r.min && Number(t) <= r.max && (!r.only || r.only.includes(Number(t)));
const picked = () => ui.rg.list?.find((r) => r.name === ui.rg.pick);
const pick = (r) => { Object.assign(ui.rg, { pick: r.name, draft: r.text }); ui.note.wr = null; };
const inGroup = (g) => ui.rg.list.filter((r) => g === 'All' || (g === 'Not default' ? differs(r) : r.group === g));
const write = (value) => { const r = picked(); run('wr', async () => { const v = await call('write', { name: r.name, value }); ui.rg.list = ui.rg.list.map((x) => x.name === v.name ? v : x); ui.rg.draft = v.text; ui.rg.kept = v.name; }, `${r.what} is now ${value}${r.unit ? ' ' + r.unit : ''}.`); };
const amount = (r, v) => esc(v) + (r.unit && v !== '' ? ' ' + esc(r.unit) : '');
function registers() {
  const g = ui.rg, all = g.list, x = expert();
  if (!all) return `<main id="s-load" class="one"><div class="empty"><h1>Registers</h1>${note('rg', 'Reading the registers.')}${ui.note.rg?.bad ? btn('Try again', 'readAll') : ''}</div></main>`;
  const groups = ['Not default', 'All', ...new Set(all.map((r) => r.group))], q = g.q.trim().toLowerCase(), r = picked() ?? all[0], ok = fits(r, g.draft);
  const rows = all.filter((z) => q ? `${z.what} ${z.why} ${z.name} ${z.id}`.toLowerCase().includes(q) : inGroup(g.group).includes(z) || (g.group === 'Not default' && z.name === g.kept));
  return `<main id="s-Registers"><section class="left" aria-label="Registers"><div class="bar"><h1>${all.length} registers</h1>${find('rq', 'Search by meaning, name or ID', 'rg.q').replace('find"', 'find" style="max-width:340px"')}${note('rg')}<div class="row right">${btn('Read again', 'readAll', { off: ui.busy.rg })}${btn('Save as CSV', 'csv')}</div></div>
<div class="split"><nav class="groups" aria-label="Groups">${groups.map((n) => `<button type="button" data-a="group" data-to="${n}" aria-pressed="${!q && g.group === n}"><span>${n}</span><span class="dim">${inGroup(n).length}</span></button>`).join('')}</nav>
<div class="scroll" id="regs"><table style="min-width:520px"><thead><tr><th scope="col" style="width:50%">Setting</th><th scope="col" style="width:27%">Value now</th><th scope="col" style="width:23%">Default</th></tr></thead><tbody>${rows.map((z) => `<tr data-key="r${z.name}" class="${z.name === r.name ? 'on' : ''}"><th scope="row"><button type="button" class="rowb" style="font-weight:500" data-a="reg" data-name="${z.name}" aria-pressed="${z.name === r.name}">${esc(z.what)}</button></th><td class="wrap ${z.error ? 'dim' : differs(z) ? 'mono warn' : 'mono'}" ${differs(z) ? 'style="font-weight:600"' : ''}>${z.error ? 'Not readable' : amount(z, z.text)}</td><td class="mono dim">${z.editable ? amount(z, z.def ?? '') : 'Read only'}</td></tr>`).join('')}</tbody></table>${rows.length ? '' : `<p class="idle dim">${q ? 'Nothing matches. Try part of a name, such as join or retry.' : 'Everything is at its default.'}</p>`}</div></div></section>
<section class="side pad" aria-label="Selected register"><div><h2 style="font-size:22px;line-height:28px">${esc(r.what)}</h2><p class="soft" style="margin-top:8px">${esc(r.why)}</p></div>
${r.error ? `<p class="warn">${esc(r.error)}</p>` : r.editable ? `<form class="col" data-s="save">${input('draft', 'New value, ' + esc(r.range), 'rg.draft', { attr: 'inputmode="numeric"' }).replace('class="in"', 'class="in value"')}${ok ? '' : `<p class="bad">Enter a whole number, ${esc(r.range)}.</p>`}<div class="row">${submit('Save', { cls: 'primary grow', off: ui.busy.wr || !ok })}${differs(r) ? btn('Use default ' + r.def, 'toDefault', { cls: 'grow', off: ui.busy.wr }) : ''}</div></form>` : `<p class="mono strong wrap" style="font-size:20px;line-height:28px">${amount(r, r.text)}</p><p class="soft">This one can only be read.</p>`}
${note('wr')}<p class="dim">Changes last until the modem restarts.</p>
${x ? `<div class="cut mono small soft wrap">${esc(r.name)}<br>${r.mac ? 'MAC' : '6LoWPAN'} ${r.id}${r.raw ? '<br>Bytes ' + r.raw : ''}</div><form class="cut col" data-s="readAny" style="margin-top:auto"><h3>Read any register by ID</h3><div class="row end">${select('rl', 'Layer', 'rg.mac', [['false', '6LoWPAN'], ['true', 'MAC']])}${input('ri', 'ID, hex', 'rg.reg')}${input('rx', 'Index', 'rg.index', { attr: 'inputmode="numeric"' })}${submit('Read', { off: ui.busy.any })}</div><div class="mono small">${note('any')}</div></form>` : ''}</section></main>`;
}

// ---- firmware ---------------------------------------------------------------------------------------------------------
const joined = (a) => a.length < 2 ? a.join('') : a.slice(0, -1).join(', ') + ' and ' + a.at(-1);
function firmware() {
  const u = ui.up, f = u.found, p = u.plan, up = ses.update, running = up?.running, m = ses.modem, slots = ui.fw?.slots;
  const now = (k) => slots ? [...new Set(slots.filter((s) => s.image === k && s.running).map((s) => s.version))].join(' or ') || '?' : k === 'MAC' ? m.macVersion : m.phyVersion, held = (k) => ui.fw?.settings?.find((s) => s.kind === k);
  const image = (kind, key) => {
    const list = f ? f.images.filter((i) => i.kind === kind) : [], got = list.find((i) => i.path === u[key]), twins = (i) => list.filter((z) => z.version === i.version && z.name === i.name).length > 1, same = p?.images.find((i) => i.kind === kind && !i.send);
    return `<tr><th scope="row" class="strong">${kind}</th><td class="mono">${esc(now(kind))}</td><td><select class="in" id="up-${key}" aria-label="${kind} to write" data-m="up.${key}" ${running || !list.length ? 'disabled' : ''}>${options([['', f && !list.length ? `No ${kind} file here` : 'No change'], ...list.map((i) => [i.path, `${i.version} (${i.name})${twins(i) && i.place ? `, in ${i.place}` : ''}`])], u[key])}</select>${got ? `<small class="dim wrap">${same ? 'Already on the modem. ' : ''}${got.place ? 'From ' + esc(got.place) : ''}</small>` : ''}</td></tr>`;
  };
  const settings = (kind, key, title) => {
    const list = f ? f.settings.filter((i) => i.kind === kind) : [], h = held(kind), got = p?.settings.find((s) => s.kind === kind);
    return `<tr><th scope="row" class="strong">${title}</th><td>${h ? esc(h.short) : ''}${h && expert() && h.filled ? `<small class="dim">${h.contents.map(esc).join('<br>')}${h.written ? `<br>Written ${h.written}` : ''}</small>` : ''}</td><td><select class="in" id="up-${key}" aria-label="${kind} to write" data-m="up.${key}" ${running || !list.length ? 'disabled' : ''}>${options([['', f && !list.length ? `No ${kind} file here` : 'No change'], ...list.map((i) => [i.path, `${i.does} (${i.name})${list.filter((z) => z.name === i.name).length > 1 && i.place ? `, in ${i.place}` : ''}`])], u[key])}</select>${f && u[key] && f.settings.find((i) => i.path === u[key])?.place ? `<small class="dim wrap">From ${esc(f.settings.find((i) => i.path === u[key]).place)}</small>` : ''}${got ? `<small class="soft">${got.same ? 'Already on the modem.' : got.contents.map(esc).join('. ') + '.'}</small>` : ''}</td></tr>`;
  };
  const what = p ? [...p.images.filter((i) => i.send).map((i) => `${i.kind} ${i.version}`), ...p.settings.filter((s) => !s.same).map((s) => 'the ' + s.kind)] : [], some = !!(u.mac || u.phy || u.pdt || u.mip), canAgain = u.again || p && (p.images.some((i) => !i.send) || p.settings.some((s) => s.same));
  const result = up && !running ? `<p role="status" class="wrap ${up.phase === 'failed' ? 'bad' : up.phase === 'stopped' ? 'warn' : 'strong'}">${{ done: 'Update finished. ', failed: 'Update failed. ', stopped: '' }[up.phase]}${esc(up.text)}</p>` : '';
  const notes = running ? `<ol class="steps">${up.steps.map((t, i) => `<li class="${i < up.step ? 'past' : i === up.step ? 'now' : ''}"><span>${esc(t)}</span><span>${i < up.step ? 'Done' : i === up.step ? 'Working' : ''}</span></li>`).join('')}</ol>`
    : `${result}${ui.fw?.locked ? '<p class="warn">The flash on this board is locked. This app never locks flash, so another tool did this.</p>' : p?.blocked ? `<p class="warn">${esc(p.blocked)}</p>` : ''}${ui.busy.up || ui.note.up ? note('up') : ''}${ui.note.fw?.bad ? note('fw') : ''}${ui.note.plan ? note('plan') : ''}${ui.note.go ? note('go') : ''}${p?.pair ? `<p class="soft">${esc(p.pair)}</p>` : ''}${(p?.warnings ?? []).map((w) => `<p class="warn wrap">${esc(w)}</p>`).join('')}${canAgain ? check('up.again', 'Write files again that the modem already has') : ''}
${f?.leftOut.length ? `<details><summary>${plural(f.leftOut.length, 'file')} left out</summary><ul class="soft wrap">${f.leftOut.map((t) => `<li>${esc(t)}</li>`).join('')}</ul></details>` : ''}
${expert() && slots ? `<details><summary>Copies in flash</summary><div style="overflow:auto"><table style="max-width:720px"><thead><tr><th>Image</th><th>Copy</th><th>Version</th><th>Written</th><th>State</th></tr></thead><tbody>${slots.map((s) => `<tr><th scope="row">${s.image}</th><td>${s.copy}</td><td class="mono">${esc(s.version)}</td><td>${s.written}</td><td>${s.running ? (slots.filter((z) => z.running && z.image === s.image).length > 1 ? 'Same number as running' : 'Running') : s.complete ? 'Spare' : 'Incomplete'}</td></tr>`).join('')}</tbody></table></div><p class="soft" style="padding-top:8px">Boot ${esc(m.bootVersion)}</p></details>` : ''}`;
  const foot = running ? `<p role="status" class="strong">${esc(up.text)}. Keep the power and cable in.${{ send: ' The modem still runs its current firmware.', settings: ' Do not cut the power now.' }[up.phase] ?? ''}</p>${up.phase === 'send' ? btn('Stop', 'stopUpdate') : ''}`
    : u.confirm ? `<p class="strong">Are the power and cable secure? They must stay in until the modem has restarted. It leaves its network.</p><div class="row">${btn('Cancel', 'back', { cls: 'big' })}${btn(ui.busy.go ? 'Starting…' : 'Write now', 'update', { cls: 'primary big', id: 'go', off: ui.busy.go })}</div>`
    : !f ? `<p class="soft">${ui.busy.up ? 'Looking for firmware files.' : 'Choose the folder with the firmware files.'}</p>${btn('Choose folder', 'browse', { cls: 'primary big', off: ui.busy.up })}`
    : ui.busy.plan ? '<p class="soft">Comparing with the modem…</p>' : `<p>${what.length ? `Writes ${joined(what)}, then restarts the modem.${p.settings.some((s) => !s.same) ? ' The old settings are saved on this computer first.' : ''}` : some && p ? 'The modem already has these files.' : 'Nothing selected to write.'}</p>${what.length && !p.blocked ? btn('Write to modem', 'ask', { cls: 'primary big' }) : ''}`;
  return `<main id="s-Firmware" class="one"><div class="bar"><h1>Firmware</h1><span class="mono soft wrap">${esc(u.folder || 'No folder chosen')}</span>${btn(u.folder ? 'Change folder' : 'Choose folder', 'browse', { off: running })}${u.folder ? btn('Read again', 'rescan', { cls: 'right', off: running || ui.busy.up || ui.busy.fw }) : ''}</div>
<div class="scroll" id="fw"><table class="parts" style="min-width:760px"><thead><tr><th scope="col" style="width:14%">Part</th><th scope="col" style="width:32%">On the modem now</th><th scope="col" style="width:54%">Write</th></tr></thead><tbody>${image('MAC', 'mac')}${image('PHY', 'phy')}${settings('PDT', 'pdt', 'PDT, defaults')}${settings('MIP', 'mip', 'MIP, startup')}</tbody></table><div class="notes">${notes}</div></div>
<div class="foot">${running ? `<progress max="${up.total}" value="${up.sent}" aria-label="Update progress"></progress>` : ''}<div>${foot}</div></div></main>`;
}

// ---- console ----------------------------------------------------------------------------------------------------------
const bytesOf = (parts, hex) => `<div class="bytes">${parts.map((p) => `<div class="${p.kind}"><span>${esc(p.label)}</span><b>${esc(p.value)}</b>${hex ? `<code>${p.hex}</code>` : ''}</div>`).join('')}</div>`;
function consoleScreen() {
  const c = ui.co, q = c.q.trim().toLowerCase(), all = c.log.filter((e) => (c.routine || !e.routine) && (c.filter === 'all' || (c.filter === 'sent') === e.sent) && (!q || `${e.name} ${e.sum} ${e.hex}`.toLowerCase().includes(q))), rows = all.slice(-200).reverse(), s = c.sel;
  const reply = c.reply?.parts.filter((x) => x.kind === 'body') ?? [];
  return `<main id="s-Console"><section class="left" aria-label="Messages"><div class="bar"><h1>Console</h1>${chip('filter', 'all', c.filter, 'All')}${chip('filter', 'sent', c.filter, 'Sent')}${chip('filter', 'received', c.filter, 'Received')}${find('cq', 'Name or hex', 'co.q')}${check('co.routine', 'Routine checks')}<div class="row right">${btn('Save log', 'saveLog', { off: !c.log.length })}${btn('Clear', 'clearLog', { off: !c.log.length })}</div></div>
<div class="scroll" id="log"><table style="min-width:640px"><thead><tr><th scope="col" style="width:18%">Time</th><th scope="col" style="width:14%">Direction</th><th scope="col" style="width:34%">Message</th><th scope="col" style="width:34%">In short</th></tr></thead><tbody>${rows.map((e) => `<tr data-key="e${e.n}" class="${s?.n === e.n ? 'on' : ''}"><td class="mono small dim">${e.time}</td><td style="color:var(${e.sent ? '--accent' : '--text'})">${e.sent ? 'Sent' : 'Received'}</td><th scope="row"><button type="button" class="rowb" style="padding-left:9px;font-weight:500" data-a="pickLog" data-n="${e.n}">${esc(e.name)}</button></th><td class="wrap soft">${esc(e.sum)}</td></tr>`).join('')}</tbody></table>${rows.length ? '' : '<p class="idle dim">No messages match.</p>'}${all.length > 200 ? `<p class="idle dim">Showing the latest 200 of ${all.length}. Save the log to see them all.</p>` : ''}</div></section>
<section class="side" aria-label="Send and read"><form class="who col" data-s="raw">${select('cmd', 'Send a message', 'co.cmd', [['14', 'Get System Info (0x14)'], ['46', 'Modem Status (0x46)'], ['18', 'Get Device Configuration (0x18)'], ['1f', 'Get Extended System Info (0x1f)'], ['other', 'Other, by message ID']])}${c.cmd === 'other' ? `<div class="row end">${input('mid', 'Message ID', 'co.mid', { attr: 'maxlength="4"' })}${input('bh', 'Body, hex bytes', 'co.body', { cls: 'wide' })}</div>` : ''}
<div class="row" style="flex-wrap:nowrap">${submit('Send', { cls: 'primary', off: !!c.outError || ui.busy.raw || !live() })}<span class="mono small wrap ${c.outError ? 'bad' : 'dim'}">${esc(c.out)}</span></div>
${ui.busy.raw ? '<p role="status" class="soft">Waiting for the reply…</p>' : ui.note.raw ? note('raw') : c.reply === null ? '<p role="status" class="warn">Sent, but the modem did not reply.</p>' : c.reply ? `<div role="status"><p class="strong" style="margin-bottom:6px">Reply: ${esc(c.reply.name)}</p>${reply.length ? bytesOf(reply) : `<p class="soft">${esc(c.reply.sum)}</p>`}</div>` : ''}</form>
<div style="padding:16px 20px">${s ? `<h3>${esc(s.name)}, byte by byte</h3><p class="dim" style="margin:2px 0 10px">${s.sent ? 'Sent' : 'Received'}, ${s.hex.split(' ').length} bytes</p>${bytesOf(c.parts, true)}` : '<p class="dim">Pick a message to see its bytes.</p>'}</div></section></main>`;
}

// ---- whole page -------------------------------------------------------------------------------------------------------
const screens = { Network: network, Setup: setup, Firmware: firmware, Registers: registers, Console: consoleScreen };
function page() {
  if (!ses) return '<p class="idle">Starting…</p>';
  const l = ses.link, body = live() || (ui.screen === 'Console' && l.state !== 'idle') ? screens[ui.screen]() : l.state === 'idle' ? `<main id="s-idle" class="one"><div class="empty"><h1>No modem connected</h1><p class="soft">Connect over a serial cable, or over TCP through your DCU.</p>${btn('Connect', 'link', { cls: 'primary' })}</div></main>`
    : `<main id="s-wait" class="one"><div class="empty"><h1>${l.state === 'lost' ? 'The link dropped' : 'Connecting'}</h1><p class="soft">${l.state === 'lost' ? `Trying ${esc(l.label)} again every few seconds. ${esc(l.errorTitle ?? '')} ${esc(l.errorText ?? '')}` : esc(l.label)}</p></div></main>`;
  return `${online ? '' : '<p class="stopped">The app has stopped. Start it again to carry on.</p>'}${top()}${body}${ui.dialog === 'link' ? linkPopup() : ui.dialog === 'folder' ? folderPopup() : ''}`;
}
let queued = false, dialogShown = '', wantFocus = '', lastTalk = '';
function render() {
  if (queued) return; queued = true;
  // A covered or hidden window gets no animation frames, so a timer makes sure the content is right anyway.
  requestAnimationFrame(draw); setTimeout(draw, 100);
}
function draw() {
  if (!queued) return; queued = false;
  if (set) document.documentElement.dataset.theme = set.theme.toLowerCase();
  patch(document.getElementById('app'), page());
  if (wantFocus) { const f = document.getElementById(wantFocus); wantFocus = ''; f?.focus(); f?.select?.(); }
  if (ui.dialog !== dialogShown) { dialogShown = ui.dialog; if (ui.dialog) document.querySelector('.dialog select, .dialog input')?.focus(); }
  // A new message, or another node: show the latest message.
  const t = document.getElementById('talk'); if (t && t.dataset.last !== lastTalk) { lastTalk = t.dataset.last; t.scrollTop = t.scrollHeight; }
}
open(); render();
