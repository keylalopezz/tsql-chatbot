// Interfaz del chatbot: envía la pregunta, muestra el SQL, los resultados
// y, para cambios, una vista previa con botones de confirmación.
const $ = (id) => document.getElementById(id);
const messages = $("messages");
const form = $("form");
const input = $("question");
const send = $("send");
const history = []; // últimas preguntas con su SQL, para preguntas de seguimiento

const KEYWORDS = /\b(SELECT|FROM|WHERE|JOIN|LEFT|RIGHT|INNER|OUTER|ON|GROUP BY|ORDER BY|HAVING|LIMIT|AS|AND|OR|NOT|IN|IS|NULL|INSERT INTO|VALUES|UPDATE|SET|DELETE FROM|RETURNING|WITH|DESC|ASC|COUNT|SUM|AVG|MIN|MAX|ROUND|DISTINCT|CASE|WHEN|THEN|ELSE|END|BETWEEN|LIKE|ILIKE|EXTRACT|DATE_TRUNC|OVER|PARTITION BY|RANK|ROW_NUMBER|COALESCE)\b/gi;

function el(tag, cls, text) {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text !== undefined) e.textContent = text;
  return e;
}

function highlight(code, sql) {
  // Se arma con nodos de texto para no interpretar HTML que venga en el SQL.
  let last = 0;
  for (const m of sql.matchAll(KEYWORDS)) {
    code.append(document.createTextNode(sql.slice(last, m.index)));
    code.append(el("span", "kw", m[0].toUpperCase()));
    last = m.index + m[0].length;
  }
  code.append(document.createTextNode(sql.slice(last)));
}

function formatSql(sql) {
  // Salto de línea antes de cada cláusula, salvo dentro de paréntesis como EXTRACT(year FROM ...).
  return sql.replace(/\s+(FROM|WHERE|JOIN|LEFT JOIN|INNER JOIN|GROUP BY|ORDER BY|HAVING|LIMIT|SET|VALUES|RETURNING)\b/gi, (m, kw, offset) => {
    const before = sql.slice(0, offset);
    const depth = (before.match(/\(/g) || []).length - (before.match(/\)/g) || []).length;
    return depth > 0 ? m : "\n" + kw;
  });
}

function renderTable(container, columns, rows, truncated) {
  if (!columns || columns.length === 0) return;
  const table = el("table");
  const head = el("tr");
  columns.forEach((c) => head.append(el("th", null, c)));
  const thead = el("thead");
  thead.append(head);
  table.append(thead);
  const body = el("tbody");
  const showRows = (n) => {
    body.replaceChildren();
    rows.slice(0, n).forEach((r) => {
      const tr = el("tr");
      r.forEach((v) => {
        if (v === null) tr.append(el("td", "null", "NULL"));
        else if (typeof v === "number") tr.append(el("td", "num", v.toLocaleString("es-PE", { maximumFractionDigits: 4 })));
        else if (typeof v === "boolean") tr.append(el("td", null, v ? "sí" : "no"));
        else tr.append(el("td", null, String(v)));
      });
      body.append(tr);
    });
  };
  const initial = 12;
  showRows(initial);
  table.append(body);
  container.append(table);
  const notes = [];
  notes.push(`${rows.length}${truncated ? "+" : ""} ${rows.length === 1 ? "fila" : "filas"}`);
  if (truncated) notes.push("se muestran las primeras 200");
  container.append(el("p", "note", notes.join(" · ")));
  if (rows.length > initial) {
    const more = el("button", "more", `Ver las ${rows.length} filas`);
    more.type = "button";
    more.onclick = () => { showRows(rows.length); more.remove(); };
    container.append(more);
  }
}

function addUser(text) {
  messages.append(el("div", "msg user", text));
  scrollDown();
}

function addTyping() {
  const t = el("div", "msg bot typing", "Pensando el SQL…");
  messages.append(t);
  scrollDown();
  return t;
}

function scrollDown() { messages.scrollTop = messages.scrollHeight; }

function addAnswer(res) {
  const node = $("tplAnswer").content.firstElementChild.cloneNode(true);
  if (res.kind === "error") node.classList.add("error");
  if (res.kind === "confirm") node.classList.add("confirm");

  if (res.kind === "confirm") node.prepend(el("span", "badge", "Vista previa · aún no se aplicó"));
  node.querySelector(".answer").textContent = res.answer || "";
  node.querySelector(".explanation").textContent = res.explanation || "";

  const box = node.querySelector(".sqlbox");
  if (res.sql) {
    node.querySelector(".op").textContent = res.operation || "SQL";
    const meta = [];
    if (res.elapsedMs) meta.push(`${res.elapsedMs} ms`);
    if (res.corrected) meta.push("corregido automáticamente");
    node.querySelector(".meta").textContent = meta.length ? `· ${meta.join(" · ")}` : "";
    highlight(node.querySelector("code"), formatSql(res.sql));
  } else box.remove();

  renderTable(node.querySelector(".result"), res.columns, res.rows || [], res.truncated);

  if (res.kind === "confirm" && res.token) {
    const actions = node.querySelector(".actions");
    const apply = el("button", "btn apply", "Aplicar cambio");
    const cancel = el("button", "btn cancel", "Cancelar");
    apply.type = cancel.type = "button";
    const decide = async (approve) => {
      apply.disabled = cancel.disabled = true;
      const out = await post("/api/confirm", { token: res.token, approve });
      actions.replaceChildren(el("span", "muted", approve ? "Confirmaste el cambio." : "Cancelaste el cambio."));
      addAnswer(out);
    };
    apply.onclick = () => decide(true);
    cancel.onclick = () => decide(false);
    actions.append(apply, cancel);
  }
  messages.append(node);
  scrollDown();
}

async function post(url, body) {
  try {
    const r = await fetch(url, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
    if (r.status === 429) return { kind: "error", answer: "Hiciste muchas preguntas seguidas. Espera un minuto (límite para cuidar la cuota gratuita de IA)." };
    if (!r.ok) return { kind: "error", answer: `El servidor respondió ${r.status}.` };
    return await r.json();
  } catch {
    return { kind: "error", answer: "No se pudo conectar con el servidor. Si la app estaba dormida, espera unos segundos y vuelve a intentar." };
  }
}

async function ask(question) {
  const q = question.trim();
  if (!q) return;
  document.querySelector(".welcome")?.classList.add("used");
  addUser(q);
  input.value = "";
  autosize();
  send.disabled = true;
  const typing = addTyping();
  const res = await post("/api/chat", { question: q, history });
  typing.remove();
  addAnswer(res);
  history.push({ question: q, sql: res.kind === "answer" ? res.sql : null });
  if (history.length > 4) history.shift();
  send.disabled = false;
  input.focus();
}

function autosize() {
  input.style.height = "auto";
  input.style.height = Math.min(input.scrollHeight, 140) + "px";
}

form.addEventListener("submit", (e) => { e.preventDefault(); ask(input.value); });
input.addEventListener("keydown", (e) => {
  if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); form.requestSubmit(); }
});
input.addEventListener("input", autosize);
$("chips").addEventListener("click", (e) => { if (e.target.tagName === "BUTTON") ask(e.target.textContent); });
$("toggleSchema").addEventListener("click", (e) => {
  const open = $("schema").classList.toggle("open");
  e.currentTarget.setAttribute("aria-expanded", String(open));
  e.currentTarget.textContent = open ? "Ocultar esquema" : "Ver esquema";
});

async function loadSchema() {
  const list = $("schemaList");
  try {
    const tables = await (await fetch("/api/schema")).json();
    list.replaceChildren();
    tables.forEach((t) => {
      const d = el("details");
      const s = el("summary", null, t.name);
      if (t.kind === "vista") s.append(el("span", "tag", "vista"));
      d.append(s);
      if (t.comment) d.append(el("p", "muted", t.comment));
      const ul = el("ul");
      t.columns.forEach((c) => {
        const li = el("li");
        const name = el("span", null, c.name);
        if (c.key) name.append(el("span", "tag", "PK"));
        if (c.fk) name.append(el("span", "tag", "FK"));
        li.append(name, el("span", null, c.type));
        ul.append(li);
      });
      d.append(ul);
      list.append(d);
    });
  } catch {
    list.replaceChildren(el("p", "muted", "No se pudo cargar el esquema."));
  }
}

async function loadInfo() {
  try {
    const i = await (await fetch("/api/info")).json();
    $("info").textContent = `Modelo ${i.model} · ${i.database} · versión ${i.version} · lecturas hasta ${i.maxRows} filas · cambios hasta ${i.maxWriteRows} filas con confirmación`;
  } catch { /* opcional */ }
}

loadSchema();
loadInfo();
input.focus();
