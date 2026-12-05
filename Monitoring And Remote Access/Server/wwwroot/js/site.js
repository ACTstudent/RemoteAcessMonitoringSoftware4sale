(() => {
    const modalElement = document.getElementById("confirmActionModal");
    if (!modalElement || typeof bootstrap === "undefined") return;

    const modal = bootstrap.Modal.getOrCreateInstance(modalElement);
    const title = document.getElementById("confirmActionTitle");
    const subject = document.getElementById("confirmActionSubject");
    const message = document.getElementById("confirmActionMessage");
    const confirmButton = document.getElementById("confirmActionButton");
    let pendingConfirmation = null;

    modalElement.addEventListener("shown.bs.modal", () => {
        const backdrops = document.querySelectorAll(".modal-backdrop");
        if (backdrops.length > 1) {
            backdrops[backdrops.length - 1].style.zIndex = "1070";
        }
    });

    // subject: the record the action touches, shown in bold above the message.
    // message: a **phrase** in it is set in bold - the consequence to notice.
    window.camsConfirm = ({
        title: promptTitle = "Confirm action",
        subject: promptSubject = "",
        message: promptMessage = "Are you sure you want to continue?",
        confirmLabel = "Confirm",
        variant = "danger"
    } = {}) => {
        return new Promise(resolve => {
            if (pendingConfirmation) pendingConfirmation.resolve(false);
            pendingConfirmation = { resolve, confirmed: false };
            title.innerHTML = `<i class="bi bi-exclamation-circle me-2"></i>${escapeHtml(promptTitle)}`;
            if (subject) {
                subject.textContent = promptSubject;
                subject.hidden = !promptSubject;
            }
            setEmphasised(message, promptMessage);
            confirmButton.textContent = confirmLabel;
            confirmButton.className = `btn btn-${variant} rounded-pill px-4`;
            modal.show();
        });
    };

    confirmButton.addEventListener("click", () => {
        if (pendingConfirmation) pendingConfirmation.confirmed = true;
        modal.hide();
    });

    modalElement.addEventListener("hidden.bs.modal", () => {
        const pending = pendingConfirmation;
        pendingConfirmation = null;
        if (document.querySelector(".modal.show")) {
            document.body.classList.add("modal-open");
        }
        if (!pending) return;
        pending.resolve(pending.confirmed);
    });

    document.addEventListener("submit", event => {
        const form = event.target;
        if (!(form instanceof HTMLFormElement) || !form.dataset.confirm || form.dataset.confirmApproved === "true") return;

        event.preventDefault();
        const submitter = event.submitter;
        window.camsConfirm({
            title: form.dataset.confirmTitle || "Confirm action",
            subject: form.dataset.confirmSubject || "",
            message: form.dataset.confirm,
            confirmLabel: form.dataset.confirmLabel || "Confirm",
            variant: form.dataset.confirmVariant || "danger"
        }).then(confirmed => {
            if (!confirmed) return;
            form.dataset.confirmApproved = "true";
            if (submitter instanceof HTMLElement && submitter.form === form) form.requestSubmit(submitter);
            else form.requestSubmit();
        });
    });

    function escapeHtml(value) {
        const element = document.createElement("span");
        element.textContent = String(value);
        return element.innerHTML;
    }

    // Builds the text node by node, so a name typed into a record can never
    // become markup. An unpaired ** is left as written.
    function setEmphasised(target, value) {
        const parts = String(value).split("**");
        if (parts.length % 2 === 0) {
            target.textContent = String(value);
            return;
        }
        target.replaceChildren(...parts.map((part, index) => {
            if (index % 2 === 0) return document.createTextNode(part);
            const strong = document.createElement("strong");
            strong.textContent = part;
            return strong;
        }));
    }
})();

// Bulk entry tables start with a single row; "Add more rows" clones it on demand.
document.addEventListener('click', function (event) {
    var trigger = event.target.closest('[data-bulk-add]');
    if (!trigger) {
        return;
    }
    event.preventDefault();
    var body = document.querySelector(trigger.getAttribute('data-bulk-add'));
    if (!body || !body.rows.length) {
        return;
    }
    var row = body.rows[0].cloneNode(true);
    row.querySelectorAll('input').forEach(function (input) {
        input.value = '';
    });
    body.appendChild(row);
    var focusTarget = row.querySelector('input');
    if (focusTarget) {
        focusTarget.focus();
    }
});

// One search rule for every search box in the portal. Each typed word must
// appear in the record. A word with letters may sit anywhere in it ("reyes"
// finds "areyes"). A number must start a number: "6" finds "Grade 6", not the
// 6 inside "2026-2027", and neither the 00 of "10:00". A one- or two-digit
// number must also be the whole number, so "Grade 1" does not find a class
// that meets at 1:00 pm or 10:00 am; a longer one may be the start of an ID.
window.camsSearch = (function () {
    function normalize(value) {
        return String(value == null ? '' : value).normalize('NFKD').replace(/[̀-ͯ]/g, '').trim().toLocaleLowerCase();
    }
    function wordTest(word) {
        if (/\p{L}/u.test(word)) {
            return function (text) { return text.indexOf(word) !== -1; };
        }
        var escaped = word.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
        var pattern = new RegExp('(?<!\\p{N}|\\p{N}[:.])' + escaped + (word.length <= 2 ? '(?!\\p{N}|[:.]\\p{N})' : ''), 'u');
        return function (text) { return pattern.test(text); };
    }
    // matcher(query) returns a test for a record's text; an empty query matches everything.
    function matcher(query) {
        var tests = normalize(query).split(/\s+/).filter(Boolean).map(wordTest);
        return function (text) {
            var value = normalize(text);
            return tests.every(function (test) { return test(value); });
        };
    }
    return { normalize: normalize, matcher: matcher };
})();

// Bulk pickers: "Select all" toggle and type-to-filter over a checkbox list.
document.addEventListener('click', function (event) {
    var toggle = event.target.closest('[data-check-all]');
    if (!toggle) {
        return;
    }
    event.preventDefault();
    var list = document.querySelector(toggle.getAttribute('data-check-all'));
    if (!list) {
        return;
    }
    var visible = Array.prototype.filter.call(
        list.querySelectorAll('input[type="checkbox"]'),
        function (box) { return box.closest('label') && !box.closest('label').hidden; });
    var selectAll = visible.some(function (box) { return !box.checked; });
    visible.forEach(function (box) { box.checked = selectAll; });
    toggle.textContent = selectAll ? 'Clear all' : 'Select all';
});

document.addEventListener('input', function (event) {
    var field = event.target.closest('[data-filter-list]');
    if (!field) {
        return;
    }
    var list = document.querySelector(field.getAttribute('data-filter-list'));
    if (!list) {
        return;
    }
    var matches = window.camsSearch.matcher(field.value);
    Array.prototype.forEach.call(list.querySelectorAll('label'), function (row) {
        row.hidden = !matches(row.textContent);
    });
});

// Show/hide toggle for password fields.
document.addEventListener('click', function (event) {
    var toggle = event.target.closest('[data-password-toggle]');
    if (!toggle) {
        return;
    }
    event.preventDefault();
    var field = document.querySelector(toggle.getAttribute('data-password-toggle'));
    if (!field) {
        return;
    }
    var reveal = field.type === 'password';
    field.type = reveal ? 'text' : 'password';
    toggle.setAttribute('aria-label', reveal ? 'Hide password' : 'Show password');
    var icon = toggle.querySelector('i');
    if (icon) {
        icon.className = reveal ? 'bi bi-eye-slash-fill' : 'bi bi-eye-fill';
    }
});

// Flash notifications: retire on their own, pause while the pointer is over
// them or focus is inside, so a message cannot vanish mid-read. Exposed as
// CamsToast so live events can raise one without a blocking dialog.
window.CamsToast = (function () {
    var DEFAULT_TIMEOUT = 5000;

    function region() {
        var existing = document.querySelector('.cams-toast-region');
        if (existing) {
            return existing;
        }
        var created = document.createElement('div');
        created.className = 'cams-toast-region';
        created.setAttribute('aria-live', 'polite');
        created.setAttribute('aria-atomic', 'true');
        document.body.appendChild(created);
        return created;
    }

    function setup(toast) {
        var lifetime = parseInt(toast.getAttribute('data-toast-timeout'), 10) || DEFAULT_TIMEOUT;
        var progress = toast.querySelector('.cams-toast-progress');
        var remaining = lifetime;
        var startedAt = Date.now();
        var timer = null;

        function dismiss() {
            if (toast.dataset.dismissed) {
                return;
            }
            toast.dataset.dismissed = 'true';
            window.clearTimeout(timer);
            toast.classList.add('is-leaving');
            var remove = function () {
                var host = toast.parentElement;
                toast.remove();
                if (host && host.children.length === 0) {
                    host.remove();
                }
            };
            toast.addEventListener('animationend', remove, { once: true });
            // Fallback for when the animation is suppressed.
            window.setTimeout(remove, 400);
        }

        function run(duration) {
            startedAt = Date.now();
            if (progress) {
                progress.style.transition = 'none';
                progress.style.transform = 'scaleX(1)';
                void progress.offsetWidth; // restart the transition from full width
                progress.style.transition = 'transform ' + duration + 'ms linear';
                progress.style.transform = 'scaleX(0)';
            }
            timer = window.setTimeout(dismiss, duration);
        }

        function hold() {
            window.clearTimeout(timer);
            remaining -= Date.now() - startedAt;
            if (progress) {
                var width = progress.getBoundingClientRect().width;
                var full = toast.getBoundingClientRect().width || 1;
                progress.style.transition = 'none';
                progress.style.transform = 'scaleX(' + (width / full) + ')';
            }
        }

        function resume() {
            run(Math.max(remaining, 1200));
        }

        toast.querySelectorAll('[data-toast-dismiss]').forEach(function (button) {
            button.addEventListener('click', dismiss);
        });
        toast.addEventListener('mouseenter', hold);
        toast.addEventListener('mouseleave', resume);
        toast.addEventListener('focusin', hold);
        toast.addEventListener('focusout', resume);

        run(lifetime);
        return dismiss;
    }

    // FLOW-05. Everything shown, kept after it fades.
    //
    // A toast that has gone is gone: a teacher who was looking at a workstation
    // when one appeared had no way to find out what it said. The history is
    // bounded, because an unbounded log of notices is its own kind of noise.
    var HISTORY_LIMIT = 50;
    var history = [];

    function remember(entry) {
        history.unshift(entry);
        if (history.length > HISTORY_LIMIT) history.length = HISTORY_LIMIT;
        renderHistory();
    }

    // Live toasts, by what they say. A repeated notice updates its existing
    // toast instead of stacking another one on top.
    var live = {};

    function signatureOf(type, title, message) {
        return type + ' ' + (title || '') + ' ' + message;
    }

    function markRepeat(toast, count) {
        var badge = toast.querySelector('.cams-toast-count');
        if (!badge) {
            badge = document.createElement('span');
            badge.className = 'cams-toast-count';
            toast.querySelector('.cams-toast-body').appendChild(badge);
        }
        badge.textContent = '×' + count;
        badge.setAttribute('aria-label', 'happened ' + count + ' times');
    }

    // Builds a toast at runtime. Text is assigned, never parsed as markup.
    function show(message, options) {
        var settings = options || {};
        var type = settings.type === 'error' ? 'error' : 'success';
        var timeout = settings.timeout || (type === 'error' ? 9000 : DEFAULT_TIMEOUT);
        var text = message == null ? '' : String(message);
        var signature = signatureOf(type, settings.title, text);

        remember({
            at: new Date(),
            type: type,
            title: settings.title || '',
            message: text
        });

        // Same notice, still on screen: count it rather than stack it. Five
        // identical warnings in a row is one thing that happened five times,
        // and showing it five times buries everything else.
        var existing = live[signature];
        if (existing && document.body.contains(existing.toast)) {
            existing.count += 1;
            markRepeat(existing.toast, existing.count);
            existing.restart();
            return existing.dismiss;
        }

        var toast = document.createElement('div');
        toast.className = 'cams-toast cams-toast-' + type;
        toast.setAttribute('role', type === 'error' ? 'alert' : 'status');
        toast.setAttribute('data-toast-timeout', String(timeout));

        var icon = document.createElement('span');
        icon.className = 'cams-toast-icon';
        icon.setAttribute('aria-hidden', 'true');
        var iconGlyph = document.createElement('i');
        iconGlyph.className = 'bi ' +
            (settings.icon || (type === 'error' ? 'bi-exclamation-triangle-fill' : 'bi-check-circle-fill'));
        icon.appendChild(iconGlyph);

        var body = document.createElement('div');
        body.className = 'cams-toast-body';
        if (settings.title) {
            var heading = document.createElement('p');
            heading.className = 'cams-toast-title';
            heading.textContent = settings.title;
            body.appendChild(heading);
        }
        var line = document.createElement('p');
        line.className = 'cams-toast-text';
        line.textContent = text;
        body.appendChild(line);

        var close = document.createElement('button');
        close.type = 'button';
        close.className = 'cams-toast-close';
        close.setAttribute('data-toast-dismiss', '');
        close.setAttribute('aria-label', 'Dismiss notification');
        close.innerHTML = '<i class="bi bi-x-lg" aria-hidden="true"></i>';

        var bar = document.createElement('span');
        bar.className = 'cams-toast-progress';
        bar.setAttribute('aria-hidden', 'true');

        toast.append(icon, body, close, bar);
        region().appendChild(toast);

        var dismiss = setup(toast);
        var entry = {
            toast: toast,
            count: 1,
            dismiss: function () {
                delete live[signature];
                dismiss();
            },
            // Reuse setup's timer by re-running it; the previous one is cleared
            // inside setup's own dismiss path.
            restart: function () { /* replaced below */ }
        };
        entry.restart = function () {
            // Restarting the countdown keeps a recurring notice on screen while
            // it is still recurring, rather than fading mid-repeat.
            toast.dataset.dismissed = '';
            entry.dismiss = setup(toast);
        };
        live[signature] = entry;

        toast.addEventListener('animationend', function () {
            if (toast.dataset.dismissed) delete live[signature];
        });

        return entry.dismiss;
    }

    // The history panel: present only once something has been shown, so a quiet
    // page stays quiet.
    function renderHistory() {
        var panel = document.getElementById('cams-toast-history');
        if (!panel) {
            panel = document.createElement('details');
            panel.id = 'cams-toast-history';
            panel.className = 'cams-toast-history';
            var summary = document.createElement('summary');
            summary.textContent = 'Recent notifications';
            panel.appendChild(summary);
            panel.appendChild(document.createElement('ol'));
            region().appendChild(panel);
        }

        var list = panel.querySelector('ol');
        list.replaceChildren();
        history.forEach(function (item) {
            var row = document.createElement('li');
            row.className = 'cams-toast-history-item' + (item.type === 'error' ? ' is-error' : '');
            var when = document.createElement('span');
            when.className = 'cams-toast-history-time';
            when.textContent = item.at.toLocaleTimeString();
            var what = document.createElement('span');
            what.textContent = (item.title ? item.title + ': ' : '') + item.message;
            row.append(when, what);
            list.appendChild(row);
        });
    }

    function init() {
        document.querySelectorAll('.cams-toast').forEach(setup);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }

    return {
        show: show,
        // Read-only copy, so a caller cannot quietly rewrite what was shown.
        history: function () { return history.slice(); },
        clearHistory: function () { history.length = 0; renderHistory(); }
    };
})();

// Page notes that only need reading once. A note marked data-auto-dismiss stays
// for that many milliseconds, then fades and folds away so what is below moves
// up into its place. Like the toasts, it waits while the pointer is over it, so
// it cannot vanish mid-read.
(function () {
    var DEFAULT_DELAY = 5000;

    function fold(note) {
        if (note.matches(':hover')) {
            note.addEventListener('mouseleave', function () { fold(note); }, { once: true });
            return;
        }
        var hide = function () { note.hidden = true; };
        // A height to fold down from; max-height cannot transition from "none".
        note.style.maxHeight = note.offsetHeight + 'px';
        void note.offsetHeight;
        note.classList.add('is-dismissed');
        note.addEventListener('transitionend', function (event) {
            if (event.propertyName === 'max-height') hide();
        });
        // Fallback for when the transition is suppressed.
        window.setTimeout(hide, 1500);
    }

    function init() {
        document.querySelectorAll('[data-auto-dismiss]').forEach(function (note) {
            var delay = parseInt(note.getAttribute('data-auto-dismiss'), 10) || DEFAULT_DELAY;
            window.setTimeout(function () { fold(note); }, delay);
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();

// Sidebar menu button. Below 992px it opens the sidebar as an overlay drawer;
// at wider sizes it collapses the sidebar out of the layout and back. The
// desktop choice is remembered, because every navigation is a full page load
// and the sidebar would otherwise reappear on each click.
(function () {
    var STORAGE_KEY = 'cams.sidebar.collapsed';
    var DESKTOP_QUERY = '(min-width: 992px)';

    function init() {
        var sidebar = document.getElementById('appSidebar');
        var toggle = document.getElementById('sidebarToggle');
        var backdrop = document.getElementById('sidebarBackdrop');
        if (!sidebar || !toggle) {
            return;
        }

        var desktop = window.matchMedia(DESKTOP_QUERY);
        var isDesktop = function () { return desktop.matches; };
        var compactNavigation = document.body.classList.contains('crud-page');
        var storageKey = compactNavigation ? 'cams.crud.navigation.compact' : STORAGE_KEY;
        var menu = sidebar.querySelector('.sidebar-nav');
        sidebar.querySelectorAll('[data-nav-group]').forEach(function (group) {
            var groupKey = 'cams.navigation.group:' + sidebar.getAttribute('aria-label') + ':' + group.dataset.navGroup;
            try {
                if (group.dataset.currentGroup !== 'true') {
                    group.open = window.sessionStorage.getItem(groupKey) === 'true';
                }
            } catch (error) { /* Native disclosure still works without storage. */ }
            group.addEventListener('toggle', function () {
                try { window.sessionStorage.setItem(groupKey, String(group.open)); } catch (error) { }
            });
            group.querySelector('summary').addEventListener('click', function (event) {
                if (isDesktop() && document.body.classList.contains('sidebar-collapsed')) {
                    event.preventDefault();
                    setCollapsed(false);
                    group.open = true;
                }
            });
        });
        // Keep each role's menu position across full-page navigation, per tab.
        var scrollStorageKey = 'cams.sidebar.scroll:' + (sidebar.getAttribute('aria-label') || 'default');
        var savedScrollTop = 0;
        var menuInteracted = false;
        try {
            var storedScrollTop = Number(window.sessionStorage.getItem(scrollStorageKey));
            if (Number.isFinite(storedScrollTop) && storedScrollTop >= 0) {
                savedScrollTop = storedScrollTop;
            }
        } catch (error) {
            // Navigation still works when browser storage is unavailable.
        }

        function saveMenuPosition() {
            if (!menu) return;
            try {
                window.sessionStorage.setItem(scrollStorageKey, String(menu.scrollTop));
            } catch (error) {
                // Remembering the position is optional.
            }
        }

        function restoreMenuPosition() {
            if (menu && !menuInteracted) menu.scrollTop = savedScrollTop;
        }

        function readStored() {
            try {
                var stored = window.localStorage.getItem(storageKey);
                return stored === null ? compactNavigation : stored === 'true';
            } catch (error) {
                return compactNavigation;
            }
        }

        function store(collapsed) {
            try {
                window.localStorage.setItem(storageKey, String(collapsed));
            } catch (error) {
                // Not being able to remember the choice is not worth failing over.
            }
        }

        function setDrawerOpen(open) {
            sidebar.classList.toggle('show', open);
            if (backdrop) {
                backdrop.classList.toggle('show', open);
            }
            document.body.classList.toggle('sidebar-open', open);
            toggle.setAttribute('aria-expanded', String(open));
        }

        function setCollapsed(collapsed, remember) {
            document.body.classList.toggle('sidebar-collapsed', collapsed);
            toggle.setAttribute('aria-expanded', String(!collapsed));
            if (remember !== false) {
                store(collapsed);
            }
        }

        if (isDesktop()) {
            setCollapsed(readStored(), false);
        }

        restoreMenuPosition();
        window.requestAnimationFrame(restoreMenuPosition);
        // Fonts and the initial sidebar transition can change the scroll range.
        if (document.fonts && document.fonts.ready) {
            document.fonts.ready.then(restoreMenuPosition);
        }
        sidebar.addEventListener('transitionend', function (event) {
            if (event.target === sidebar) restoreMenuPosition();
        });
        if (menu) {
            ['wheel', 'touchstart', 'pointerdown', 'keydown'].forEach(function (eventName) {
                menu.addEventListener(eventName, function () { menuInteracted = true; }, { passive: true });
            });
        }
        window.addEventListener('pagehide', saveMenuPosition);

        toggle.addEventListener('click', function () {
            menuInteracted = true;
            if (isDesktop()) {
                setCollapsed(!document.body.classList.contains('sidebar-collapsed'));
            } else {
                setDrawerOpen(!sidebar.classList.contains('show'));
            }
        });

        if (backdrop) {
            backdrop.addEventListener('click', function () { setDrawerOpen(false); });
        }

        // Following a link closes the drawer, but must not collapse the desktop
        // sidebar, or it would vanish on every navigation.
        sidebar.querySelectorAll('a').forEach(function (link) {
            link.addEventListener('click', function () {
                saveMenuPosition();
                if (!isDesktop()) {
                    setDrawerOpen(false);
                }
            });
        });

        document.addEventListener('keydown', function (event) {
            if (event.key === 'Escape' && !isDesktop()) {
                setDrawerOpen(false);
            }
        });

        var onBreakpointChange = function (event) {
            if (event.matches) {
                setDrawerOpen(false);
                setCollapsed(readStored(), false);
            } else {
                document.body.classList.remove('sidebar-collapsed');
                toggle.setAttribute('aria-expanded', 'false');
            }
        };

        if (typeof desktop.addEventListener === 'function') {
            desktop.addEventListener('change', onBreakpointChange);
        } else if (typeof desktop.addListener === 'function') {
            desktop.addListener(onBreakpointChange);
        }
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', init);
    } else {
        init();
    }
})();

// Guards every state-changing form against a second submission while the first
// is still in flight. A double-click on "Create" used to create two students,
// two classes or two sessions, and the teacher had no way to tell which of the
// two was theirs.
(function () {
    'use strict';

    // Re-enabling after this long is a compromise: a submission that never
    // navigates (a blocked download, a dropped connection) must not leave a
    // permanently dead form, and a duplicate after this much time is a
    // deliberate second attempt rather than an impatient double-click.
    var RECOVERY_MS = 20000;

    function submitControls(form) {
        // form.elements covers controls associated by the form="" attribute,
        // which the bulk action buttons use from outside the form.
        return Array.prototype.filter.call(form.elements, function (element) {
            return element.type === 'submit';
        });
    }

    function release(form) {
        if (form.dataset.camsSubmitting !== 'true') return;
        delete form.dataset.camsSubmitting;
        form.removeAttribute('aria-busy');
        submitControls(form).forEach(function (control) {
            control.disabled = false;
            control.removeAttribute('aria-disabled');
        });
    }

    document.addEventListener('submit', function (event) {
        var form = event.target;
        if (!(form instanceof HTMLFormElement)) return;

        // The confirmation dialog cancels the first pass and re-issues the
        // submit once approved. That re-issue is the real submission.
        if (event.defaultPrevented) return;

        // GET forms are filters; re-running one is harmless and blocking it
        // would strand a teacher who wants to adjust a search.
        if ((form.getAttribute('method') || 'get').toLowerCase() !== 'post') return;
        if (form.dataset.noSubmitGuard === 'true') return;

        if (form.dataset.camsSubmitting === 'true') {
            event.preventDefault();
            return;
        }
        form.dataset.camsSubmitting = 'true';
        form.setAttribute('aria-busy', 'true');

        var controls = submitControls(form);
        // Disabled only after the browser has serialized this submission. A
        // submit button disabled during the event loses its own name and value,
        // and several forms here choose their action from exactly that.
        window.setTimeout(function () {
            controls.forEach(function (control) {
                control.disabled = true;
                control.setAttribute('aria-disabled', 'true');
            });
        }, 0);

        window.setTimeout(function () { release(form); }, RECOVERY_MS);
    });

    // Coming back with the browser's Back button restores the page from the
    // cache with the buttons still disabled, which would leave the form dead.
    window.addEventListener('pageshow', function (event) {
        if (!event.persisted) return;
        Array.prototype.forEach.call(document.querySelectorAll('form[aria-busy="true"]'), release);
    });
})();

// Connection status. Every portal page holds a SignalR connection - the teacher's
// carries the alert badge, the student's carries session state and any warning a
// teacher sends. When one dropped, nothing said so: the badge quietly stopped
// counting and a student stopped receiving messages while the page looked fine.
//
// CamsConnection attaches to a connection and reports its state in the header,
// staying out of the way while things are working.
window.CamsConnection = (function () {
    var indicator = null;

    function element() {
        if (indicator === null) {
            indicator = document.getElementById("connectionStatus") || false;
        }
        return indicator || null;
    }

    // "connected" hides the pill entirely; there is no news in working normally.
    function render(state, message) {
        var el = element();
        if (!el) {
            return;
        }
        if (state === "connected") {
            el.hidden = true;
            el.textContent = "";
            return;
        }
        el.hidden = false;
        el.className = "connection-status connection-status-" + state;
        el.textContent = message;
    }

    return {
        /**
         * Wires a SignalR connection to the header indicator.
         * Returns the connection so it can be chained.
         */
        watch: function (connection, options) {
            var settings = options || {};
            var label = settings.label || "connection";

            connection.onreconnecting(function () {
                render("waiting", "Reconnecting\u2026");
            });

            connection.onreconnected(function () {
                render("connected");
                if (window.CamsToast && settings.announceRecovery !== false) {
                    window.CamsToast.show("The " + label + " is back.", { timeout: 4000 });
                }
            });

            // Automatic reconnection has given up. A refresh is the recovery
            // path, so say so rather than leaving a dead page that looks live.
            connection.onclose(function () {
                render("lost", "Offline \u2014 refresh to reconnect");
            });

            return connection;
        },

        /** Called once the initial start() resolves or rejects. */
        started: function (promise, options) {
            var settings = options || {};
            render("waiting", "Connecting\u2026");
            return promise.then(function (value) {
                render("connected");
                return value;
            }).catch(function (error) {
                render("lost", "Offline \u2014 refresh to reconnect");
                if (settings.rethrow) {
                    throw error;
                }
            });
        }
    };
})();

// Puts a rejected submission back into its form.
//
// Validation failures redirect to the list with a message, which loses whatever
// was typed. PreserveSubmissionFilter carries the values across the redirect and
// this restores them, then reopens the dialog they came from - a form that is
// refilled but hidden behind a closed modal is no better than an empty one.
//
// Passwords are deliberately not carried, so any password field is left for the
// user to retype and is focused if there is one.
(function () {
    var holder = document.getElementById("preservedSubmission");
    if (!holder || !holder.textContent.trim()) {
        return;
    }

    var values;
    try {
        values = JSON.parse(holder.textContent);
    } catch (error) {
        return;   // Nothing sensible to restore; the error message still shows.
    }

    var names = Object.keys(values);
    if (!names.length) {
        return;
    }

    // The form holding the most of these fields is the one that was submitted.
    var best = null, bestScore = 0;
    Array.prototype.forEach.call(document.querySelectorAll("form"), function (form) {
        var score = 0;
        names.forEach(function (name) {
            if (form.querySelector("[name='" + CSS.escape(name) + "']")) {
                score++;
            }
        });
        if (score > bestScore) {
            bestScore = score;
            best = form;
        }
    });

    if (!best) {
        return;
    }

    var firstEmptyPassword = null;
    names.forEach(function (name) {
        var field = best.querySelector("[name='" + CSS.escape(name) + "']");
        if (!field) {
            return;
        }
        if (field.type === "checkbox" || field.type === "radio") {
            field.checked = field.value === values[name];
        } else {
            field.value = values[name];
        }
    });

    Array.prototype.forEach.call(best.querySelectorAll("input[type=password]"), function (field) {
        if (!firstEmptyPassword && !field.value) {
            firstEmptyPassword = field;
        }
    });

    // Reopen the dialog this form lives in, if it lives in one.
    var modal = best.closest(".modal");
    if (modal && window.bootstrap && window.bootstrap.Modal) {
        var instance = window.bootstrap.Modal.getOrCreateInstance(modal);
        modal.addEventListener("shown.bs.modal", function () {
            (firstEmptyPassword || best.querySelector("input, select, textarea")).focus();
        }, { once: true });
        instance.show();
    } else if (firstEmptyPassword) {
        firstEmptyPassword.focus();
    }
})();