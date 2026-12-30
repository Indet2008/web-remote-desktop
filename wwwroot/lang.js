(function () {
  const dict = __DICT__;
  const ko = /[가-힣]/, squash = s => s.replace(/\s+/g, " ").trim();
  const exact = new Map(), rules = [], phrases = [];
  for (const [from, to] of Object.entries(dict)) {
    const count = (from.match(/[가-힣]/g) || []).length;
    if (!/\{\d\}/.test(from)) {
      exact.set(from, to);
      if (count > 1) phrases.push([from, to]);
      if (/[:\-(]$/.test(from)) rules.push([count, new RegExp("^" + escape(from) + "\\s*(.+)$"), to + (to.endsWith("(") ? "{0}" : " {0}"), [0]]);
      continue;
    }
    const order = [], any = count > 3 ? "(.+?)" : "([^가-힣]+?)";
    const body = from.split(/\{(\d)\}/).map((p, i) => i % 2 ? (order.push(+p), any) : escape(p)).join("");
    rules.push([count, new RegExp("^" + body + "$"), to, order]);
  }
  rules.sort((a, b) => b[0] - a[0]);
  phrases.sort((a, b) => b[0].length - a[0].length);
  function escape(s) { return s.replace(/[.*+?^${}()|[\]\\\/]/g, "\\$&"); }
  function whole(text) {
    if (!ko.test(text)) return text;
    if (exact.has(text)) return exact.get(text);
    for (const [, test, to, order] of rules) {
      const m = test.exec(text);
      if (m) return to.replace(/\{(\d)\}/g, (_, n) => { const i = order.indexOf(+n); return i < 0 ? "" : translate(m[i + 1]); });
    }
    return null;
  }
  const seen = new Map();
  function translate(text) {
    if (!text || !ko.test(text)) return text;
    let out = seen.get(text);
    if (out === undefined) {
      if (seen.size > 2000) seen.clear();
      seen.set(text, out = work(text));
    }
    return out;
  }
  function work(text) {
    const [, head, body, tail] = /^(\s*(?:\[\d[\d:\- ]*\]\s*)?)([\s\S]*?)(\s*)$/.exec(text);
    const done = whole(squash(body));
    if (done !== null) return head + done + tail;
    for (const cut of ["\n", " · ", ". ", ", "]) {
      const parts = body.split(cut);
      if (parts.length > 1) return head + parts.map((p, i) => translate(cut === ". " && i < parts.length - 1 ? p + "." : p)).join(cut === ". " ? " " : cut) + tail;
    }
    let rest = body;
    for (const [from, to] of phrases) if (rest.includes(from)) rest = rest.split(from).join(to);
    return head + rest + tail;
  }
  window.tr = translate;
  for (const k of ["alert", "confirm", "prompt"]) {
    const native = window[k].bind(window);
    window[k] = (text, ...rest) => native(translate(String(text)), ...rest);
  }
  const attrs = ["title", "placeholder", "aria-label", "label"];
  const skip = "script,style,textarea,[translate=no]";
  function node(n) {
    if (n.nodeType === 3) {
      if (!ko.test(n.data) || !n.parentElement || n.parentElement.closest(skip)) return;
      const t = translate(n.data);
      if (t !== n.data) n.data = t;
    } else if (n.nodeType === 1) {
      attr(n);
      for (const c of n.querySelectorAll("[title],[placeholder],[aria-label],[label]")) attr(c);
      const walk = document.createTreeWalker(n, 4), list = [];
      while (walk.nextNode()) list.push(walk.currentNode);
      list.forEach(node);
    }
  }
  function attr(n) {
    for (const a of attrs) {
      const v = n.getAttribute(a);
      if (v && ko.test(v)) { const t = translate(v); if (t !== v) n.setAttribute(a, t); }
    }
  }
  new MutationObserver(list => {
    for (const m of list) {
      if (m.type === "attributes") attr(m.target);
      else if (m.type === "characterData") node(m.target);
      else m.addedNodes.forEach(node);
    }
  }).observe(document, { subtree: true, childList: true, characterData: true, attributes: true, attributeFilter: attrs });
  node(document.documentElement);
})();
