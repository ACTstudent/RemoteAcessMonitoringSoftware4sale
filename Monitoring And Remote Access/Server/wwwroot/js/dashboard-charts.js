(function () {
    'use strict';

    var SVG_NS = 'http://www.w3.org/2000/svg';
    var tooltipEl = null;

    function svg(tag, attrs) {
        var el = document.createElementNS(SVG_NS, tag);
        if (attrs) {
            Object.keys(attrs).forEach(function (k) {
                if (attrs[k] !== null && attrs[k] !== undefined) {
                    el.setAttribute(k, String(attrs[k]));
                }
            });
        }
        return el;
    }

    function htmlEl(tag, className, text) {
        var el = document.createElement(tag);
        if (className) el.className = className;
        if (text !== undefined && text !== null) el.textContent = String(text);
        return el;
    }

    function ensureTooltip() {
        if (tooltipEl) return tooltipEl;
        tooltipEl = htmlEl('div', 'cams-chart-tooltip', '');
        tooltipEl.setAttribute('role', 'status');
        tooltipEl.hidden = true;
        document.body.appendChild(tooltipEl);
        return tooltipEl;
    }

    function showTooltip(evt, title, lines) {
        var tip = ensureTooltip();
        tip.replaceChildren();
        if (title) {
            tip.appendChild(htmlEl('div', 'cams-chart-tooltip-title', title));
        }
        (lines || []).forEach(function (line) {
            var row = htmlEl('div', 'cams-chart-tooltip-row');
            if (line.color) {
                var dot = htmlEl('span', 'cams-chart-dot');
                dot.style.backgroundColor = line.color;
                row.appendChild(dot);
            }
            row.appendChild(htmlEl('span', 'cams-chart-tooltip-label', line.label + ':'));
            row.appendChild(htmlEl('strong', 'cams-chart-tooltip-val', line.value));
            tip.appendChild(row);
        });
        tip.hidden = false;

        var rect = evt && evt.currentTarget && evt.currentTarget.getBoundingClientRect
            ? evt.currentTarget.getBoundingClientRect()
            : null;
        var x = evt && typeof evt.clientX === 'number' && evt.clientX > 0
            ? evt.clientX
            : (rect ? rect.left + rect.width / 2 : 0);
        var y = evt && typeof evt.clientY === 'number' && evt.clientY > 0
            ? evt.clientY
            : (rect ? rect.top : 0);

        var tipRect = tip.getBoundingClientRect();
        var left = Math.min(window.innerWidth - tipRect.width - 12, Math.max(12, x + 12));
        var top = Math.max(12, y - tipRect.height - 12);
        tip.style.left = left + 'px';
        tip.style.top = top + 'px';
    }

    function hideTooltip() {
        if (tooltipEl) tooltipEl.hidden = true;
    }

    function niceMax(rawMax) {
        if (rawMax <= 0) return 4;
        if (rawMax <= 4) return 4;
        var mag = Math.pow(10, Math.floor(Math.log10(rawMax)));
        var norm = rawMax / mag;
        var step = norm <= 1.5 ? 1.5 : norm <= 2 ? 2 : norm <= 3 ? 3 : norm <= 5 ? 5 : 10;
        var nice = Math.ceil(step * mag);
        return Math.max(4, nice);
    }

    function renderCartesianGrid(root, pad, plotW, plotH, maxVal, labels) {
        var ticks = 4;
        for (var i = 0; i <= ticks; i++) {
            var frac = i / ticks;
            var y = pad.top + plotH - frac * plotH;
            var val = Math.round(frac * maxVal);
            root.appendChild(svg('line', {
                x1: pad.left,
                y1: y,
                x2: pad.left + plotW,
                y2: y,
                'class': i === 0 ? 'cams-chart-axis' : 'cams-chart-grid'
            }));
            var label = svg('text', {
                x: pad.left - 8,
                y: y + 4,
                'text-anchor': 'end',
                'class': 'cams-chart-tick'
            });
            label.textContent = String(val);
            root.appendChild(label);
        }

        var count = labels.length;
        for (var j = 0; j < count; j++) {
            var x = count === 1
                ? pad.left + plotW / 2
                : pad.left + (j + 0.5) * (plotW / count);
            var xLabel = svg('text', {
                x: x,
                y: pad.top + plotH + 20,
                'text-anchor': 'middle',
                'class': 'cams-chart-tick'
            });
            xLabel.textContent = labels[j];
            root.appendChild(xLabel);
        }
    }

    function appendLegend(host, items) {
        var legend = htmlEl('div', 'cams-chart-legend');
        items.forEach(function (item) {
            var chip = htmlEl('span', 'cams-chart-legend-item');
            var dot = htmlEl('span', 'cams-chart-dot');
            dot.style.backgroundColor = item.color;
            chip.appendChild(dot);
            chip.appendChild(htmlEl('span', '', item.name));
            legend.appendChild(chip);
        });
        host.appendChild(legend);
    }

    function renderLineArea(host, data) {
        var labels = data.labels || [];
        var series = data.series || [];
        var unit = data.unit || '';
        appendLegend(host, series);

        var maxRaw = 0;
        series.forEach(function (s) {
            (s.values || []).forEach(function (v) { if (v > maxRaw) maxRaw = v; });
        });
        var maxVal = niceMax(maxRaw);

        var W = 580, H = 220;
        var pad = { top: 16, right: 16, bottom: 32, left: 40 };
        var plotW = W - pad.left - pad.right;
        var plotH = H - pad.top - pad.bottom;

        var root = svg('svg', {
            viewBox: '0 0 ' + W + ' ' + H,
            'class': 'cams-chart-svg',
            role: 'img',
            'aria-label': data.ariaLabel || 'Line chart'
        });

        var defs = svg('defs');
        series.forEach(function (s, idx) {
            var grad = svg('linearGradient', { id: 'camsGrad_' + host.id + '_' + idx, x1: '0', y1: '0', x2: '0', y2: '1' });
            grad.appendChild(svg('stop', { offset: '0%', 'stop-color': s.color, 'stop-opacity': '0.26' }));
            grad.appendChild(svg('stop', { offset: '100%', 'stop-color': s.color, 'stop-opacity': '0.02' }));
            defs.appendChild(grad);
        });
        root.appendChild(defs);

        renderCartesianGrid(root, pad, plotW, plotH, maxVal, labels);

        var n = Math.max(1, labels.length);
        function xFor(i) {
            return n === 1 ? pad.left + plotW / 2 : pad.left + (i + 0.5) * (plotW / n);
        }
        function yFor(v) {
            return pad.top + plotH - (Math.max(0, v) / maxVal) * plotH;
        }

        series.forEach(function (s, idx) {
            var vals = s.values || [];
            if (vals.length === 0) return;

            var pts = vals.map(function (v, i) { return [xFor(i), yFor(v)]; });
            var lineD = pts.map(function (p, i) {
                return (i === 0 ? 'M ' : 'L ') + p[0].toFixed(1) + ' ' + p[1].toFixed(1);
            }).join(' ');
            var areaD = lineD +
                ' L ' + pts[pts.length - 1][0].toFixed(1) + ' ' + (pad.top + plotH) +
                ' L ' + pts[0][0].toFixed(1) + ' ' + (pad.top + plotH) + ' Z';

            root.appendChild(svg('path', {
                d: areaD,
                fill: 'url(#camsGrad_' + host.id + '_' + idx + ')'
            }));
            root.appendChild(svg('path', {
                d: lineD,
                fill: 'none',
                stroke: s.color,
                'stroke-width': '2.5',
                'stroke-linecap': 'round',
                'stroke-linejoin': 'round'
            }));

            pts.forEach(function (p, i) {
                root.appendChild(svg('circle', {
                    cx: p[0].toFixed(1),
                    cy: p[1].toFixed(1),
                    r: '4',
                    fill: '#FFFFFF',
                    stroke: s.color,
                    'stroke-width': '2.2'
                }));
            });
        });

        // Interactive hover/focus columns per day
        for (var c = 0; c < n; c++) {
            (function (idx) {
                var colW = plotW / n;
                var x = pad.left + idx * colW;
                var guide = svg('line', {
                    x1: xFor(idx),
                    y1: pad.top,
                    x2: xFor(idx),
                    y2: pad.top + plotH,
                    'class': 'cams-chart-hover-guide'
                });
                guide.style.opacity = '0';
                root.appendChild(guide);

                var hit = svg('rect', {
                    x: x,
                    y: pad.top,
                    width: colW,
                    height: plotH,
                    fill: 'transparent',
                    tabindex: '0',
                    'class': 'cams-chart-hit'
                });

                function activate(e) {
                    guide.style.opacity = '1';
                    var lines = series.map(function (s) {
                        var val = (s.values && s.values[idx]) || 0;
                        return { label: s.name, value: val + (unit ? ' ' + unit : ''), color: s.color };
                    });
                    showTooltip(e, labels[idx], lines);
                }
                function deactivate() {
                    guide.style.opacity = '0';
                    hideTooltip();
                }

                hit.addEventListener('mouseenter', activate);
                hit.addEventListener('mousemove', activate);
                hit.addEventListener('focus', activate);
                hit.addEventListener('mouseleave', deactivate);
                hit.addEventListener('blur', deactivate);
                root.appendChild(hit);
            })(c);
        }

        host.appendChild(root);
    }

    function renderStackedBar(host, data) {
        var labels = data.labels || [];
        var series = data.series || [];
        var extra = data.extraSeries || null;
        var unit = data.unit || 'min';
        var legendItems = series.slice();
        if (extra) legendItems.push(extra);
        appendLegend(host, legendItems);

        var n = Math.max(1, labels.length);
        var maxRaw = 0;
        for (var i = 0; i < n; i++) {
            var sum = 0;
            series.forEach(function (s) { sum += (s.values && s.values[i]) || 0; });
            if (sum > maxRaw) maxRaw = sum;
        }
        var maxVal = niceMax(maxRaw);

        var W = 580, H = 220;
        var pad = { top: 16, right: 16, bottom: 32, left: 42 };
        var plotW = W - pad.left - pad.right;
        var plotH = H - pad.top - pad.bottom;

        var root = svg('svg', {
            viewBox: '0 0 ' + W + ' ' + H,
            'class': 'cams-chart-svg',
            role: 'img',
            'aria-label': data.ariaLabel || 'Stacked bar chart'
        });

        renderCartesianGrid(root, pad, plotW, plotH, maxVal, labels);

        var slotW = plotW / n;
        var barW = Math.min(34, Math.max(14, slotW * 0.52));

        for (var c = 0; c < n; c++) {
            (function (idx) {
                var bx = pad.left + idx * slotW + (slotW - barW) / 2;
                var currentBottom = pad.top + plotH;
                var totalVal = 0;
                series.forEach(function (s) { totalVal += (s.values && s.values[idx]) || 0; });

                if (totalVal === 0) {
                    root.appendChild(svg('rect', {
                        x: bx,
                        y: pad.top + plotH - 4,
                        width: barW,
                        height: 4,
                        rx: 2,
                        fill: '#DCE5DC'
                    }));
                } else {
                    series.forEach(function (s) {
                        var v = (s.values && s.values[idx]) || 0;
                        if (v <= 0) return;
                        var h = Math.max(3, (v / maxVal) * plotH);
                        var y = currentBottom - h;
                        root.appendChild(svg('rect', {
                            x: bx,
                            y: y,
                            width: barW,
                            height: h,
                            rx: 3,
                            fill: s.color
                        }));
                        currentBottom = y;
                    });
                }

                var hit = svg('rect', {
                    x: pad.left + idx * slotW,
                    y: pad.top,
                    width: slotW,
                    height: plotH,
                    fill: 'transparent',
                    tabindex: '0',
                    'class': 'cams-chart-hit'
                });

                function activate(e) {
                    var lines = series.map(function (s) {
                        var val = (s.values && s.values[idx]) || 0;
                        return { label: s.name, value: val + ' ' + unit, color: s.color };
                    });
                    if (extra && extra.values) {
                        lines.push({
                            label: extra.name,
                            value: String(extra.values[idx] || 0),
                            color: extra.color
                        });
                    }
                    showTooltip(e, labels[idx], lines);
                }

                hit.addEventListener('mouseenter', activate);
                hit.addEventListener('mousemove', activate);
                hit.addEventListener('focus', activate);
                hit.addEventListener('mouseleave', hideTooltip);
                hit.addEventListener('blur', hideTooltip);
                root.appendChild(hit);
            })(c);
        }

        host.appendChild(root);
    }

    function renderDonut(host, data) {
        var slices = data.slices || [];
        var total = slices.reduce(function (acc, s) { return acc + (s.value || 0); }, 0);

        var wrap = htmlEl('div', 'cams-donut-layout');
        var size = 168;
        var cx = size / 2, cy = size / 2, r = 62, strokeW = 20;
        var circ = 2 * Math.PI * r;

        var root = svg('svg', {
            viewBox: '0 0 ' + size + ' ' + size,
            'class': 'cams-donut-svg',
            role: 'img',
            'aria-label': data.ariaLabel || 'Distribution chart'
        });

        root.appendChild(svg('circle', {
            cx: cx,
            cy: cy,
            r: r,
            fill: 'none',
            stroke: '#E7EDE5',
            'stroke-width': strokeW
        }));

        if (total > 0) {
            var offset = 0;
            slices.forEach(function (s) {
                if (!s.value || s.value <= 0) return;
                var segLen = (s.value / total) * circ;
                var gap = slices.filter(function (x) { return x.value > 0; }).length > 1 ? 2.5 : 0;
                var drawLen = Math.max(2, segLen - gap);
                var seg = svg('circle', {
                    cx: cx,
                    cy: cy,
                    r: r,
                    fill: 'none',
                    stroke: s.color,
                    'stroke-width': strokeW,
                    'stroke-dasharray': drawLen.toFixed(2) + ' ' + circ.toFixed(2),
                    'stroke-dashoffset': (-offset).toFixed(2),
                    transform: 'rotate(-90 ' + cx + ' ' + cy + ')',
                    tabindex: '0',
                    'class': 'cams-donut-segment'
                });
                var pct = Math.round((s.value / total) * 100);
                function activate(e) {
                    showTooltip(e, s.label, [
                        { label: 'Count', value: String(s.value), color: s.color },
                        { label: 'Share', value: pct + '%', color: s.color }
                    ]);
                }
                seg.addEventListener('mouseenter', activate);
                seg.addEventListener('mousemove', activate);
                seg.addEventListener('focus', activate);
                seg.addEventListener('mouseleave', hideTooltip);
                seg.addEventListener('blur', hideTooltip);
                root.appendChild(seg);
                offset += segLen;
            });
        }

        var centerWrap = htmlEl('div', 'cams-donut-wrap');
        centerWrap.appendChild(root);
        var centerText = htmlEl('div', 'cams-donut-center');
        centerText.appendChild(htmlEl('div', 'cams-donut-total', data.centerValue !== undefined ? data.centerValue : total));
        centerText.appendChild(htmlEl('div', 'cams-donut-sub', data.centerLabel || 'Total'));
        centerWrap.appendChild(centerText);
        wrap.appendChild(centerWrap);

        var list = htmlEl('ul', 'cams-donut-legend');
        slices.forEach(function (s) {
            var li = htmlEl('li', 'cams-donut-legend-row');
            var pct = total > 0 ? Math.round((s.value / total) * 100) : 0;
            var left = htmlEl(s.href ? 'a' : 'span', 'cams-donut-legend-link');
            if (s.href) left.setAttribute('href', s.href);
            var dot = htmlEl('span', 'cams-chart-dot');
            dot.style.backgroundColor = s.color;
            left.appendChild(dot);
            left.appendChild(htmlEl('span', 'cams-donut-legend-name', s.label));
            li.appendChild(left);

            var right = htmlEl('span', 'cams-donut-legend-vals');
            right.appendChild(htmlEl('strong', '', s.value));
            right.appendChild(htmlEl('span', 'text-muted', ' (' + pct + '%)'));
            li.appendChild(right);
            list.appendChild(li);
        });
        wrap.appendChild(list);
        host.appendChild(wrap);
    }

    function renderHorizontalBars(host, data) {
        var items = data.items || [];
        var unit = data.unit || '';
        if (items.length === 0) {
            host.appendChild(htmlEl('div', 'cams-chart-empty', data.emptyText || 'No recorded activity in the last 7 days.'));
            return;
        }
        var maxVal = items.reduce(function (m, x) { return Math.max(m, x.value || 0); }, 0) || 1;
        var list = htmlEl('div', 'cams-hbar-list');

        items.forEach(function (item) {
            var row = htmlEl('div', 'cams-hbar-row');
            var top = htmlEl('div', 'cams-hbar-head');
            var labelWrap = htmlEl('div', 'cams-hbar-label-wrap');
            labelWrap.appendChild(htmlEl('span', 'cams-hbar-label', item.label));
            if (item.note) {
                labelWrap.appendChild(htmlEl('span', 'cams-hbar-note', item.note));
            }
            top.appendChild(labelWrap);
            top.appendChild(htmlEl('strong', 'cams-hbar-val', item.value + (unit ? ' ' + unit : '')));
            row.appendChild(top);

            var track = htmlEl('div', 'cams-hbar-track');
            var fill = htmlEl('div', 'cams-hbar-fill');
            var widthPct = item.value > 0 ? Math.max(4, Math.round((item.value / maxVal) * 100)) : 0;
            fill.style.width = widthPct + '%';
            if (item.color) fill.style.backgroundColor = item.color;
            track.appendChild(fill);
            row.appendChild(track);
            list.appendChild(row);
        });

        host.appendChild(list);
    }

    function renderAccountHealth(host, data) {
        var rows = data.rows || [];
        appendLegend(host, [
            { name: 'Active', color: '#2F7D4F' },
            { name: 'Inactive', color: '#94A3A0' },
            { name: 'Locked Out', color: '#B91C1C' }
        ]);

        var list = htmlEl('div', 'cams-health-list');
        rows.forEach(function (r) {
            var total = (r.active || 0) + (r.inactive || 0);
            var row = htmlEl('div', 'cams-health-row');

            var head = htmlEl('div', 'cams-hbar-head');
            var link = htmlEl('a', 'cams-health-role', r.roleLabel);
            link.setAttribute('href', r.href);
            head.appendChild(link);

            var meta = htmlEl('span', 'cams-health-counts');
            meta.textContent = r.active + ' active · ' + r.inactive + ' inactive' + (r.locked > 0 ? ' · ' + r.locked + ' locked' : '');
            head.appendChild(meta);
            row.appendChild(head);

            var track = htmlEl('div', 'cams-health-track');
            if (total === 0) {
                track.classList.add('is-empty');
            } else {
                var activePct = Math.round((r.active / total) * 100);
                var inactivePct = 100 - activePct;
                if (activePct > 0) {
                    var segA = htmlEl('div', 'cams-health-seg');
                    segA.style.width = activePct + '%';
                    segA.style.backgroundColor = '#2F7D4F';
                    track.appendChild(segA);
                }
                if (inactivePct > 0) {
                    var segI = htmlEl('div', 'cams-health-seg');
                    segI.style.width = inactivePct + '%';
                    segI.style.backgroundColor = '#94A3A0';
                    track.appendChild(segI);
                }
            }
            row.appendChild(track);
            list.appendChild(row);
        });

        host.appendChild(list);
    }

    function init() {
        var hosts = document.querySelectorAll('[data-chart-host]');
        hosts.forEach(function (host, index) {
            if (!host.id) host.id = 'camsChart_' + index;
            var script = host.querySelector('script[type="application/json"]');
            if (!script) return;
            var payload;
            try {
                payload = JSON.parse(script.textContent || '{}');
            } catch (_) {
                return;
            }
            var type = host.getAttribute('data-chart-type');
            if (type === 'line-area') renderLineArea(host, payload);
            else if (type === 'stacked-bar') renderStackedBar(host, payload);
            else if (type === 'donut') renderDonut(host, payload);
            else if (type === 'hbar') renderHorizontalBars(host, payload);
            else if (type === 'account-health') renderAccountHealth(host, payload);
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();