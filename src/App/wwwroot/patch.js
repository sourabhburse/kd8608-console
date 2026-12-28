/** Text that may come from a modem, a file or a person, made safe for HTML. */
export const esc = (v) => String(v ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

/** Makes `root` look like `html` while keeping elements that are already there, so focus, the caret and scrolling survive. */
export function patch(root, html) {
  const t = document.createElement('template'); t.innerHTML = html;
  children(root, t.content);
}

const key = (n) => n.nodeType === 1 ? n.id || n.dataset.key || null : null;
const same = (a, b) => a.nodeType === b.nodeType && a.nodeName === b.nodeName && key(a) === key(b);

function children(old, want) {
  const keyed = new Map();
  for (const c of old.childNodes) if (key(c)) keyed.set(key(c), c);
  let at = old.firstChild;
  for (const w of [...want.childNodes]) {
    const k = key(w), hit = k ? keyed.get(k) : null;
    if (hit && same(hit, w)) { if (hit !== at) old.insertBefore(hit, at); else at = at.nextSibling; one(hit, w); }
    else if (at && !key(at) && same(at, w)) { const next = at.nextSibling; one(at, w); at = next; }
    else old.insertBefore(w, at);
  }
  while (at) { const next = at.nextSibling; at.remove(); at = next; }
}

function one(a, b) {
  if (a.nodeType !== 1) { if (a.nodeValue !== b.nodeValue) a.nodeValue = b.nodeValue; return; }
  for (const { name } of [...a.attributes]) if (!b.hasAttribute(name) && !(name === 'open' && a.nodeName === 'DETAILS')) a.removeAttribute(name);
  for (const { name, value } of b.attributes) if (a.getAttribute(name) !== value) a.setAttribute(name, value);
  if (a.nodeName === 'TEXTAREA') { if (a.value !== b.textContent) a.value = b.textContent; return; }
  children(a, b);
  if (a.nodeName === 'INPUT') {
    if (a.type === 'checkbox' || a.type === 'radio') { if (a.checked !== b.hasAttribute('checked')) a.checked = b.hasAttribute('checked'); }
    else if (a.value !== (b.getAttribute('value') ?? '')) a.value = b.getAttribute('value') ?? '';
  }
  if (a.nodeName === 'SELECT') { const v = [...b.options].find((o) => o.hasAttribute('selected'))?.value; if (v !== undefined && a.value !== v) a.value = v; }
}
