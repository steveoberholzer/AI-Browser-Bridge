// AI Browser Bridge in-page agent. Injected at document creation in every frame.
// The API object is frozen and non-configurable so later page scripts cannot replace it, but this code still runs in
// the page's world: page scripts can call it or tamper with DOM prototypes. Everything it returns is treated as
// untrusted data by the host. It never receives or exposes bridge credentials.
(() => {
  'use strict';
  if (window.__aibb) return;

  const SENSITIVE_RX = /(pass(word|code)?|pwd|secret|token|api[-_ ]?key|otp|mfa|totp|2fa|one[-_ ]?time|verification|cvv|cvc|card[-_ ]?(number|no)|cc[-_]?(num|number)|iban|pin\b|ssn|tfn|tax[-_ ]?file)/i;
  const INTERACTIVE_ROLES = new Set(['button','link','checkbox','radio','switch','tab','menuitem','menuitemcheckbox','menuitemradio','option','combobox','textbox','searchbox','slider','spinbutton','treeitem','listbox']);
  const AUTH_URL_RX = /(\/login|\/signin|\/sign-in|\/oauth|\/saml|\/mfa|\/authorize)/i;

  let generation = 0;
  let refs = new Map();          // "g{gen}:e{n}" -> WeakRef(element)
  let elementRefs = new WeakMap();
  let counter = 0;
  let lastMutation = Date.now();
  let recording = false;

  try {
    new MutationObserver(() => { lastMutation = Date.now(); })
      .observe(document, { subtree: true, childList: true, attributes: true, characterData: true });
  } catch (_) { }

  function setGeneration(g) {
    if (g !== generation) { generation = g; refs = new Map(); elementRefs = new WeakMap(); counter = 0; }
  }

  function refFor(el) {
    let r = elementRefs.get(el);
    if (!r) { r = 'g' + generation + ':e' + (++counter); elementRefs.set(el, r); refs.set(r, new WeakRef(el)); }
    return r;
  }

  const clean = (s, max) => {
    if (s == null) return null;
    s = String(s).replace(/\s+/g, ' ').trim();
    if (!s) return null;
    return s.length > (max || 200) ? s.slice(0, max || 200) + '…' : s;
  };

  function implicitRole(el) {
    const tag = el.tagName.toLowerCase();
    const type = (el.getAttribute('type') || '').toLowerCase();
    switch (tag) {
      case 'a': return el.hasAttribute('href') ? 'link' : null;
      case 'button': return 'button';
      case 'select': return el.multiple ? 'listbox' : 'combobox';
      case 'textarea': return 'textbox';
      case 'summary': return 'button';
      case 'option': return 'option';
      case 'input':
        if (['button', 'submit', 'reset', 'image'].includes(type)) return 'button';
        if (type === 'checkbox') return 'checkbox';
        if (type === 'radio') return 'radio';
        if (type === 'range') return 'slider';
        if (type === 'number') return 'spinbutton';
        if (type === 'search') return 'searchbox';
        if (type === 'hidden') return null;
        return 'textbox';
      default:
        if (el.isContentEditable) return 'textbox';
        return null;
    }
  }

  const roleOf = el => (el.getAttribute('role') || '').split(' ')[0].toLowerCase() || implicitRole(el);

  function rootOf(el) { const r = el.getRootNode(); return r && r.getElementById ? r : document; }

  function labelText(el) {
    const parts = [];
    if (el.id) {
      try {
        const root = rootOf(el);
        const lab = root.querySelector('label[for="' + CSS.escape(el.id) + '"]');
        if (lab) parts.push(lab.innerText || lab.textContent);
      } catch (_) { }
    }
    const wrap = el.closest && el.closest('label');
    if (wrap) {
      const clone = wrap.cloneNode(true);
      clone.querySelectorAll('input,select,textarea').forEach(n => n.remove());
      parts.push(clone.textContent);
    }
    return clean(parts.join(' '));
  }

  function accessibleName(el) {
    const aria = el.getAttribute('aria-label');
    if (aria && aria.trim()) return clean(aria);
    const by = el.getAttribute('aria-labelledby');
    if (by) {
      const root = rootOf(el);
      const t = by.split(/\s+/).map(id => { const n = root.getElementById(id); return n ? n.textContent : ''; }).join(' ');
      if (t.trim()) return clean(t);
    }
    const tag = el.tagName.toLowerCase();
    if (['input', 'select', 'textarea'].includes(tag)) {
      const type = (el.getAttribute('type') || '').toLowerCase();
      if (['button', 'submit', 'reset'].includes(type)) return clean(el.value || (type === 'submit' ? 'Submit' : type));
      if (type === 'image') return clean(el.alt || el.title);
      return labelText(el) || clean(el.getAttribute('placeholder')) || clean(el.title) || clean(el.name);
    }
    if (tag === 'img') return clean(el.alt || el.title);
    const text = clean(el.innerText || el.textContent, 150);
    return text || clean(el.title) || (el.querySelector('img[alt]') ? clean(el.querySelector('img[alt]').alt) : null);
  }

  function isVisible(el) {
    if (!el.isConnected) return false;
    const rect = el.getBoundingClientRect();
    if (rect.width <= 0 && rect.height <= 0) return false;
    const style = getComputedStyle(el);
    if (style.visibility === 'hidden' || style.display === 'none' || parseFloat(style.opacity) === 0) return false;
    if (el.closest('[aria-hidden="true"]')) return false;
    return true;
  }

  function isInteractive(el) {
    const tag = el.tagName.toLowerCase();
    if (tag === 'a' && el.hasAttribute('href')) return true;
    if (['button', 'select', 'textarea', 'summary'].includes(tag)) return true;
    if (tag === 'input' && (el.getAttribute('type') || '').toLowerCase() !== 'hidden') return true;
    if (el.isContentEditable && el.getAttribute('contenteditable') !== null) return true;
    const role = (el.getAttribute('role') || '').toLowerCase();
    if (INTERACTIVE_ROLES.has(role)) return true;
    if (el.getAttribute('draggable') === 'true') return true;
    const ti = el.getAttribute('tabindex');
    return ti !== null && parseInt(ti, 10) >= 0 && !!(el.onclick || el.getAttribute('onclick'));
  }

  function sensitivity(el) {
    const tag = el.tagName.toLowerCase();
    if (tag !== 'input' && tag !== 'textarea' && !el.isContentEditable) return null;
    const type = (el.getAttribute('type') || '').toLowerCase();
    if (type === 'password') return 'password field';
    if (type === 'hidden') return 'hidden field';
    const ac = (el.getAttribute('autocomplete') || '').toLowerCase();
    if (/one-time-code|current-password|new-password|cc-/.test(ac)) return 'autocomplete=' + ac;
    if (el.closest('[data-bridge-sensitive]')) return 'operator-designated sensitive area';
    const hay = [el.name, el.id, el.getAttribute('aria-label'), el.getAttribute('placeholder'), labelText(el)].filter(Boolean).join(' ');
    if (SENSITIVE_RX.test(hay)) return 'field name suggests a secret';
    return null;
  }

  function cssPath(el) {
    if (el.id && /^[A-Za-z][\w-]*$/.test(el.id)) return '#' + el.id;
    const parts = [];
    let n = el;
    while (n && n.nodeType === 1 && parts.length < 5) {
      let p = n.tagName.toLowerCase();
      const tid = n.getAttribute('data-testid');
      if (tid) { parts.unshift(p + '[data-testid="' + tid + '"]'); break; }
      if (n.id && /^[A-Za-z][\w-]*$/.test(n.id)) { parts.unshift('#' + n.id); break; }
      const parent = n.parentElement;
      if (parent) {
        const same = Array.from(parent.children).filter(c => c.tagName === n.tagName);
        if (same.length > 1) p += ':nth-of-type(' + (same.indexOf(n) + 1) + ')';
      }
      parts.unshift(p);
      n = parent;
    }
    return parts.join(' > ');
  }

  // Walks a document / shadow root, descending into open shadow roots and same-origin frames.
  function walk(root, ctx, visit, frames) {
    const all = root.querySelectorAll('*');
    for (const el of all) {
      visit(el, ctx);
      if (el.shadowRoot) walk(el.shadowRoot, { frame: ctx.frame, frameUrl: ctx.frameUrl, shadow: true, offset: ctx.offset }, visit, frames);
      const tag = el.tagName;
      if (tag === 'IFRAME' || tag === 'FRAME') {
        const path = (ctx.frame ? ctx.frame + '/' : '') + (el.id || el.name || ('frame' + frames.length));
        let doc = null;
        try { doc = el.contentDocument; } catch (_) { doc = null; }
        const src = el.src || '';
        if (doc && doc.documentElement) {
          frames.push({ path: path, url: doc.location ? doc.location.href : src, crossOrigin: false, supported: true });
          const r = el.getBoundingClientRect();
          walk(doc, { frame: path, frameUrl: doc.location.href, shadow: false, offset: { x: ctx.offset.x + r.left, y: ctx.offset.y + r.top } }, visit, frames);
        } else {
          frames.push({ path: path, url: src, crossOrigin: true, supported: false });
        }
      }
    }
  }

  function describe(el, ctx) {
    const tag = el.tagName.toLowerCase();
    const sens = sensitivity(el);
    const d = {
      ref: refFor(el), tag: tag, role: roleOf(el), name: accessibleName(el), label: labelText(el),
      testId: el.getAttribute('data-testid') || el.getAttribute('data-test-id') || el.getAttribute('data-qa') || null,
      type: tag === 'input' ? (el.getAttribute('type') || 'text').toLowerCase() : null,
      href: tag === 'a' ? el.href : null, disabled: !!(el.disabled || el.getAttribute('aria-disabled') === 'true'),
      sensitive: !!sens, frame: ctx.frame || null, inShadowRoot: !!ctx.shadow,
    };
    if (tag === 'select') d.options = Array.from(el.options).slice(0, 50).map(o => clean(o.label || o.text, 80));
    if (!sens && ['input', 'textarea', 'select'].includes(tag) && !['checkbox', 'radio', 'button', 'submit'].includes(d.type)) d.value = clean(el.value, 200);
    if (['checkbox', 'radio'].includes(d.type)) d.value = el.checked ? 'checked' : 'unchecked';
    return d;
  }

  // Readable page text. innerText joins adjacent inline elements with no whitespace between them in the HTML
  // ("<a>Home</a><a>Form</a>" -> "HomeForm") even when CSS spaces them visually; this walker inserts a separator at
  // block boundaries, around controls and around elements with horizontal margin/padding. Same content rules as
  // innerText: hidden elements, scripts and styles are skipped; form values and shadow content are not included.
  const SKIP_TEXT_TAGS = /^(SCRIPT|STYLE|NOSCRIPT|TEMPLATE|IFRAME|OBJECT|EMBED|CANVAS|svg)$/i;
  const SPACED_TAGS = /^(A|BUTTON|LABEL|INPUT|SELECT|TEXTAREA|IMG|TD|TH|LI|DT|DD)$/;
  function readableText(root, maxChars) {
    const out = [];
    let length = 0, visited = 0;
    const tail = () => out.length ? out[out.length - 1] : '\n';
    const sep = s => { if (!/\s$/.test(tail())) out.push(s); };
    function visit(node, visible) {
      if (length > maxChars || visited > 40000) return;
      if (node.nodeType === 3) {
        if (!visible) return;
        const t = node.nodeValue.replace(/\s+/g, ' ');
        if (!t.trim()) { if (t) sep(' '); return; }
        out.push(t); length += t.length;
        return;
      }
      if (node.nodeType !== 1) return;
      visited++;
      if (SKIP_TEXT_TAGS.test(node.tagName)) return;
      const cs = getComputedStyle(node);
      if (cs.display === 'none') return;
      if (node.tagName === 'BR') { out.push('\n'); return; }
      const ownVisible = cs.visibility !== 'hidden' && cs.visibility !== 'collapse';
      const block = !cs.display.startsWith('inline') && cs.display !== 'contents';
      const spaced = !block && (SPACED_TAGS.test(node.tagName) || parseFloat(cs.marginLeft) > 0 || parseFloat(cs.marginRight) > 0
        || parseFloat(cs.paddingLeft) > 0 || parseFloat(cs.paddingRight) > 0 || cs.display === 'inline-block' || cs.display === 'inline-flex');
      if (block) out.push('\n'); else if (spaced) sep(' ');
      for (const child of node.childNodes) visit(child, ownVisible);
      if (block) out.push('\n'); else if (spaced) sep(' ');
    }
    if (root) visit(root, true);
    if (visited > 40000) return (root && root.innerText) || '';
    return out.join('').replace(/[ \t]+\n/g, '\n').replace(/\n[ \t]+/g, '\n').replace(/ {2,}/g, ' ').replace(/\n{3,}/g, '\n\n').trim();
  }

  function snapshot(gen, maxText) {
    setGeneration(gen);
    const elements = [];
    const frames = [];
    walk(document, { frame: null, frameUrl: null, shadow: false, offset: { x: 0, y: 0 } }, (el, ctx) => {
      if (elements.length >= 1500) return;
      if (isInteractive(el) && isVisible(el)) elements.push(describe(el, ctx));
    }, frames);
    let text = readableText(document.body, maxText + 1);
    const truncated = text.length > maxText;
    if (truncated) text = text.slice(0, maxText);
    const limitations = [];
    if (frames.some(f => f.crossOrigin)) limitations.push('Cross-origin frame content is not inspected or actionable.');
    if (elements.length >= 1500) limitations.push('Element list truncated at 1500 interactive elements.');
    limitations.push('Closed shadow roots, canvas and plugin content are not visible to the bridge.');
    return { url: location.href, title: document.title, text: text, textTruncated: truncated, elements: elements, frames: frames, limitations: limitations, generation: generation };
  }

  function allCandidates() {
    const list = [];
    walk(document, { frame: null, frameUrl: null, shadow: false, offset: { x: 0, y: 0 } }, (el, ctx) => list.push({ el: el, ctx: ctx }), []);
    return list;
  }

  const norm = s => (s || '').replace(/\s+/g, ' ').trim().toLowerCase();

  function find(target, gen) {
    if (target.ref) {
      const m = /^g(\d+):/.exec(target.ref);
      if (m && parseInt(m[1], 10) !== gen) return { error: 'STALE_ELEMENT', message: 'Element reference belongs to document generation ' + m[1] + '; current is ' + gen + '. Take a fresh snapshot.' };
      if (gen !== generation) return { error: 'STALE_ELEMENT', message: 'No snapshot has been taken for this document generation. Take a fresh snapshot.' };
      const wr = refs.get(target.ref);
      const el = wr && wr.deref();
      if (!el || !el.isConnected) return { error: 'STALE_ELEMENT', message: 'Element reference is no longer attached to the document (DOM replaced).' };
      const c = allCandidates().find(x => x.el === el);
      return { matches: [c || { el: el, ctx: { frame: null, shadow: false, offset: { x: 0, y: 0 } } }] };
    }
    setGeneration(gen);
    let cands = allCandidates();
    if (target.css) {
      let set;
      try { set = new Set(document.querySelectorAll(target.css)); } catch (e) { return { error: 'INVALID_REQUEST', message: 'Invalid CSS selector.' }; }
      cands = cands.filter(c => set.has(c.el));
    }
    if (target.testId) cands = cands.filter(c => [c.el.getAttribute('data-testid'), c.el.getAttribute('data-test-id'), c.el.getAttribute('data-qa')].includes(target.testId));
    if (target.role) cands = cands.filter(c => roleOf(c.el) === target.role.toLowerCase());
    if (target.label) {
      const want = norm(target.label);
      const exact = cands.filter(c => ['input', 'select', 'textarea'].includes(c.el.tagName.toLowerCase()) && norm(labelText(c.el) || c.el.getAttribute('aria-label')) === want);
      cands = exact.length ? exact : cands.filter(c => ['input', 'select', 'textarea'].includes(c.el.tagName.toLowerCase()) && norm(labelText(c.el) || c.el.getAttribute('aria-label')).includes(want));
    }
    if (target.name) {
      const want = norm(target.name);
      // With a role (e.g. region, listitem for drop targets) any element of that role may match; otherwise interactive ones only.
      const pool = target.role ? cands : cands.filter(c => isInteractive(c.el));
      const exact = pool.filter(c => norm(accessibleName(c.el)) === want);
      cands = exact.length ? exact : pool.filter(c => norm(accessibleName(c.el)).includes(want));
    }
    if (target.text) {
      const want = norm(target.text);
      const exact = cands.filter(c => norm(c.el.innerText || c.el.textContent) === want);
      cands = exact.length ? exact : cands.filter(c => isInteractive(c.el) && norm(c.el.innerText || c.el.textContent).includes(want));
      // prefer the innermost matching element
      cands = cands.filter(c => !cands.some(o => o !== c && c.el.contains(o.el)));
    }
    if (!target.css && !target.testId && !target.role && !target.name && !target.label && !target.text) return { error: 'INVALID_REQUEST', message: 'Empty target.' };
    const visible = cands.filter(c => isVisible(c.el));
    if (visible.length) cands = visible;
    return { matches: cands };
  }

  function info(c, matchCount) {
    const el = c.el;
    const d = describe(el, c.ctx);
    const form = el.form || (el.closest && el.closest('form'));
    return {
      ref: d.ref, tag: d.tag, role: d.role, name: d.name, inputType: d.type, href: d.href,
      formAction: form ? form.action : null, formMethod: form ? (form.getAttribute('method') || 'get').toLowerCase() : null,
      testId: d.testId, frameUrl: c.ctx.frameUrl || (window !== window.top ? location.href : null), inShadowRoot: d.inShadowRoot, visible: isVisible(el),
      enabled: !d.disabled, sensitive: d.sensitive, riskHint: el.closest('[data-bridge-risk]') ? el.closest('[data-bridge-risk]').getAttribute('data-bridge-risk') : null,
      matchCount: matchCount, currentValue: d.sensitive ? null : d.value || null,
    };
  }

  function resolve(target, gen) {
    const r = find(target, gen);
    if (r.error) return r;
    const m = r.matches;
    if (!m.length) return { error: 'ELEMENT_NOT_FOUND', message: 'No element matches the target.' };
    if (m.length > 1 && (target.index === undefined || target.index === null)) {
      return { error: 'AMBIGUOUS_TARGET', message: m.length + ' elements match. Add role/label/testId, use a ref from a snapshot, or set index.',
        candidates: m.slice(0, 10).map(c => ({ ref: refFor(c.el), role: roleOf(c.el), name: accessibleName(c.el), frame: c.ctx.frame, context: clean((c.el.closest('section,form,fieldset,[aria-label]') || {}).getAttribute ? c.el.closest('section,form,fieldset,[aria-label]').getAttribute('aria-label') : null) })) };
    }
    const idx = target.index || 0;
    if (idx >= m.length) return { error: 'ELEMENT_NOT_FOUND', message: 'index ' + idx + ' out of range (' + m.length + ' matches).' };
    return { ok: true, element: info(m[idx], m.length) };
  }

  function elementByRef(ref, gen) {
    const r = find({ ref: ref }, gen);
    if (r.error) return r;
    return { el: r.matches[0].el, ctx: r.matches[0].ctx };
  }

  // Returns top-level viewport coordinates of the element centre after scrolling it into view, with a hit test.
  function prepareClick(ref, gen) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    const el = r.el;
    if (el.disabled) return { error: 'ELEMENT_NOT_INTERACTABLE', message: 'Element is disabled.' };
    el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
    const rect = el.getBoundingClientRect();
    if (rect.width <= 0 || rect.height <= 0) return { error: 'ELEMENT_NOT_INTERACTABLE', message: 'Element has no size (hidden).' };
    let x = rect.left + rect.width / 2, y = rect.top + rect.height / 2;
    // add offsets of same-origin frames
    let win = el.ownerDocument.defaultView;
    while (win && win !== window.top && win.frameElement) {
      const fr = win.frameElement.getBoundingClientRect();
      x += fr.left; y += fr.top;
      win = win.parent;
    }
    const doc = el.ownerDocument;
    const lx = rect.left + rect.width / 2, ly = rect.top + rect.height / 2;
    let hit = (el.getRootNode().elementFromPoint ? el.getRootNode() : doc).elementFromPoint(lx, ly);
    const ok = hit && (hit === el || el.contains(hit) || hit.contains(el) || (hit.shadowRoot && hit.shadowRoot.contains(el)) || (hit.getRootNode && hit.getRootNode().host === el));
    return { ok: true, x: x, y: y, obscured: !ok, obscuredBy: ok ? null : (hit ? (hit.tagName.toLowerCase() + (hit.id ? '#' + hit.id : '')) : 'nothing') };
  }

  // Drag: both elements in the top document, scrolled so both centres are on screen.
  function dragPoints(srcRef, dstRef, gen) {
    const a = elementByRef(srcRef, gen); if (a.error) return a;
    const b = elementByRef(dstRef, gen); if (b.error) return b;
    if (a.el.ownerDocument !== document || b.el.ownerDocument !== document)
      return { error: 'UNSUPPORTED', message: 'Drag works within the top-level page only (not inside frames).' };
    if (a.el === b.el || a.el.contains(b.el)) return { error: 'INVALID_REQUEST', message: 'The drop target is the dragged element itself.' };
    b.el.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
    a.el.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
    const ra = a.el.getBoundingClientRect(), rb = b.el.getBoundingClientRect();
    const c = r => ({ x: r.left + r.width / 2, y: r.top + r.height / 2 });
    const on = p => p.x >= 0 && p.y >= 0 && p.x <= innerWidth && p.y <= innerHeight;
    const pa = c(ra), pb = c(rb);
    if (ra.width <= 0 || rb.width <= 0 || !on(pa) || !on(pb))
      return { error: 'ELEMENT_NOT_INTERACTABLE', message: 'The item and the drop target must both be visible on screen at once; scroll or resize first.' };
    return { ok: true, x1: pa.x, y1: pa.y, x2: pb.x, y2: pb.y };
  }

  // ---- custom dropdowns (comboboxes, listboxes, menus built from divs)
  const OPTION_SEL = '[role=option],[role=menuitem],[role=menuitemradio],[role=menuitemcheckbox],[role=treeitem],[role=listbox] li';

  function chooseInfo(ref, gen) {
    const r = elementByRef(ref, gen); if (r.error) return r;
    const el = r.el;
    const tag = el.tagName;
    const editable = (tag === 'INPUT' && !/^(button|submit|checkbox|radio|file|hidden|image|reset)$/i.test(el.type)) || tag === 'TEXTAREA' || el.isContentEditable;
    const holder = el.closest('[role=combobox]') || el;
    const expanded = (el.getAttribute('aria-expanded') || holder.getAttribute('aria-expanded')) === 'true';
    let shown;
    if (tag === 'SELECT') shown = Array.from(el.selectedOptions).map(o => o.label || o.text).join(', ');
    else if (editable && !el.isContentEditable) shown = el.value;
    else shown = el.innerText || el.textContent || '';
    // Many widgets show the choice next to the input (react-select, chips): include the surrounding control's text.
    const box = holder !== el ? holder : (el.parentElement && el.parentElement.closest('[class*=select],[class*=combo],[class*=dropdown],[class*=picker]'));
    const around = box ? (box.innerText || '') : '';
    return { ok: true, editable: !!editable, expanded: expanded, native: tag === 'SELECT', shown: clean(shown, 300) || '', around: clean(around, 300) || '' };
  }

  // The popup a control owns (aria-controls / aria-owns on it or inside it), if it's showing.
  function ownedPopup(el) {
    const ids = [];
    for (const n of [el, el.closest('[role=combobox]'), ...el.querySelectorAll('[aria-controls],[aria-owns]')]) {
      if (!n) continue;
      for (const a of ['aria-controls', 'aria-owns']) (n.getAttribute(a) || '').split(/\s+/).filter(Boolean).forEach(i => ids.push(i));
    }
    const root = rootOf(el);
    for (const id of ids) { const p = root.getElementById(id) || document.getElementById(id); if (p && isVisible(p)) return p; }
    return null;
  }

  function findOption(ref, gen, text) {
    const r = elementByRef(ref, gen); if (r.error) return r;
    const want = String(text).replace(/\s+/g, ' ').trim().toLowerCase();
    const popup = ownedPopup(r.el);
    let list = [];
    if (popup) list = Array.from(popup.querySelectorAll(OPTION_SEL));
    if (list.length === 0) {
      walk(document, { frame: null, frameUrl: null, shadow: false, offset: { x: 0, y: 0 } }, el => { if (el.matches && el.matches(OPTION_SEL)) list.push(el); }, []);
      list = list.filter(o => o.ownerDocument === document);
    }
    list = list.filter(o => o !== r.el && !r.el.contains(o) && isVisible(o));
    const named = list.map(o => ({ el: o, name: (accessibleName(o) || '').replace(/\s+/g, ' ').trim() }));
    const visible = named.map(o => o.name).filter(Boolean).slice(0, 40);
    if (named.length === 0) return { ok: true, found: false, options: [] };
    let hits = named.filter(o => o.name.toLowerCase() === want);
    if (hits.length === 0) hits = named.filter(o => o.name.toLowerCase().startsWith(want));
    if (hits.length === 0) hits = named.filter(o => o.name.toLowerCase().includes(want));
    if (hits.length === 0) return { ok: true, found: false, options: visible };
    const distinct = new Set(hits.map(h => h.name.toLowerCase()));
    if (distinct.size > 1) return { error: 'AMBIGUOUS_TARGET', message: 'Several options match ' + JSON.stringify(text) + ': ' + hits.slice(0, 10).map(h => JSON.stringify(h.name)).join(', ') + '. Give the full option text.', options: visible };
    const o = hits[0].el;
    if (o.getAttribute('aria-disabled') === 'true' || o.disabled) return { error: 'ELEMENT_NOT_INTERACTABLE', message: 'The option ' + JSON.stringify(hits[0].name) + ' is disabled.' };
    return { ok: true, found: true, ref: refFor(o), name: hits[0].name, options: visible };
  }

  // Where the target (and drop target) are in the viewport, for the approval card's picture. Never scrolls or changes the page.
  function previewRects(ref1, ref2, gen) {
    const boxes = [];
    for (const ref of [ref1, ref2]) {
      if (!ref) continue;
      const r = elementByRef(ref, gen); if (r.error) return r;
      if (r.el.ownerDocument !== document) return { error: 'UNSUPPORTED', message: 'No preview for elements inside frames.' };
      const b = r.el.getBoundingClientRect();
      boxes.push({ x: b.left, y: b.top, w: b.width, h: b.height });
    }
    const vv = window.visualViewport;
    return { ok: true, boxes: boxes, pageX: vv ? vv.pageLeft : scrollX, pageY: vv ? vv.pageTop : scrollY, vw: innerWidth, vh: innerHeight };
  }

  // Tables and ARIA grids as rows of text. Values of sensitive fields inside cells are never read.
  function cellText(cell) {
    const parts = [];
    const t = (cell.innerText || cell.textContent || '').replace(/\s+/g, ' ').trim();
    if (t) parts.push(t);
    for (const c of cell.querySelectorAll('input,select,textarea')) {
      if (sensitivity(c)) continue;
      const type = (c.getAttribute('type') || '').toLowerCase();
      if (type === 'checkbox' || type === 'radio') parts.push(c.checked ? '[x]' : '[ ]');
      else if (c.tagName === 'SELECT') parts.push(Array.from(c.selectedOptions).map(o => o.label || o.text).join(', '));
      else if (type !== 'button' && type !== 'submit' && type !== 'hidden' && c.value) parts.push(c.value);
    }
    return clean(parts.join(' '), 300) || '';
  }

  // Only an explicit label: a table's text content is not its name.
  function tableLabel(el) {
    const aria = el.getAttribute('aria-label');
    if (aria && aria.trim()) return clean(aria, 120);
    const by = el.getAttribute('aria-labelledby');
    if (by) {
      const root = rootOf(el);
      const t = by.split(/\s+/).map(id => { const n = root.getElementById(id); return n ? n.textContent : ''; }).join(' ');
      if (t.trim()) return clean(t, 120);
    }
    return null;
  }

  function tables(maxRows) {
    maxRows = Math.max(1, Math.min(1000, maxRows | 0));
    const found = [];
    walk(document, { frame: null, frameUrl: null, shadow: false, offset: { x: 0, y: 0 } }, (el, ctx) => {
      const role = (el.getAttribute('role') || '').toLowerCase();
      if ((el.tagName === 'TABLE' && role !== 'presentation' && role !== 'none') || role === 'table' || role === 'grid' || role === 'treegrid')
        found.push({ el: el, ctx: ctx });
    }, []);
    const out = [];
    for (const { el, ctx } of found) {
      if (out.length >= 50) break;
      if (!isVisible(el)) continue;
      const html = el.tagName === 'TABLE' && !el.getAttribute('role');
      let rows;
      if (el.tagName === 'TABLE') rows = Array.from(el.rows).map(r => Array.from(r.cells));
      else {
        const owner = n => n.parentElement && n.parentElement.closest('[role=table],[role=grid],[role=treegrid]');
        rows = Array.from(el.querySelectorAll('[role=row]')).filter(r => owner(r) === el || r.closest('[role=table],[role=grid],[role=treegrid]') === el)
          .map(r => Array.from(r.querySelectorAll('[role=cell],[role=gridcell],[role=columnheader],[role=rowheader]')).filter(c => c.closest('[role=row]') === r));
      }
      rows = rows.filter(r => r.length > 0);
      if (rows.length === 0) continue;
      const isHeader = c => c.tagName === 'TH' || (c.getAttribute('role') || '') === 'columnheader';
      let headers = [], start = 0;
      const head = el.tagName === 'TABLE' && el.tHead && el.tHead.rows.length ? Array.from(el.tHead.rows[el.tHead.rows.length - 1].cells) : null;
      if (head) { headers = head.map(cellText); start = el.tHead.rows.length; }
      else if (rows[0].every(isHeader)) { headers = rows[0].map(cellText); start = 1; }
      const data = rows.slice(start);
      // A one-row table with no header is usually layout, not data.
      if (headers.length === 0 && data.length < 2) continue;
      const caption = el.tagName === 'TABLE' && el.caption ? clean(el.caption.innerText, 120) : null;
      out.push({
        index: out.length, kind: html ? 'table' : 'grid', name: caption || tableLabel(el), headers: headers,
        rows: data.slice(0, maxRows).map(r => r.map(cellText)), rowCount: data.length, truncated: data.length > maxRows,
        frameUrl: ctx.frameUrl || null,
      });
    }
    return { ok: true, tables: out };
  }

  function domClick(ref, gen) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    r.el.click();
    return { ok: true };
  }

  function focusAndClear(ref, gen) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    const el = r.el;
    if (el.disabled || el.readOnly) return { error: 'ELEMENT_NOT_INTERACTABLE', message: 'Element is disabled or read-only.' };
    el.scrollIntoView({ block: 'center', behavior: 'instant' });
    el.focus();
    if (el.isContentEditable) { el.textContent = ''; }
    else {
      const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
      const setter = Object.getOwnPropertyDescriptor(proto, 'value').set;
      setter.call(el, '');
      el.dispatchEvent(new Event('input', { bubbles: true }));
    }
    return { ok: true };
  }

  function setValue(ref, gen, value) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    const el = r.el;
    if (el.isContentEditable) el.textContent = value;
    else {
      const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
      Object.getOwnPropertyDescriptor(proto, 'value').set.call(el, value);
    }
    el.dispatchEvent(new Event('input', { bubbles: true }));
    return { ok: true };
  }

  // Values the bridge itself committed: the browser fires its own change for them again when the field loses focus,
  // which would otherwise record the same step twice (however long the next approval takes).
  const bridgeCommitted = new WeakMap();

  function commit(ref, gen) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    bridgeCommitted.set(r.el, r.el.value);
    r.el.dispatchEvent(new Event('change', { bubbles: true }));
    const v = r.el.isContentEditable ? r.el.textContent : r.el.value;
    return { ok: true, valueLength: (v || '').length, value: sensitivity(r.el) ? null : clean(v, 200) };
  }

  function select(ref, gen, values) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    const el = r.el;
    if (el.tagName !== 'SELECT') return { error: 'ELEMENT_NOT_INTERACTABLE', message: 'Target is not a <select>.' };
    const wanted = values.map(norm);
    let matched = 0;
    for (const o of el.options) {
      const hit = wanted.includes(norm(o.value)) || wanted.includes(norm(o.label || o.text));
      if (el.multiple) { o.selected = hit; if (hit) matched++; }
      else if (hit && !matched) { el.value = o.value; matched++; }
    }
    if (!matched) return { error: 'ELEMENT_NOT_FOUND', message: 'No option matches ' + JSON.stringify(values) + '.', options: Array.from(el.options).map(o => o.label || o.text).slice(0, 50) };
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
    return { ok: true, selected: Array.from(el.selectedOptions).map(o => o.label || o.text) };
  }

  function focus(ref, gen) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    r.el.focus();
    return { ok: true };
  }

  function scroll(ref, gen, dx, dy) {
    if (ref) {
      const r = elementByRef(ref, gen);
      if (r.error) return r;
      r.el.scrollIntoView({ block: 'center', behavior: 'instant' });
    } else window.scrollBy(dx || 0, dy || 0);
    return { ok: true, scrollX: window.scrollX, scrollY: window.scrollY };
  }

  function inspect(ref, gen) {
    const r = elementByRef(ref, gen);
    if (r.error) return r;
    const el = r.el;
    const rect = el.getBoundingClientRect();
    const clone = el.cloneNode(true);
    scrub(clone);
    return { ok: true, element: info({ el: el, ctx: r.ctx }, 1), rect: { x: rect.x, y: rect.y, width: rect.width, height: rect.height }, outerHtml: clean(clone.outerHTML, 4000), css: cssPath(el) };
  }

  function scrub(root) {
    const all = root.querySelectorAll ? [root, ...root.querySelectorAll('*')] : [root];
    for (const n of all) {
      if (!n.tagName) continue;
      const tag = n.tagName.toLowerCase();
      if (['script', 'style', 'noscript', 'template', 'object', 'embed', 'link', 'meta'].includes(tag)) { n.remove(); continue; }
      for (const a of Array.from(n.attributes)) {
        const name = a.name.toLowerCase();
        if (name.startsWith('on') || name === 'srcdoc' || name === 'nonce' || name === 'integrity') n.removeAttribute(a.name);
        else if ((name === 'href' || name === 'src' || name === 'action') && /^\s*javascript:/i.test(a.value)) n.setAttribute(a.name, '#removed');
        else if (name === 'style') n.removeAttribute(a.name);
      }
      if (tag === 'input' || tag === 'textarea') {
        const type = (n.getAttribute('type') || '').toLowerCase();
        const hay = [n.getAttribute('name'), n.id, n.getAttribute('autocomplete'), n.getAttribute('aria-label'), n.getAttribute('placeholder')].join(' ');
        if (type === 'password' || type === 'hidden' || SENSITIVE_RX.test(hay) || n.closest('[data-bridge-sensitive]')) {
          n.removeAttribute('value');
          if (tag === 'textarea') n.textContent = '';
          n.setAttribute('data-bridge-redacted', 'true');
        }
      }
    }
  }

  function sanitisedHtml(maxLen) {
    const clone = document.documentElement.cloneNode(true);
    // copy live values of non-sensitive inputs so the agent sees current state
    scrub(clone);
    let html = '<!doctype html>\n' + clone.outerHTML;
    if (html.length > maxLen) html = html.slice(0, maxLen) + '\n<!-- truncated -->';
    return html;
  }

  function waitState(gen, textContains, urlContains, gone) {
    const res = { url: location.href, ready: document.readyState, idleMs: Date.now() - lastMutation };
    if (textContains != null) {
      const has = ((document.body && document.body.innerText) || '').toLowerCase().includes(textContains.toLowerCase());
      res.text = gone ? !has : has;
    }
    if (urlContains != null) res.urlMatch = location.href.includes(urlContains);
    return res;
  }

  // ---------------- recorder ----------------
  // A step is in a sign-in context when its form (or the page, for form-less pages) is small and holds a visible
  // password field: username + password (+ code). Password fields inside larger business forms are redacted
  // individually instead of pausing the whole recording.
  function looksLikeSignIn(el) {
    try {
      const scope = (el && el.closest && el.closest('form')) || document;
      const fields = Array.from(scope.querySelectorAll('input, select, textarea'))
        .filter(f => isVisible(f) && !/^(hidden|submit|button|reset|image|checkbox|radio)$/i.test(f.type || ''));
      const hasPassword = fields.some(f => (f.type || '').toLowerCase() === 'password');
      return hasPassword && fields.length <= 3;
    } catch (_) { return false; }
  }

  function fingerprint(el) {
    let frame = null;
    try { frame = window !== window.top ? location.href : null; } catch (_) { frame = 'cross-origin'; }
    return {
      tag: el.tagName.toLowerCase(), role: roleOf(el), name: accessibleName(el), label: labelText(el),
      testId: el.getAttribute('data-testid') || el.getAttribute('data-test-id') || null, css: cssPath(el),
      inputType: el.tagName === 'INPUT' ? (el.getAttribute('type') || 'text').toLowerCase() : null,
      frame: frame, inShadowRoot: el.getRootNode() instanceof ShadowRoot,
    };
  }

  function post(kind, el, value) {
    if (!recording || !window.chrome || !window.chrome.webview) return;
    const sens = el ? sensitivity(el) : null;
    try {
      window.chrome.webview.postMessage({
        __aibb: 'rec', kind: kind, url: location.href, title: document.title,
        element: el ? fingerprint(el) : null,
        value: sens ? null : (value == null ? null : String(value).slice(0, 500)),
        sensitiveHint: !!sens, sensitiveReason: sens,
        authContext: looksLikeSignIn(el) || AUTH_URL_RX.test(location.pathname),
      });
    } catch (_) { }
  }

  function interactiveAncestor(node) {
    let n = node;
    while (n && n !== document) {
      if (n.nodeType === 1 && isInteractive(n)) return n;
      n = n.parentNode || n.host;
    }
    return null;
  }

  const debounced = new WeakMap();
  document.addEventListener('click', e => {
    if (!recording) return;
    const el = interactiveAncestor(e.composedPath ? e.composedPath()[0] : e.target);
    if (!el) return;
    const tag = el.tagName.toLowerCase();
    const type = (el.getAttribute('type') || '').toLowerCase();
    if ((tag === 'input' && !['button', 'submit', 'checkbox', 'radio', 'reset', 'image'].includes(type)) || tag === 'textarea' || tag === 'select') return;
    post('click', el, type === 'checkbox' || type === 'radio' ? (el.checked ? 'checked' : 'unchecked') : null);
  }, true);
  document.addEventListener('change', e => {
    if (!recording) return;
    const el = e.composedPath ? e.composedPath()[0] : e.target;
    if (!el || !el.tagName) return;
    const tag = el.tagName.toLowerCase();
    if (tag === 'select') post('select', el, Array.from(el.selectedOptions).map(o => o.label || o.text).join(', '));
    else if (tag === 'input' || tag === 'textarea') {
      const type = (el.getAttribute('type') || '').toLowerCase();
      if (['checkbox', 'radio'].includes(type)) return; // captured as click
      if (e.isTrusted && bridgeCommitted.has(el)) {
        const same = bridgeCommitted.get(el) === el.value;
        bridgeCommitted.delete(el);
        if (same) return; // the blur repeating the bridge's own commit
      }
      clearTimeout(debounced.get(el));
      post('change', el, el.value); // committed value only: never raw keystrokes
    }
  }, true);
  document.addEventListener('submit', e => { if (recording && e.target && e.target.tagName) post('submit', e.target, null); }, true);
  document.addEventListener('keydown', e => {
    if (!recording || e.key !== 'Enter' || e.isComposing) return;
    const el = e.composedPath ? e.composedPath()[0] : e.target;
    if (el && el.tagName && el.tagName !== 'TEXTAREA') post('key', el, 'Enter');
  }, true);

  // ---- Locating a cross-origin child frame from the top document (for click coordinates).
  // The host asks the child frame to announce itself with a random nonce; the top document matches the message's
  // source window to one of its <iframe> elements. Only direct children of the top document are matched.
  const frameProbes = new Map(); // nonce -> WeakRef(iframe element)
  function allFrameElements(root, out) {
    for (const el of root.querySelectorAll('iframe,frame')) out.push(el);
    for (const el of root.querySelectorAll('*')) if (el.shadowRoot) allFrameElements(el.shadowRoot, out);
    return out;
  }
  if (window === window.top) {
    window.addEventListener('message', e => {
      const d = e.data;
      if (!d || typeof d !== 'object' || typeof d.__aibbFrameProbe !== 'string' || !/^[a-f0-9]{32}$/.test(d.__aibbFrameProbe)) return;
      const el = allFrameElements(document, []).find(f => { try { return f.contentWindow === e.source; } catch (_) { return false; } });
      if (el) frameProbes.set(d.__aibbFrameProbe, new WeakRef(el));
      e.stopImmediatePropagation(); // not page traffic: keep it away from page handlers
    }, true);
  }
  function announce(nonce) {
    if (window === window.top || window.parent !== window.top) return { ok: false };
    window.parent.postMessage({ __aibbFrameProbe: nonce }, '*');
    return { ok: true };
  }
  // Viewport position of the frame's content box in the top document; optionally scrolls it into view first.
  function frameRect(nonce, scrollIntoView) {
    const wr = frameProbes.get(nonce);
    const el = wr && wr.deref();
    if (!el || !el.isConnected) return { error: 'ELEMENT_NOT_FOUND', message: 'The frame could not be located in the page.' };
    if (scrollIntoView) el.scrollIntoView({ block: 'nearest', inline: 'nearest', behavior: 'instant' });
    const r = el.getBoundingClientRect();
    const cs = getComputedStyle(el);
    const left = r.left + el.clientLeft + (parseFloat(cs.paddingLeft) || 0);
    const top = r.top + el.clientTop + (parseFloat(cs.paddingTop) || 0);
    return { ok: true, x: left, y: top, width: r.width, height: r.height, visible: isVisible(el) };
  }
  // Hit test in the top document: is the point over this frame (not covered by an overlay)?
  function frameHit(nonce, x, y) {
    const wr = frameProbes.get(nonce);
    const el = wr && wr.deref();
    const hit = document.elementFromPoint(x, y);
    let h = hit;
    while (h && h.shadowRoot) { const inner = h.shadowRoot.elementFromPoint(x, y); if (!inner || inner === h) break; h = inner; }
    const ok = !!el && (h === el || hit === el);
    frameProbes.delete(nonce);
    return { ok: true, hit: ok, obscuredBy: ok ? null : (h ? h.tagName.toLowerCase() + (h.id ? '#' + h.id : '') : 'nothing') };
  }

  const api = Object.freeze({
    version: 1,
    setGeneration, snapshot, resolve, prepareClick, dragPoints, previewRects, tables, chooseInfo, findOption, domClick, focusAndClear, setValue, commit, select, focus, scroll, inspect, sanitisedHtml, waitState,
    announce, frameRect, frameHit,
    setRecording: on => { recording = !!on; return recording; },
    isRecording: () => recording,
  });
  Object.defineProperty(window, '__aibb', { value: api, writable: false, configurable: false, enumerable: false });
})();
