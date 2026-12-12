// Shared helpers.  Camera names and other data are only ever inserted with textContent, never as HTML.

export class HttpError extends Error {
	constructor(status, message) {
		super(message);
		this.status = status;
	}
}

/** Fetches JSON from the site's own API. */
export async function getJSON(url, signal) {
	const r = await fetch(url, { signal, headers: { 'Accept': 'application/json' }, credentials: 'same-origin', cache: 'no-cache' });
	if (!r.ok) {
		let msg = r.status + ' ' + r.statusText;
		try { const j = await r.json(); if (j && j.error) msg = j.error; } catch { /* not JSON */ }
		throw new HttpError(r.status, msg);
	}
	return r.json();
}

/** Creates an element.  attrs: properties/attributes; children: nodes or strings (as text). */
export function el(tag, attrs, ...children) {
	const e = document.createElement(tag);
	if (attrs) {
		for (const [k, v] of Object.entries(attrs)) {
			if (v === undefined || v === null || v === false) continue;
			if (k === 'class') e.className = v;
			else if (k === 'text') e.textContent = v;
			else if (k.startsWith('on') && typeof v === 'function') e.addEventListener(k.substring(2), v);
			else if (k in e && typeof v !== 'string') e[k] = v;
			else e.setAttribute(k, v === true ? '' : v);
		}
	}
	for (const c of children) {
		if (c === null || c === undefined || c === false) continue;
		e.append(c instanceof Node ? c : document.createTextNode(String(c)));
	}
	return e;
}

const icons = {
	back: '<path d="M15 5l-7 7 7 7"/>',
	play: '<path d="M8 5.5v13l11-6.5z" fill="currentColor" stroke="none"/>',
	pause: '<path d="M7 5h3.5v14H7zM13.5 5H17v14h-3.5z" fill="currentColor" stroke="none"/>',
	prev: '<path d="M15 6l-6 6 6 6"/>',
	next: '<path d="M9 6l6 6-6 6"/>',
	prevDay: '<path d="M12 6l-6 6 6 6M19 6l-6 6 6 6"/>',
	nextDay: '<path d="M5 6l6 6-6 6M12 6l6 6-6 6"/>',
	calendar: '<rect x="3.5" y="5" width="17" height="15" rx="2"/><path d="M3.5 10h17M8 3v4M16 3v4"/>',
	fullscreen: '<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>',
	exitFullscreen: '<path d="M9 4v5H4M15 4v5h5M9 20v-5H4M15 20v-5h5"/>',
	zoomReset: '<circle cx="11" cy="11" r="6.5"/><path d="M16 16l4.5 4.5M8 11h6"/>',
	download: '<path d="M12 4v11M7 10l5 5 5-5M5 20h14"/>',
	help: '<circle cx="12" cy="12" r="9"/><path d="M9.5 9.5a2.5 2.5 0 1 1 3.5 2.3c-.6.3-1 .8-1 1.5v.7M12 17.2v.3"/>',
	lock: '<rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/>',
	grid: '<rect x="4" y="4" width="7" height="7" rx="1"/><rect x="13" y="4" width="7" height="7" rx="1"/><rect x="4" y="13" width="7" height="7" rx="1"/><rect x="13" y="13" width="7" height="7" rx="1"/>',
	live: '<circle cx="12" cy="12" r="3" fill="currentColor" stroke="none"/><path d="M7.8 7.8a6 6 0 0 0 0 8.4M16.2 7.8a6 6 0 0 1 0 8.4M5 5a10 10 0 0 0 0 14M19 5a10 10 0 0 1 0 14"/>',
	close: '<path d="M6 6l12 12M18 6L6 18"/>',
	film: '<rect x="3.5" y="4.5" width="17" height="15" rx="2"/><path d="M7.5 4.5v15M16.5 4.5v15M3.5 9.5h4M3.5 14.5h4M16.5 9.5h4M16.5 14.5h4"/>',
	year: '<rect x="3.5" y="3.5" width="17" height="17" rx="2"/><path d="M9.2 3.5v17M14.8 3.5v17M3.5 7.75h17M3.5 12h17M3.5 16.25h17"/>',
};

/** Creates an inline SVG icon from the fixed set above. */
export function icon(name) {
	const span = document.createElement('span');
	span.className = 'icon';
	span.setAttribute('aria-hidden', 'true');
	// Static markup from this file only; never user data.
	span.innerHTML = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">' + icons[name] + '</svg>';
	return span;
}

/** Creates an icon button with an accessible label and tooltip. */
export function iconButton(name, label, onclick, extraClass) {
	const b = el('button', { type: 'button', class: 'iconbtn' + (extraClass ? ' ' + extraClass : ''), title: label, 'aria-label': label, onclick });
	b.append(icon(name));
	return b;
}

/** Image URL for a camera frame ("latest" or a 14-digit timestamp). */
export function imageUrl(cameraId, ts) {
	return '/img/' + encodeURIComponent(cameraId) + '/' + ts + '.jpg';
}

// Timestamps are the camera's local wall-clock time ("yyyyMMddHHmmss").  They are formatted as UTC so the viewer's own
// time zone never shifts them.
function tsToDate(ts) {
	return new Date(Date.UTC(+ts.substr(0, 4), +ts.substr(4, 2) - 1, +ts.substr(6, 2), +ts.substr(8, 2) || 0, +ts.substr(10, 2) || 0, +ts.substr(12, 2) || 0));
}
const fmtDate = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', weekday: 'short', year: 'numeric', month: 'short', day: 'numeric' });
const fmtDateShort = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', month: 'short', day: 'numeric' });
const fmtTime = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', hour: 'numeric', minute: '2-digit', second: '2-digit' });
const fmtTimeShort = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', hour: 'numeric', minute: '2-digit' });
const fmtMonth = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', year: 'numeric', month: 'long' });

export function formatDate(ts) { return fmtDate.format(tsToDate(ts)); }
export function formatDateShort(ts) { return fmtDateShort.format(tsToDate(ts)); }
export function formatTime(ts) { return fmtTime.format(tsToDate(ts)); }
export function formatTimeShort(ts) { return fmtTimeShort.format(tsToDate(ts)); }
export function formatMonth(year, month) { return fmtMonth.format(new Date(Date.UTC(year, month - 1, 1))); }
export function formatDateTime(ts) { return formatDate(ts) + ' ' + formatTime(ts); }

/** "yyyy-MM-dd" to "yyyyMMdd". */
export function dayKey(day) { return day.replace(/-/g, ''); }
/** "yyyyMMddHHmmss" to "yyyy-MM-dd". */
export function dayOf(ts) { return ts.substr(0, 4) + '-' + ts.substr(4, 2) + '-' + ts.substr(6, 2); }
/** Seconds since midnight of "HHmmss". */
export function secondsOf(hms) { return (+hms.substr(0, 2)) * 3600 + (+hms.substr(2, 2)) * 60 + (+hms.substr(4, 2)); }

/** "5 min ago" style relative time. */
export function relativeAge(ms) {
	const s = Math.max(0, Math.round(ms / 1000));
	if (s < 45) return 'just now';
	const m = Math.round(s / 60);
	if (m < 60) return m + ' min ago';
	const h = Math.round(m / 60);
	if (h < 48) return h + (h === 1 ? ' hour ago' : ' hours ago');
	const d = Math.round(h / 24);
	if (d < 60) return d + ' days ago';
	const mo = Math.round(d / 30.4);
	if (mo < 24) return mo + ' months ago';
	return Math.round(d / 365) + ' years ago';
}

/** Formats a temperature string from the archive (degrees Fahrenheit). */
export function formatTemp(t) {
	if (t === null || t === undefined || t === '') return null;
	const n = Number(t);
	return Number.isFinite(n) ? Math.round(n) + '°F' : null;
}

/** Shows a transient message, and writes it to the browser console (where it can be copied). */
export function toast(message, isError) {
	if (isError) console.error(message); else console.info(message);
	let host = document.querySelector('.toasts');
	if (!host) {
		host = el('div', { class: 'toasts', role: 'status', 'aria-live': 'polite' });
		document.body.append(host);
	}
	const t = el('div', { class: 'toast' + (isError ? ' error' : ''), text: message });
	host.append(t);
	setTimeout(() => t.classList.add('out'), 4000);
	setTimeout(() => t.remove(), 4600);
}

export function sleep(ms, signal) {
	return new Promise((resolve) => {
		const id = setTimeout(resolve, ms);
		if (signal) signal.addEventListener('abort', () => { clearTimeout(id); resolve(); }, { once: true });
	});
}

export function clamp(v, lo, hi) { return Math.min(hi, Math.max(lo, v)); }
