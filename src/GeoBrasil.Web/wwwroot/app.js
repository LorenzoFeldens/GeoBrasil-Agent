"use strict";

// ---------------------------------------------------------------------------------------------
// Conversation id lives in sessionStorage: the history survives reloads for as long as the tab
// lives, and a new tab starts a fresh chat. The server keeps the transcript and agent session.
// ---------------------------------------------------------------------------------------------
const STORAGE_KEY = "geobrasil:conversation";

function storageGet(key) { try { return sessionStorage.getItem(key); } catch { return null; } }
function storageSet(key, value) { try { sessionStorage.setItem(key, value); } catch { /* private mode */ } }

function newConversationId() {
  const id = (crypto.randomUUID && crypto.randomUUID()) ||
    "10000000-1000-4000-8000-100000000000".replace(/[018]/g, c =>
      (c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> c / 4).toString(16));
  storageSet(STORAGE_KEY, id);
  return id;
}

let conversationId = storageGet(STORAGE_KEY) || newConversationId();
let controller = null; // AbortController of the in-flight answer

const $ = id => document.getElementById(id);
const els = {
  scroller: $("scroller"), messages: $("messages"), empty: $("empty"), suggestions: $("suggestions"),
  form: $("composer"), input: $("input"), send: $("send"), stop: $("stop"),
  newChat: $("new-chat"), badge: $("model-badge"), banner: $("setup-banner"),
};

const SUGGESTIONS = [
  "Qual a população e o perfil de renda em torno do CEP 01310-100?",
  "Mostre um gráfico da população das 10 cidades com maior população no Rio Grande do Sul",
  "Compare a renda de Campinas com as cidades vizinhas em um gráfico",
  "Gráfico de linha do PIB per capita de Porto Alegre, Curitiba e Florianópolis ao longo dos anos",
  "Qual cidade tem melhor saneamento: Recife, Olinda ou Jaboatão dos Guararapes?",
  "Quais os 10 municípios com menor IDHM da Bahia?",
];

const TOOL_LABELS = {
  lookup_cep: "Consultando CEP",
  get_municipality_profile: "Perfil do município",
  get_socioeconomic_indicators: "Indicadores IBGE",
  list_immediate_region_municipalities: "Municípios da região",
  search_municipality: "Buscando município",
  rank_municipalities: "Ranking estadual",
  get_indicator_history: "Série histórica",
  geocode_address: "Localizando endereço",
  find_nearby_places: "Lugares próximos",
  compute_route: "Calculando rota",
  get_social_programs: "Programas sociais",
  get_federal_transfers: "Transferências federais",
  get_federal_agreements: "Convênios federais",
};

// Extra example questions, shown only when the matching integration is switched on.
const INTEGRATION_SUGGESTIONS = {
  "Google Maps": [
    "Mostre no mapa as escolas e farmácias a até 1 km do CEP 01310-100",
    "Quanto tempo leva de transporte público do CEP 01310-100 até o Aeroporto de Congonhas?",
  ],
  "Portal da Transparência": [
    "Quantas famílias recebem Bolsa Família em Salvador e quanto isso representa da população?",
    "Quais os maiores convênios federais de Pelotas nos últimos 3 anos?",
  ],
};

// ---------------------------------------------------------------------------------------------
// Rendering
// ---------------------------------------------------------------------------------------------
marked.setOptions({ gfm: true, breaks: false });

function renderMarkdown(text) {
  const html = DOMPurify.sanitize(marked.parse(text || ""));
  const tpl = document.createElement("template");
  tpl.innerHTML = html;
  tpl.content.querySelectorAll("table").forEach(t => {          // wide tables scroll instead of the page
    const wrap = document.createElement("div");
    wrap.className = "table-wrap";
    t.replaceWith(wrap);
    wrap.appendChild(t);
  });
  tpl.content.querySelectorAll("a").forEach(a => { a.target = "_blank"; a.rel = "noopener noreferrer"; });
  return tpl.content;
}

function addMessage(role) {
  els.empty.hidden = true;
  const li = document.createElement("li");
  li.className = `msg ${role}`;
  const bubble = document.createElement("div");
  bubble.className = "bubble";
  li.appendChild(bubble);
  els.messages.appendChild(li);
  return bubble;
}

function addUserMessage(text) {
  addMessage("user").textContent = text;
}

/** Builds an assistant bubble whose content arrives as segments: text, tool, chart, error. */
function createAssistantView() {
  const bubble = addMessage("assistant");
  let textEl = null, textBuffer = "", toolsEl = null, typingEl = null, frame = 0;

  const flushText = () => {
    frame = 0;
    if (textEl) textEl.replaceChildren(renderMarkdown(textBuffer));
    scrollToBottom();
  };
  // Render any pending text now, so the next tool chip / chart starts a new block after it.
  const closeText = () => {
    if (frame) { cancelAnimationFrame(frame); flushText(); }
    textEl = null;
  };

  return {
    bubble,
    typing(on) {
      if (on && !typingEl) {
        typingEl = document.createElement("div");
        typingEl.className = "typing";
        typingEl.innerHTML = "<span></span><span></span><span></span>";
        bubble.appendChild(typingEl);
      } else if (!on && typingEl) {
        typingEl.remove(); typingEl = null;
      }
    },
    text(delta) {
      if (!textEl) {
        textEl = document.createElement("div");
        textEl.className = "md";
        bubble.insertBefore(textEl, typingEl);
        textBuffer = "";
        toolsEl = null;
      }
      textBuffer += delta;
      if (!frame) frame = requestAnimationFrame(flushText);
    },
    tool(name, args) {
      closeText();
      if (!toolsEl) {
        toolsEl = document.createElement("div");
        toolsEl.className = "tools";
        bubble.insertBefore(toolsEl, typingEl);
      }
      const chip = document.createElement("span");
      chip.className = "tool";
      chip.title = `${name} ${args || ""}`;
      chip.append(TOOL_LABELS[name] || name);
      if (args) {
        const a = document.createElement("span");
        a.className = "args";
        a.textContent = formatArgs(args);
        chip.appendChild(a);
      }
      toolsEl.appendChild(chip);
      scrollToBottom();
    },
    chart(spec) {
      closeText();
      const card = renderChart(spec);
      bubble.insertBefore(card, typingEl);
      toolsEl = null;
      scrollToBottom();
    },
    map(spec) {
      closeText();
      bubble.insertBefore(renderMap(spec), typingEl);
      toolsEl = null;
      scrollToBottom();
    },
    error(message) {
      closeText();
      const e = document.createElement("div");
      e.className = "error";
      e.textContent = message;
      bubble.insertBefore(e, typingEl);
    },
    finish() {
      closeText();
      this.typing(false);
      if (!bubble.childElementCount) bubble.closest("li").remove();
    },
  };
}

function formatArgs(args) {
  try {
    const obj = JSON.parse(args);
    return Object.values(obj).map(v => Array.isArray(v) ? v.join(", ") : String(v)).join(" · ");
  } catch { return args; }
}

function scrollToBottom() {
  const s = els.scroller;
  if (s.scrollHeight - s.scrollTop - s.clientHeight < 220) s.scrollTop = s.scrollHeight;
}

// ---------------------------------------------------------------------------------------------
// Charts (Chart.js). Colors: categorical slots in fixed order, separate light/dark steps.
// Text always uses ink tokens, never the series color.
// ---------------------------------------------------------------------------------------------
const PALETTE = {
  light: ["#2a78d6", "#eb6834", "#1baf7a", "#eda100", "#e87ba4", "#008300", "#6250d6", "#e34948"],
  dark:  ["#3987e5", "#d95926", "#199e70", "#c98500", "#d55181", "#0ca30c", "#9085e9", "#e66767"],
};
const darkQuery = window.matchMedia("(prefers-color-scheme: dark)");
const charts = new Set(); // { spec, card, chart }

const nf = new Intl.NumberFormat("pt-BR", { maximumFractionDigits: 2 });
const nfCompact = new Intl.NumberFormat("pt-BR", { notation: "compact", maximumFractionDigits: 1 });

function cssVar(name) { return getComputedStyle(document.documentElement).getPropertyValue(name).trim(); }

function formatValue(v, unit) {
  if (v == null || Number.isNaN(v)) return "–";
  const n = nf.format(v);
  if (!unit) return n;
  if (unit === "R$") return `R$ ${n}`;
  if (unit === "%") return `${n}%`;
  return `${n} ${unit}`;
}

function alpha(hex, a) {
  const n = parseInt(hex.slice(1), 16);
  return `rgba(${n >> 16 & 255}, ${n >> 8 & 255}, ${n & 255}, ${a})`;
}

function buildConfig(spec) {
  const dark = document.documentElement.dataset.theme === "dark" ||
    (document.documentElement.dataset.theme !== "light" && darkQuery.matches);
  const colors = PALETTE[dark ? "dark" : "light"];
  const ink = cssVar("--ink"), ink2 = cssVar("--ink-2"), muted = cssVar("--muted");
  const grid = cssVar("--grid"), axis = cssVar("--axis"), surface = cssVar("--surface");

  const type = spec.type;
  const isPie = type === "pie" || type === "doughnut";
  const isHorizontal = type === "horizontal_bar";
  const isBar = type === "bar" || type === "stacked_bar" || isHorizontal;
  const isLine = type === "line" || type === "area";
  const multi = spec.series.length > 1;

  const datasets = spec.series.map((s, i) => {
    const color = colors[i % colors.length];
    const base = { label: s.label, data: s.data };
    if (isPie) {
      return { ...base, backgroundColor: spec.labels.map((_, j) => colors[j % colors.length]),
               borderColor: surface, borderWidth: 2, hoverOffset: 6 };
    }
    if (isBar) {
      return { ...base, backgroundColor: color, hoverBackgroundColor: color,
               borderRadius: 4, borderSkipped: "start", borderColor: surface, borderWidth: type === "stacked_bar" ? { top: 2 } : 0,
               maxBarThickness: 36, barPercentage: 0.8, categoryPercentage: multi ? 0.8 : 0.9 };
    }
    if (isLine) {
      return { ...base, borderColor: color, backgroundColor: type === "area" ? alpha(color, 0.18) : color,
               fill: type === "area" ? "origin" : false, borderWidth: 2, tension: 0.25,
               pointRadius: spec.labels.length > 24 ? 0 : 4, pointHoverRadius: 6,
               pointBackgroundColor: color, pointBorderColor: surface, pointBorderWidth: 2 };
    }
    // radar
    return { ...base, borderColor: color, backgroundColor: alpha(color, 0.15), borderWidth: 2,
             pointRadius: 4, pointBackgroundColor: color, pointBorderColor: surface, pointBorderWidth: 2 };
  });

  const tick = { color: muted, font: { size: 12 } };
  const valueTicks = { ...tick, callback: v => Math.abs(v) >= 10000 ? nfCompact.format(v) : nf.format(v) };
  const categoryTicks = { ...tick, autoSkip: !isHorizontal, maxRotation: 45,
    callback(value) {
      const label = this.getLabelForValue(value);
      return typeof label === "string" && label.length > 22 ? label.slice(0, 21) + "…" : label;
    } };

  const valueAxis = {
    beginAtZero: isBar || type === "area",
    stacked: type === "stacked_bar",
    grid: { color: grid, drawTicks: false }, border: { display: false },
    ticks: valueTicks,
    title: { display: !!(isHorizontal ? spec.xAxisLabel : spec.yAxisLabel) || !!spec.unit, color: ink2,
             text: (isHorizontal ? spec.xAxisLabel : spec.yAxisLabel) || spec.unit || "" },
  };
  const categoryAxis = {
    stacked: type === "stacked_bar",
    grid: { display: false }, border: { color: axis },
    ticks: categoryTicks,
    title: { display: !!(isHorizontal ? spec.yAxisLabel : spec.xAxisLabel), color: ink2,
             text: (isHorizontal ? spec.yAxisLabel : spec.xAxisLabel) || "" },
  };

  const scales = isPie ? {} :
    type === "radar" ? { r: { grid: { color: grid }, angleLines: { color: grid },
                              pointLabels: { color: ink2, font: { size: 12 } },
                              ticks: { color: muted, backdropColor: "transparent", callback: v => nfCompact.format(v) } } } :
    isHorizontal ? { x: valueAxis, y: categoryAxis } : { x: categoryAxis, y: valueAxis };

  return {
    type: isPie ? type : isBar ? "bar" : isLine ? "line" : "radar",
    data: { labels: spec.labels, datasets },
    options: {
      responsive: true, maintainAspectRatio: false, animation: { duration: 350 },
      indexAxis: isHorizontal ? "y" : "x",
      interaction: isLine ? { mode: "index", intersect: false } : { mode: "nearest", intersect: true },
      cutout: type === "doughnut" ? "58%" : undefined,
      plugins: {
        legend: { display: multi || isPie, position: isPie ? "right" : "top", align: "start",
                  labels: { color: ink2, boxWidth: 10, boxHeight: 10, usePointStyle: true, pointStyle: "rectRounded", padding: 14 } },
        tooltip: {
          backgroundColor: surface, titleColor: ink, bodyColor: ink2, borderColor: axis, borderWidth: 1,
          padding: 10, cornerRadius: 8, boxPadding: 4, usePointStyle: true,
          callbacks: {
            label(ctx) {
              const v = ctx.parsed && typeof ctx.parsed === "object" ? (isHorizontal ? ctx.parsed.x : (ctx.parsed.r ?? ctx.parsed.y)) : ctx.parsed;
              const name = isPie ? ctx.label : ctx.dataset.label;
              return ` ${name}: ${formatValue(v, spec.unit)}`;
            },
          },
        },
      },
      scales,
    },
  };
}

function renderChart(spec) {
  const card = document.createElement("figure");
  card.className = "chart-card";

  const head = document.createElement("div");
  head.className = "chart-head";
  const titles = document.createElement("figcaption");
  const h = document.createElement("h3");
  h.className = "chart-title";
  h.textContent = spec.title;
  titles.appendChild(h);
  const metaParts = [spec.unit && `Unidade: ${spec.unit}`, spec.source && `Fonte: ${spec.source}`].filter(Boolean);
  if (metaParts.length) {
    const meta = document.createElement("p");
    meta.className = "chart-meta";
    meta.textContent = metaParts.join(" · ");
    titles.appendChild(meta);
  }

  const actions = document.createElement("div");
  actions.className = "chart-actions";
  const tableBtn = button("Tabela", "Alternar entre gráfico e tabela");
  tableBtn.setAttribute("aria-pressed", "false");
  tableBtn.onclick = () => {
    const on = card.classList.toggle("show-table");
    tableBtn.setAttribute("aria-pressed", String(on));
  };
  const pngBtn = button("PNG", "Baixar imagem do gráfico");
  actions.append(tableBtn, pngBtn);
  head.append(titles, actions);

  const canvasWrap = document.createElement("div");
  canvasWrap.className = "chart-canvas";
  const isHorizontal = spec.type === "horizontal_bar";
  const height = isHorizontal ? Math.max(220, spec.labels.length * 30 * Math.max(1, spec.series.length * 0.7) + 60)
               : spec.type === "pie" || spec.type === "doughnut" ? 300 : 340;
  canvasWrap.style.height = `${Math.min(height, 1100)}px`;
  const canvas = document.createElement("canvas");
  canvas.setAttribute("role", "img");
  canvas.setAttribute("aria-label", spec.title);
  canvasWrap.appendChild(canvas);

  card.append(head, canvasWrap, buildTable(spec));

  const entry = { spec, card, chart: null };
  // Chart.js needs the canvas in the DOM to measure it.
  requestAnimationFrame(() => { entry.chart = new Chart(canvas, buildConfig(spec)); });
  charts.add(entry);

  pngBtn.onclick = () => {
    if (!entry.chart) return;
    const a = document.createElement("a");
    a.href = entry.chart.toBase64Image("image/png", 1);
    a.download = `${spec.title.replace(/[^\p{L}\p{N}]+/gu, "-").replace(/^-|-$/g, "").toLowerCase() || "grafico"}.png`;
    a.click();
  };
  return card;
}

function buildTable(spec) {
  const wrap = document.createElement("div");
  wrap.className = "chart-table";
  const table = document.createElement("table");
  const thead = table.createTHead().insertRow();
  [""].concat(spec.series.map(s => s.label)).forEach(t => {
    const th = document.createElement("th"); th.textContent = t; thead.appendChild(th);
  });
  const tbody = table.createTBody();
  spec.labels.forEach((label, i) => {
    const row = tbody.insertRow();
    row.insertCell().textContent = label;
    spec.series.forEach(s => { row.insertCell().textContent = formatValue(s.data[i], spec.unit); });
  });
  wrap.appendChild(table);
  return wrap;
}

function button(text, title) {
  const b = document.createElement("button");
  b.type = "button"; b.textContent = text; b.title = title;
  return b;
}

// Redraw charts with the other mode's steps when the color scheme changes.
darkQuery.addEventListener("change", () => {
  for (const entry of charts) {
    if (!entry.card.isConnected) { entry.chart?.destroy(); charts.delete(entry); continue; }
    entry.chart?.destroy();
    entry.chart = new Chart(entry.card.querySelector("canvas"), buildConfig(entry.spec));
  }
});

// ---------------------------------------------------------------------------------------------
// Maps: the image comes from our server (/api/maps/static), which calls Google with the key.
// ---------------------------------------------------------------------------------------------
function markerLabel(i) { return i < 9 ? String(i + 1) : String.fromCharCode(65 + i - 9); }

function base64Url(text) {
  const bytes = new TextEncoder().encode(text);
  let binary = "";
  bytes.forEach(b => { binary += String.fromCharCode(b); });
  return btoa(binary).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function renderMap(spec) {
  const card = document.createElement("figure");
  card.className = "chart-card map-card";

  const head = document.createElement("div");
  head.className = "chart-head";
  const caption = document.createElement("figcaption");
  const h = document.createElement("h3");
  h.className = "chart-title";
  h.textContent = spec.title;
  const meta = document.createElement("p");
  meta.className = "chart-meta";
  meta.textContent = "Fonte: Google Maps";
  caption.append(h, meta);

  const actions = document.createElement("div");
  actions.className = "chart-actions";
  const open = document.createElement("a");
  open.className = "chart-link";
  open.href = `https://www.google.com/maps/search/?api=1&query=${spec.centerLatitude},${spec.centerLongitude}`;
  open.target = "_blank"; open.rel = "noopener noreferrer";
  open.textContent = "Abrir no Google Maps";
  actions.appendChild(open);
  head.append(caption, actions);

  const img = document.createElement("img");
  img.className = "map-img";
  img.alt = spec.title;
  img.loading = "lazy";
  img.src = `/api/maps/static?spec=${base64Url(JSON.stringify(spec))}`;
  img.onerror = () => {
    const err = document.createElement("div");
    err.className = "error";
    err.textContent = "Não foi possível carregar o mapa. Verifique se a Maps Static API está ativada para a chave do Google.";
    img.replaceWith(err);
  };

  const legend = document.createElement("ol");
  legend.className = "map-legend";
  const center = document.createElement("li");
  center.innerHTML = '<span class="pin pin-center" aria-hidden="true"></span>';
  center.append("Ponto de referência");
  legend.appendChild(center);
  (spec.markers || []).forEach((m, i) => {
    const li = document.createElement("li");
    const pin = document.createElement("span");
    pin.className = "pin";
    pin.textContent = markerLabel(i);
    li.append(pin, m.name);
    legend.appendChild(li);
  });

  card.append(head, img, legend);
  return card;
}

// ---------------------------------------------------------------------------------------------
// Server communication
// ---------------------------------------------------------------------------------------------
async function loadInfo() {
  try {
    const info = await (await fetch("/api/info")).json();
    if (info.error) {
      els.banner.hidden = false;
      els.banner.innerHTML = "";
      const strong = document.createElement("strong");
      strong.textContent = "Modelo não configurado. ";
      els.banner.append(strong, info.error, " Defina ");
      const code = document.createElement("code");
      code.textContent = "ANTHROPIC_API_KEY";
      els.banner.append(code, " (ou OPENAI_API_KEY) e reinicie o servidor.");
    } else {
      els.badge.hidden = false;
      els.badge.textContent = `${info.provider} · ${info.model}`;
    }
    if (info.integrations) {
      els.badge.title = `Fontes de dados: ${info.integrations.join(", ")}`;
      for (const [name, questions] of Object.entries(INTEGRATION_SUGGESTIONS)) {
        if (info.integrations.includes(name)) questions.forEach(addSuggestion);
      }
    }
  } catch { /* server down: the first send will show the error */ }
}

async function loadHistory() {
  const res = await fetch(`/api/conversations/${conversationId}`);
  if (!res.ok) return;
  const { messages } = await res.json();
  for (const m of messages) {
    if (m.role === "user") { addUserMessage(m.segments.map(s => s.text).join("")); continue; }
    const view = createAssistantView();
    for (const s of m.segments) {
      if (s.kind === "text") view.text(s.text);
      else if (s.kind === "tool") view.tool(s.tool, s.args);
      else if (s.kind === "chart") view.chart(s.chart);
      else if (s.kind === "map") view.map(s.map);
      else if (s.kind === "error") view.error(s.text);
    }
    view.finish();
  }
  els.scroller.scrollTop = els.scroller.scrollHeight;
}

async function send(text) {
  addUserMessage(text);
  const view = createAssistantView();
  view.typing(true);
  setBusy(true);
  els.scroller.scrollTop = els.scroller.scrollHeight;

  controller = new AbortController();
  try {
    const res = await fetch(`/api/conversations/${conversationId}/messages`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ text }),
      signal: controller.signal,
    });
    if (!res.ok || !res.body) {
      let message = `Erro ${res.status}`;
      try { const body = await res.json(); message = body.error || body.detail || message; } catch { }
      view.error(message);
      return;
    }

    const reader = res.body.pipeThrough(new TextDecoderStream()).getReader();
    let buffer = "";
    for (;;) {
      const { value, done } = await reader.read();
      if (done) break;
      buffer += value;
      let sep;
      while ((sep = buffer.indexOf("\n\n")) >= 0) {
        const raw = buffer.slice(0, sep);
        buffer = buffer.slice(sep + 2);
        handleEvent(view, raw);
      }
    }
  } catch (err) {
    if (err.name !== "AbortError") view.error(`Falha de conexão: ${err.message}`);
  } finally {
    view.finish();
    setBusy(false);
    controller = null;
    els.input.focus();
  }
}

function handleEvent(view, raw) {
  let event = "message", data = "";
  for (const line of raw.split("\n")) {
    if (line.startsWith("event:")) event = line.slice(6).trim();
    else if (line.startsWith("data:")) data += line.slice(5).trim();
  }
  const payload = data ? JSON.parse(data) : {};
  switch (event) {
    case "text": view.text(payload.delta); break;
    case "tool": view.tool(payload.tool, payload.args); break;
    case "chart": view.chart(payload); break;
    case "map": view.map(payload); break;
    case "error": view.error(payload.message); break;
  }
}

function setBusy(busy) {
  els.send.hidden = busy;
  els.stop.hidden = !busy;
  els.input.disabled = false;
  els.newChat.disabled = busy;
  updateSendState();
}

function updateSendState() {
  els.send.disabled = !els.input.value.trim();
}

function autosize() {
  els.input.style.height = "auto";
  els.input.style.height = `${Math.min(els.input.scrollHeight, 180)}px`;
}

// ---------------------------------------------------------------------------------------------
// Wiring
// ---------------------------------------------------------------------------------------------
els.form.addEventListener("submit", e => {
  e.preventDefault();
  const text = els.input.value.trim();
  if (!text || controller) return;
  els.input.value = "";
  autosize(); updateSendState();
  send(text);
});

els.input.addEventListener("keydown", e => {
  if (e.key === "Enter" && !e.shiftKey && !e.isComposing) {
    e.preventDefault();
    els.form.requestSubmit();
  }
});
els.input.addEventListener("input", () => { autosize(); updateSendState(); });

els.stop.addEventListener("click", () => controller?.abort());

els.newChat.addEventListener("click", async () => {
  if (controller) return;
  fetch(`/api/conversations/${conversationId}`, { method: "DELETE" }).catch(() => { });
  conversationId = newConversationId();
  for (const entry of charts) entry.chart?.destroy();
  charts.clear();
  els.messages.replaceChildren();
  els.empty.hidden = false;
  els.input.focus();
});

function addSuggestion(text) {
  const b = button(text, "Enviar esta pergunta");
  b.className = "suggestion";
  b.onclick = () => { if (!controller) send(text); };
  els.suggestions.appendChild(b);
}
SUGGESTIONS.forEach(addSuggestion);

updateSendState();
loadInfo();
loadHistory().finally(() => els.input.focus());
