// SkyCareer EFB page: polls /api/status once a second and lays out what the app prepared (texts are translated
// server-side). Runs in MSFS' Coherent GT inside the EFB app's iframe, so it sticks to ES2017 (no ?. or ??).
(function () {
  "use strict";

  var POLL_MS = 1000;
  var LOST_AFTER = 30; // failed polls (about 30 s) before telling the EFB shell the app is gone
  // tab: null until the first status says which tab the pilot chose last (kept by the app across reloads).
  var state = { tab: null, status: null, failures: 0, announced: false, busy: false, polling: false, scroll: {} };

  function byId(id) { return document.getElementById(id); }

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = text;
    return e;
  }

  function tell(type) {
    // A plain string: Coherent GT didn't deliver object messages to the shell (it never saw "ready" and reloaded every 30 s).
    try { if (window.parent && window.parent !== window) window.parent.postMessage(type, "*"); } catch (e) { /* no parent */ }
  }

  function post(url, body) {
    state.busy = true;
    render();
    // text/plain keeps this a simple request (no CORS preflight in Coherent).
    return send(url, body).then(function () { state.busy = false; poll(); });
  }

  function send(url, body) {
    return fetch(url, { method: "POST", headers: { "Content-Type": "text/plain" }, body: JSON.stringify(body) })
      .catch(function () { /* best effort */ });
  }

  function selectTab(id) {
    var content = byId("content");
    if (state.tab) state.scroll[state.tab] = content.scrollTop;
    state.tab = id;
    send("/api/tab", { tab: id });
    render();
    content.scrollTop = state.scroll[id] || 0;
  }

  // One request at a time: a slow answer (sim stutter, busy app) must not pile up requests.
  function poll() {
    if (state.polling) return;
    state.polling = true;
    fetch("/api/status", { cache: "no-store" })
      .then(function (r) { if (!r.ok) throw new Error(String(r.status)); return r.json(); })
      .then(function (s) {
        state.status = s;
        state.failures = 0;
        if (state.tab === null) state.tab = s.tab || "flight";
        if (!state.announced) {
          state.announced = true;
          tell("skycareer-ready");
          send("/api/hello", { reason: location.search || "direct", agent: navigator.userAgent });
        }
        render();
      })
      .catch(function () {
        state.failures++;
        if (state.failures === LOST_AFTER) { state.announced = false; tell("skycareer-lost"); }
        render();
      })
      .then(function () { state.polling = false; });
  }

  function loop() {
    poll();
    setTimeout(loop, POLL_MS);
  }

  function render() {
    var s = state.status;
    if (!s) return;
    document.documentElement.lang = s.language || "en";

    var notice = byId("notice");
    var noticeText = state.failures >= 3 ? s.texts.offline : s.notice;
    notice.textContent = noticeText || "";
    notice.className = noticeText ? "notice" : "notice hidden";

    renderHeader(s);
    renderEvent(s);
    renderWaiting(s);
    renderTabs(s);
    renderContent(s);
  }

  function renderHeader(s) {
    var h = s.header;
    byId("h-title").textContent = h ? h.title : s.texts.title;
    byId("h-route").textContent = h ? [h.route, h.subtitle].filter(Boolean).join(" · ") : "";
    byId("h-phase").textContent = h ? h.phase : "";
    var light = byId("h-light");
    light.innerHTML = "";
    if (h && h.light) {
      light.appendChild(el("span", "dot " + h.light));
      light.appendChild(el("span", null, h.lightText));
    }
  }

  function renderEvent(s) {
    var box = byId("event");
    var e = s.event;
    if (!e) { box.className = "event hidden"; return; }
    box.className = "event";
    byId("e-title").textContent = e.title;
    byId("e-message").textContent = e.message;
    byId("e-countdown").textContent = e.countdown;
    var accept = byId("e-accept"), decline = byId("e-decline");
    accept.textContent = state.busy ? s.texts.sending : e.accept;
    decline.textContent = e.decline;
    accept.disabled = decline.disabled = state.busy;
  }

  function renderWaiting(s) {
    var box = byId("waiting");
    var w = s.waiting;
    if (!w) { box.className = "waiting hidden"; return; }
    box.className = "waiting";
    byId("w-text").textContent = w.text;
    var button = byId("w-settle");
    button.textContent = state.busy ? s.texts.sending : w.button;
    button.disabled = state.busy;
    button.setAttribute("data-contract", w.contractId);
  }

  function renderTabs(s) {
    var nav = byId("tabs");
    nav.innerHTML = "";
    s.tabs.forEach(function (t) {
      var tab = el("div", t.id === state.tab ? "tab active" : "tab", t.title);
      tab.addEventListener("click", function () { selectTab(t.id); });
      nav.appendChild(tab);
    });
  }

  function renderContent(s) {
    var content = byId("content");
    var scroll = content.scrollTop;
    content.innerHTML = "";
    var tab = null;
    s.tabs.forEach(function (t) { if (t.id === state.tab) tab = t; });
    if (!tab || tab.sections.length === 0) {
      content.appendChild(el("div", "empty", state.tab === "flight" || !s.header ? s.texts.noJob : "–"));
      return;
    }
    tab.sections.forEach(function (section) {
      var box = el("div", "section");
      box.appendChild(el("div", "section-title", section.title));
      section.rows.forEach(function (r) {
        var row = el("div", "row");
        row.appendChild(el("span", "row-label", r.label));
        row.appendChild(el("span", "row-value" + (r.tone ? " " + r.tone : ""), r.value));
        box.appendChild(row);
      });
      (section.notes || []).forEach(function (n) {
        box.appendChild(el("div", "note" + (n.tone ? " " + n.tone : ""), n.text));
      });
      content.appendChild(box);
    });
    content.scrollTop = scroll;
  }

  byId("e-accept").addEventListener("click", function () { post("/api/event", { accept: true }); });
  byId("e-decline").addEventListener("click", function () { post("/api/event", { accept: false }); });
  byId("w-settle").addEventListener("click", function () {
    post("/api/settle", { contractId: byId("w-settle").getAttribute("data-contract") });
  });

  loop();
})();
