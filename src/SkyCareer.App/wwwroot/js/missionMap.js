// Leaflet wrapper for the mission market map. Blazor owns the data; this file only draws it.
window.skyMap = (() => {
    const maps = {};

    // labels: translated layer names { dark, streets, terrain } from MissionMap.razor.
    function init(elementId, dotNetRef, labels) {
        if (maps[elementId]) return;
        maps[elementId] = {
            map: createMap(elementId, labels),
            dotNetRef,
            live: null,
            pins: [],
            fitted: false
        };
        maps[elementId].layers = L.layerGroup().addTo(maps[elementId].map);
    }

    // A Leaflet map with the keyless base layers and a layer switch.
    function createMap(elementId, labels) {
        // Canvas renderer with a click tolerance so thin route lines are easy to hit.
        const map = L.map(elementId, { worldCopyJump: true, zoomControl: true, renderer: L.canvas({ tolerance: 8 }) }).setView([50, 10], 5);
        // Keyless tile sources only (CARTO's basemaps now require an API key). Dark is the default to match the app.
        const t = labels || {};
        const dark = t.dark || 'Dark', streets = t.streets || 'Streets', terrain = t.terrain || 'Terrain';
        const baseLayers = {
            [dark]: L.tileLayer('https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/World_Dark_Gray_Base/MapServer/tile/{z}/{y}/{x}', {
                maxZoom: 16,
                attribution: 'Tiles &copy; Esri &mdash; Esri, DeLorme, NAVTEQ'
            }),
            [streets]: L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
                maxZoom: 19,
                attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>'
            }),
            [terrain]: L.tileLayer('https://{s}.tile.opentopomap.org/{z}/{x}/{y}.png', {
                maxZoom: 17,
                subdomains: 'abc',
                attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a>, SRTM | &copy; <a href="https://opentopomap.org">OpenTopoMap</a> (CC-BY-SA)'
            })
        };
        baseLayers[dark].addTo(map);
        L.control.layers(baseLayers, null, { position: 'topright' }).addTo(map);
        return map;
    }

    // Airport picker (hubs page): the network (hubs, routes) plus candidate airports of the current view. Blazor asks for
    // the candidates whenever the view changes (OnViewChanged) and gets clicks back (OnAirportPicked, OnHubClicked).
    function initPicker(elementId, dotNetRef, labels) {
        if (maps[elementId]) return;
        const map = createMap(elementId, labels);
        const m = maps[elementId] = {
            map, dotNetRef, picker: true, fitted: false, timer: null,
            candidates: L.layerGroup().addTo(map),
            network: L.layerGroup().addTo(map)
        };
        map.on('moveend', () => {
            clearTimeout(m.timer);
            m.timer = setTimeout(() => reportView(m), 250);
        });
    }

    function reportView(m) {
        const b = m.map.getBounds();
        m.dotNetRef.invokeMethodAsync('OnViewChanged', b.getSouth(), b.getWest(), b.getNorth(), b.getEast(), m.map.getZoom());
    }

    // data: { hubs: [{ ident, lat, lon, label, main }], routes: [{ from, to, label }] }. Zooms to the hubs the first time.
    function setNetwork(elementId, data) {
        const m = maps[elementId];
        if (!m) return;
        m.network.clearLayers();
        const bounds = [];
        for (const r of data.routes) {
            L.polyline([r.from, r.to], { color: '#ffb300', weight: 3, opacity: 0.9, interactive: false }).addTo(m.network);
            L.circleMarker(r.to, { radius: 5, color: '#ffffff', weight: 1.5, fillColor: '#ffb300', fillOpacity: 1 })
                .addTo(m.network).bindTooltip(r.label);
            bounds.push(r.from, r.to);
        }
        // Hubs are DOM markers in the marker pane, above the canvas with the candidates, so a candidate next to a hub
        // never takes the hub's click.
        for (const h of data.hubs) {
            const size = h.main ? 20 : 16;
            const icon = L.divIcon({
                className: 'sc-hub-pin', iconSize: [size, size], iconAnchor: [size / 2, size / 2],
                html: `<div style="width:${size}px;height:${size}px;box-sizing:border-box;border-radius:50%;border:2.5px solid #fff;background:${h.main ? '#ffb300' : '#ff8f00'};cursor:pointer"></div>`
            });
            const marker = L.marker([h.lat, h.lon], { icon, zIndexOffset: 1000 }).addTo(m.network);
            marker.bindTooltip(h.label, { permanent: true, direction: 'right', offset: [size / 2, 0] });
            marker.on('click', () => m.dotNetRef.invokeMethodAsync('OnHubClicked', h.ident));
            bounds.push([h.lat, h.lon]);
        }
        // The page may draw before its hubs are loaded: zoom once there is something to show.
        if (!m.fitted && bounds.length > 0) {
            m.fitted = true;
            if (bounds.length > 1) m.map.fitBounds(bounds, { padding: [40, 40], maxZoom: 7 });
            else m.map.setView(bounds[0], 6);
            reportView(m);
        }
    }

    // list: [{ ident, lat, lon, size (0 small … 2 large), color, label }]; selected: ident or null.
    function setCandidates(elementId, list, selected) {
        const m = maps[elementId];
        if (!m) return;
        m.candidates.clearLayers();
        for (const a of list) {
            const chosen = a.ident === selected;
            const marker = L.circleMarker([a.lat, a.lon], {
                radius: 3 + a.size * 1.5 + (chosen ? 3 : 0), color: chosen ? '#ffffff' : a.color, weight: chosen ? 3 : 1,
                fillColor: a.color, fillOpacity: chosen ? 1 : 0.75
            }).addTo(m.candidates);
            marker.bindTooltip(a.label);
            marker.on('click', () => m.dotNetRef.invokeMethodAsync('OnAirportPicked', a.ident));
        }
    }

    // Aircraft markers are drawn above the destination pins, so an aircraft parked at an airport that is also a
    // job destination would swallow the click. Hand such clicks to the pin underneath (within a few pixels).
    function openPinNear(m, latlng) {
        const here = m.map.latLngToContainerPoint(latlng);
        let best = null, bestDist = Infinity;
        for (const pin of m.pins) {
            const d = here.distanceTo(m.map.latLngToContainerPoint(pin.getLatLng()));
            if (d <= pin.getRadius() + 8 && d < bestDist) { best = pin; bestDist = d; }
        }
        if (best) best.openPopup();
    }

    // All popup text comes from mission data; escape it before building HTML.
    function esc(s) {
        return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    }

    // labels: translated popup texts { accept, accepted, show, oneJob, jobs ("{0}" = count) } from MissionMap.razor.
    function popupHtml(group, labels) {
        const t = labels || {};
        const items = group.offers.map(o => `
            <div class="sc-pop-item${o.selected ? ' sc-pop-selected' : ''}">
                <div class="sc-pop-title"><span style="color:${esc(o.color)}">●</span> ${esc(o.title)}
                    <span class="sc-pop-pay">${esc(o.payout)}</span></div>
                ${o.details.map(d => `<div class="sc-pop-line">${esc(d)}</div>`).join('')}
                <div class="sc-pop-actions">
                    ${o.canAccept ? `<button type="button" class="sc-pop-btn sc-pop-primary" data-action="accept" data-id="${esc(o.id)}">${esc(t.accept || 'Accept')}</button>` : `<span class="sc-pop-line">${esc(t.accepted || 'accepted')}</span>`}
                    <button type="button" class="sc-pop-btn" data-action="show" data-id="${esc(o.id)}">${esc(t.show || 'Show in list')}</button>
                </div>
            </div>`).join('');
        return `<div class="sc-pop">
            <div class="sc-pop-head">${esc(group.destIdent)} · ${esc(group.destName)}</div>
            <div class="sc-pop-sub">${esc(group.offers.length === 1 ? (t.oneJob || '1 job') : (t.jobs || '{0} jobs').replace('{0}', group.offers.length))}</div>
            <div class="sc-pop-list">${items}</div>
        </div>`;
    }

    // Southwest and northeast corner of the square around a search circle.
    function circleCorners(c) {
        const dLat = c.radiusNm / 60, dLon = dLat / Math.max(0.01, Math.cos(c.lat * Math.PI / 180));
        return [[c.lat - dLat, c.lon - dLon], [c.lat + dLat, c.lon + dLon]];
    }

    function searchCircle(c, color) {
        return L.circle([c.lat, c.lon], { radius: c.radiusNm * 1852, color, weight: 2, dashArray: '8 6', opacity: 0.95, fillOpacity: 0.06 });
    }

    // The running search: what was searched (a size x size grid of 0/1 from the northwest corner) as a tinted picture over
    // the circle, and the target once it was sighted (the app doesn't send it before).
    function setSearch(elementId, s) {
        const m = maps[elementId];
        if (!m) return;
        if (m.search) { m.search.remove(); m.search = null; }
        if (!s) return;
        m.search = L.layerGroup().addTo(m.map);
        const canvas = document.createElement('canvas');
        canvas.width = canvas.height = s.size;
        const ctx = canvas.getContext('2d');
        ctx.fillStyle = '#4fc3f7';
        for (let i = 0; i < s.searched.length; i++) {
            if (s.searched[i] === '1') ctx.fillRect(i % s.size, Math.floor(i / s.size), 1, 1);
        }
        const corners = circleCorners(s);
        L.imageOverlay(canvas.toDataURL(), corners, { opacity: 0.3, interactive: false }).addTo(m.search);
        const ring = searchCircle(s, '#4fc3f7');
        ring.options.interactive = false;
        ring.addTo(m.search);
        if (s.target) {
            L.circleMarker(s.target, { radius: 8, color: '#ffffff', weight: 2, fillColor: '#ff5252', fillOpacity: 1 })
                .bindTooltip(s.label, { permanent: true, direction: 'right', offset: [8, 0] }).addTo(m.search);
        }
        // A map without jobs follows the search: first the way there, then, once inside, the circle alone.
        if (!m.fitted) {
            m.map.fitBounds(m.live ? [...corners, m.live.getLatLng()] : corners, { padding: [20, 20], maxZoom: 12 });
            m.fitted = true;
            m.zoomToCircle = !s.reached;
        } else if (s.reached && m.zoomToCircle) {
            m.map.fitBounds(corners, { padding: [20, 20], maxZoom: 14 });
            m.zoomToCircle = false;
        }
    }

    function update(elementId, data) {
        const m = maps[elementId];
        if (!m) return;
        m.layers.clearLayers();
        m.pins = [];
        const bounds = [];
        const groups = new Map();

        for (const o of data.offers) {
            bounds.push(o.from, o.to);
            // Only accepted jobs and the selected offer get their route drawn; the others show as destination pins,
            // so a busy market stays readable.
            if (o.accepted || o.selected) {
                const line = L.polyline(o.path || [o.from, o.to], {
                    color: o.color,
                    weight: 4,
                    opacity: 1,
                    dashArray: o.accepted ? null : '6 6'
                }).addTo(m.layers);
                line.bindTooltip(o.label, { sticky: true });
                line.on('click', () => m.dotNetRef.invokeMethodAsync('OnOfferClicked', o.id));
                // Accepted jobs: the arrival radius (3 nm) the settlement checks the parking position against.
                if (o.accepted) {
                    L.circle(o.to, { radius: 5556, color: o.color, weight: 1.5, opacity: 0.9, fillOpacity: 0.08, interactive: false }).addTo(m.layers);
                }
                if (o.circle) {
                    searchCircle(o.circle, o.color).addTo(m.layers).bindTooltip(o.circle.label, { sticky: true });
                    bounds.push(...circleCorners(o.circle));
                }
                // Waypoints of a round trip: small rings along the path.
                for (const p of (o.path || []).slice(1, -1)) {
                    L.circleMarker(p, { radius: 4, color: o.color, weight: 2, fill: false, interactive: false }).addTo(m.layers);
                }
            }

            if (!groups.has(o.destIdent)) groups.set(o.destIdent, { destIdent: o.destIdent, destName: o.destName, to: o.to, offers: [] });
            groups.get(o.destIdent).offers.push(o);
        }

        // One pin per destination; its popup lists every job going there.
        for (const g of groups.values()) {
            const colors = [...new Set(g.offers.map(o => o.color))];
            const count = g.offers.length;
            const pin = L.circleMarker(g.to, {
                radius: 5 + Math.min(count, 6) * 1.2,
                color: '#ffffff',
                weight: g.offers.some(o => o.selected) ? 3 : 1.5,
                fillColor: colors.length === 1 ? colors[0] : '#b0b4c0',
                fillOpacity: 0.95
            }).addTo(m.layers);
            m.pins.push(pin);
            if (count > 1) pin.bindTooltip(String(count), { permanent: true, direction: 'center', className: 'sc-pin-count' });
            else pin.bindTooltip(`${g.destIdent} · ${g.offers[0].title}`);
            pin.bindPopup(() => popupHtml(g, data.labels), { maxWidth: 360, minWidth: 260, className: 'sc-popup' });
            pin.on('popupopen', e => {
                for (const btn of e.popup.getElement().querySelectorAll('button[data-action]')) {
                    btn.addEventListener('click', () => {
                        const id = btn.dataset.id;
                        if (btn.dataset.action === 'accept') {
                            m.dotNetRef.invokeMethodAsync('OnAcceptClicked', id);
                            m.map.closePopup();
                        } else {
                            m.dotNetRef.invokeMethodAsync('OnShowClicked', id);
                        }
                    });
                }
            });
        }

        // Regions in demand this week: a golden outline with a label. Neither takes clicks, so the jobs
        // and pins inside stay clickable.
        for (const e of (data.events || [])) {
            L.rectangle([[e.south, e.west], [e.north, e.east]], {
                color: '#ffc107', weight: 1.5, dashArray: '6 4', fillColor: '#ffc107', fillOpacity: 0.07, interactive: false
            }).addTo(m.layers);
            L.tooltip([e.north, (e.west + e.east) / 2], {
                content: e.label, permanent: true, direction: 'top', offset: [0, 4], className: 'sc-region-label', interactive: false
            }).addTo(m.layers);
        }

        for (const f of data.fleet) {
            const marker = L.circleMarker([f.lat, f.lon], {
                radius: 8,
                color: '#ffffff',
                weight: 2,
                fillColor: f.available ? '#4caf50' : '#f44336',
                fillOpacity: 1
            }).addTo(m.layers);
            marker.bindTooltip(f.label, { permanent: data.fleet.length <= 5, direction: 'right', offset: [8, 0] });
            marker.on('click', () => openPinNear(m, marker.getLatLng()));
            bounds.push([f.lat, f.lon]);
        }

        if (!m.fitted && bounds.length > 0) {
            m.map.fitBounds(bounds, { padding: [30, 30], maxZoom: 8 });
            m.fitted = true;
        }
    }

    function fit(elementId) {
        const m = maps[elementId];
        if (m) m.fitted = false;
    }

    // Regional view around an aircraft: about 180 nm to the north and south on the jobs page's map.
    const focusZoom = 6;

    function focus(elementId, lat, lon) {
        const m = maps[elementId];
        if (!m) return;
        m.fitted = true;
        m.map.setView([lat, lon], focusZoom);
    }

    function setAircraft(elementId, lat, lon, label) {
        const m = maps[elementId];
        if (!m) return;
        if (lat === null) {
            if (m.live) { m.live.remove(); m.live = null; }
            return;
        }
        // Flight path: a point every ~0.2 nm, restarted after a jump (new flight, teleport), at most 2000 points.
        const here = L.latLng(lat, lon);
        if (!m.trail) m.trail = L.polyline([], { color: '#ffeb3b', weight: 2, opacity: 0.8, interactive: false }).addTo(m.map);
        const points = m.trail.getLatLngs();
        const last = points.length ? points[points.length - 1] : null;
        if (!last || last.distanceTo(here) > 50000) m.trail.setLatLngs([here]);
        else if (last.distanceTo(here) > 370) {
            points.push(here);
            if (points.length > 2000) points.shift();
            m.trail.setLatLngs(points);
        }
        if (!m.live) {
            m.live = L.circleMarker([lat, lon], { radius: 7, color: '#ffeb3b', weight: 3, fillColor: '#ff9800', fillOpacity: 1 }).addTo(m.map);
            m.live.on('click', () => openPinNear(m, m.live.getLatLng()));
        }
        m.live.setLatLng([lat, lon]);
        m.live.bindTooltip(label);
    }

    function invalidate(elementId) {
        const m = maps[elementId];
        if (m) m.map.invalidateSize();
    }

    function dispose(elementId) {
        const m = maps[elementId];
        if (!m) return;
        clearTimeout(m.timer);
        m.map.remove();
        delete maps[elementId];
    }

    // Scrolls an element (e.g. a table row) into the middle of the view.
    function scrollToElement(id) {
        document.getElementById(id)?.scrollIntoView({ behavior: 'smooth', block: 'center' });
    }

    return { init, update, fit, focus, setAircraft, setSearch, invalidate, dispose, scrollToElement, initPicker, setNetwork, setCandidates };
})();
