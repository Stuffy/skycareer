// SkyCareer EFB page: polls /api/status once a second and lays out what the app prepared (texts are translated
// server-side). Runs in MSFS' Coherent GT inside the EFB app's iframe, so it sticks to ES2017 (no ?. or ??).
(function () {
  "use strict";

  var POLL_MS = 1000;
  var ROUTE_TIMEOUT_MS = 20000; // longer than the shell gives MSFS (12 s, plus fetching the route)
  var LOST_AFTER = 30; // failed polls (about 30 s) before telling the EFB shell the app is gone
  // tab: null until the first status says which tab the pilot chose last (kept by the app across reloads).
  var state = { tab: null, status: null, failures: 0, announced: false, busy: false, polling: false, scroll: {}, route: null };

  function byId(id) { return document.getElementById(id); }

  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text !== undefined && text !== null) e.textContent = text;
    return e;
  }

  function tell(type) {
    // A plain string, which the shell compares directly.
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

  // Only the shell can reach MSFS' route API: it fetches the route from the app and reports the result there.
  function sendRoute(target) {
    if (!state.status || !state.status.route) return;
    state.route = { since: Date.now(), answer: state.status.route.resultId };
    tell("skycareer-route-" + target);
    render();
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
    renderRoute(s);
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

  function renderRoute(s) {
    var box = byId("route");
    var r = s.route;
    if (!r || state.tab !== "flight") { box.className = "route hidden"; return; }
    box.className = "route";
    var sent = state.route;
    if (sent && r.resultId !== sent.answer) sent = state.route = null;
    var sending = !!sent && Date.now() - sent.since < ROUTE_TIMEOUT_MS;
    byId("r-text").textContent = r.text;
    var result = byId("r-result");
    result.textContent = sending ? s.texts.sending : sent ? r.noAnswer : r.result || "";
    result.className = sending ? "" : sent ? "bad" : r.tone || "";
    var efb = byId("r-efb"), avionics = byId("r-avionics");
    efb.textContent = r.efbButton;
    avionics.textContent = r.avionicsButton;
    efb.disabled = avionics.disabled = sending;
  }

  // Search circle from above, north up: searched part tinted, aircraft as an arrow, the target once the app sends it.
  // Zooms out while the aircraft is still away; further than 4 radii it sits at the edge of the picture.
  function drawSketch(sk) {
    var px = 440, mid = px / 2;
    var canvas = el("canvas", "sketch");
    canvas.width = canvas.height = px;
    var g = canvas.getContext ? canvas.getContext("2d") : null;
    if (!g) return null;
    var a = sk.aircraft, away = Math.max(Math.abs(a.x), Math.abs(a.y));
    var view = Math.min(4, Math.max(1.1, away * 1.12));
    var scale = mid / view;
    function sx(x) { return mid + x * scale; }
    function sy(y) { return mid - y * scale; }

    g.fillStyle = "#1d4d66";
    var cell = 2 / sk.size;
    for (var i = 0; i < sk.searched.length; i++) {
      if (sk.searched.charAt(i) !== "1") continue;
      var x = -1 + (i % sk.size) * cell, y = 1 - Math.floor(i / sk.size) * cell;
      g.fillRect(sx(x), sy(y), cell * scale + 0.6, cell * scale + 0.6);
    }
    g.strokeStyle = "#4fa3ff";
    g.lineWidth = 3;
    g.beginPath();
    g.arc(mid, mid, scale, 0, 2 * Math.PI);
    g.stroke();
    g.beginPath(); // north mark
    g.moveTo(mid, mid - scale);
    g.lineTo(mid, mid - scale + 14);
    g.stroke();
    g.fillStyle = "#4fa3ff";
    g.fillRect(mid - 2, mid - 2, 4, 4);

    if (sk.target) {
      g.fillStyle = "#ef5d5d";
      g.strokeStyle = "#ffffff";
      g.lineWidth = 2;
      g.beginPath();
      g.arc(sx(sk.target.x), sy(sk.target.y), 9, 0, 2 * Math.PI);
      g.fill();
      g.stroke();
    }
    var fit = away > view * 0.95 ? view * 0.95 / away : 1;
    g.save();
    g.translate(sx(a.x * fit), sy(a.y * fit));
    g.rotate(sk.headingDeg * Math.PI / 180);
    g.fillStyle = "#f0b429";
    g.beginPath();
    g.moveTo(0, -15);
    g.lineTo(10, 12);
    g.lineTo(0, 6);
    g.lineTo(-10, 12);
    g.closePath();
    g.fill();
    g.restore();
    return canvas;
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
      if (section.sketch) {
        var sketch = null;
        try { sketch = drawSketch(section.sketch); } catch (e) { /* the rows say it too */ }
        if (sketch) box.appendChild(sketch);
      }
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
  byId("r-efb").addEventListener("click", function () { sendRoute("efb"); });
  byId("r-avionics").addEventListener("click", function () { sendRoute("avionics"); });
  byId("w-settle").addEventListener("click", function () {
    post("/api/settle", { contractId: byId("w-settle").getAttribute("data-contract") });
  });

  loop();
})();
