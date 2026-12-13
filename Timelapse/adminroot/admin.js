// Timelapse admin console.  All data is inserted with textContent / value, never as HTML.

const root = document.getElementById('app');
let session = null;      // { username, csrf, version }
let settings = null;     // last loaded settings response
let draft = null;        // { site, cameras, ftp } being edited
let dirty = false;
let statusTimer = null;
let currentTab = 'status';

// ------------------------------------------------------------------ helpers

function el(tag, attrs, ...children) {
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

async function api(method, url, body) {
	const opts = { method, credentials: 'same-origin', headers: { 'Accept': 'application/json' }, cache: 'no-store' };
	if (body !== undefined) {
		opts.headers['Content-Type'] = 'application/json';
		opts.body = JSON.stringify(body);
	}
	if (method !== 'GET' && session) opts.headers['X-CSRF-Token'] = session.csrf;
	const r = await fetch(url, opts);
	let data = null;
	try { data = await r.json(); } catch { /* empty */ }
	if (r.status === 401 && url !== '/api/login') {
		session = null;
		showLogin('Your session has ended.  Please log in again.');
		throw new Error('Not logged in.');
	}
	if (!r.ok) {
		const err = new Error((data && data.error) || (r.status + ' ' + r.statusText));
		err.status = r.status;
		err.errors = data && data.errors;
		throw err;
	}
	return data;
}

function toast(message, isError) {
	let host = document.querySelector('.toasts');
	if (!host) { host = el('div', { class: 'toasts', role: 'status', 'aria-live': 'polite' }); document.body.append(host); }
	const t = el('div', { class: 'toast' + (isError ? ' error' : ''), text: message });
	host.append(t);
	setTimeout(() => t.remove(), isError ? 7000 : 3500);
}

function fmtTime(ms) { return ms ? new Date(ms).toLocaleString() : '—'; }
function fmtAge(ms) {
	if (!ms) return '—';
	const s = Math.max(0, (Date.now() - ms) / 1000);
	if (s < 90) return Math.round(s) + ' s ago';
	if (s < 5400) return Math.round(s / 60) + ' min ago';
	if (s < 172800) return Math.round(s / 3600) + ' h ago';
	return Math.round(s / 86400) + ' days ago';
}
function fmtTs(ts) {
	if (!ts) return '—';
	return ts.substr(0, 4) + '-' + ts.substr(4, 2) + '-' + ts.substr(6, 2) + ' ' + ts.substr(8, 2) + ':' + ts.substr(10, 2) + ':' + ts.substr(12, 2);
}
function fmtBytes(n) {
	if (n < 1024) return n + ' B';
	const u = ['KiB', 'MiB', 'GiB', 'TiB'];
	let i = -1;
	do { n /= 1024; i++; } while (n >= 1024 && i < u.length - 1);
	return n.toFixed(n < 10 ? 1 : 0) + ' ' + u[i];
}
// Small inline icons.  Static markup from this file only; never user data.
const ICONS = {
	grip: '<circle cx="9" cy="6" r="1.6"/><circle cx="15" cy="6" r="1.6"/><circle cx="9" cy="12" r="1.6"/><circle cx="15" cy="12" r="1.6"/><circle cx="9" cy="18" r="1.6"/><circle cx="15" cy="18" r="1.6"/>',
	hidden: '<g fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 3l18 18"/><path d="M10.6 5.1A10 10 0 0 1 12 5c5 0 9 5 10 7a17 17 0 0 1-3.2 4.2M6.6 6.6C4.4 8 2.8 10.3 2 12c1 2 5 7 10 7 1.6 0 3-.4 4.4-1.1"/><path d="M9.9 9.9a3 3 0 0 0 4.2 4.2"/></g>',
	unlisted: '<g fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M10 14a5 5 0 0 0 7 0l3-3a5 5 0 0 0-7-7l-1 1"/><path d="M14 10a5 5 0 0 0-7 0l-3 3a5 5 0 0 0 7 7l1-1"/></g>',
	lock: '<g fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="5" y="11" width="14" height="9" rx="2"/><path d="M8 11V8a4 4 0 0 1 8 0v3"/></g>',
	stale: '<g fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></g>',
};
function svgIcon(name, label) {
	const span = el('span', { class: 'ico ico-' + name });
	if (label) { span.setAttribute('role', 'img'); span.setAttribute('aria-label', label); span.title = label; }
	else span.setAttribute('aria-hidden', 'true');
	span.innerHTML = '<svg viewBox="0 0 24 24" fill="currentColor">' + ICONS[name] + '</svg>';
	return span;
}

/** Where visitors reach the public site: the configured public address, else this host name with the public HTTPS (or HTTP) port. */
function publicOrigin() {
	const configured = settings.site.publicOrigin;
	if (configured) return configured;
	const sv = settings.server;
	const host = location.hostname.includes(':') && !location.hostname.startsWith('[') ? '[' + location.hostname + ']' : location.hostname;
	if (sv.httpsPort > 0) return 'https://' + host + (sv.httpsPort === 443 ? '' : ':' + sv.httpsPort);
	if (sv.httpPort > 0) return 'http://' + host + (sv.httpPort === 80 ? '' : ':' + sv.httpPort);
	return null;
}
function publicCameraUrl(id) {
	const o = publicOrigin();
	return o ? o + '/' + encodeURIComponent(id) : null;
}

/** Visibility of a camera on the public site: 'hidden', 'unlisted' or 'public'. */
function cameraState(c) { return !c.visible ? 'hidden' : !c.listed ? 'unlisted' : 'public'; }
const STATE_LABELS = { hidden: 'Hidden from the public site', unlisted: 'Not listed on the overview page (direct link only)', public: 'Public and listed' };
const STATE_NAMES = { hidden: 'Hidden', unlisted: 'Unlisted', public: 'Public' };
const IP_LABEL = 'IP allow list: only some client addresses may see it';

/** Latest status per saved camera ID (from /api/status), for the stale indicator on the Cameras tab.  Null until loaded. */
let cameraStatus = null;
/** Describes why a camera is stale, or returns null if it is not (or its status is unknown). */
function staleLabel(c) {
	const s = cameraStatus && c.id ? cameraStatus[c.id] : null;
	if (!s || !s.stale) return null;
	return 'Stale: ' + (s.latestTime ? 'newest image ' + fmtAge(s.latestTime) : 'no images yet');
}

function lines(text) { return text.split(/\r?\n/).map(s => s.trim()).filter(s => s.length > 0); }
function clone(o) { return JSON.parse(JSON.stringify(o)); }

function field(label, input, help) {
	const id = 'f' + Math.random().toString(36).slice(2);
	input.id = id;
	return el('div', { class: 'field' }, el('label', { for: id, text: label }), input, help ? el('p', { class: 'help', text: help }) : null);
}
function checkField(label, input, help) {
	const id = 'f' + Math.random().toString(36).slice(2);
	input.id = id;
	return el('div', { class: 'field check' }, input, el('label', { for: id, text: label }), help ? el('p', { class: 'help', text: help }) : null);
}

function newDraft() {
	return { site: clone(settings.site), cameras: clone(settings.cameras), ftp: clone(settings.ftp) };
}

function markDirty() {
	dirty = true;
	const bar = document.querySelector('.savebar');
	if (bar) bar.hidden = false;
}

window.addEventListener('beforeunload', e => { if (dirty) { e.preventDefault(); e.returnValue = ''; } });

// ------------------------------------------------------------------ login

function showLogin(message) {
	clearInterval(statusTimer);
	const user = el('input', { name: 'username', autocomplete: 'username', required: true, maxlength: '64', spellcheck: false, autocapitalize: 'none' });
	const pass = el('input', { name: 'password', type: 'password', autocomplete: 'current-password', required: true, maxlength: '256' });
	const msg = el('p', { class: 'form-msg', role: 'alert', text: message || '' });
	const btn = el('button', { type: 'submit', class: 'primary', text: 'Log in' });
	const form = el('form', { class: 'login card' },
		el('h1', { text: 'Timelapse Admin' }),
		field('Username', user), field('Password', pass), msg, btn);
	form.addEventListener('submit', async (e) => {
		e.preventDefault();
		btn.disabled = true;
		msg.textContent = '';
		try {
			session = await api('POST', '/api/login', { username: user.value, password: pass.value });
			pass.value = '';
			await showConsole();
		}
		catch (err) {
			msg.textContent = err.message;
			btn.disabled = false;
			pass.select();
		}
	});
	root.replaceChildren(el('div', { class: 'login-wrap' }, form));
	user.focus();
}

// ------------------------------------------------------------------ console shell

async function showConsole() {
	settings = await api('GET', '/api/settings');
	draft = newDraft();
	dirty = false;

	const tabs = [
		['status', 'Status'],
		['cameras', 'Cameras'],
		['ftp', 'FTP'],
		['site', 'Site'],
		['account', 'Account'],
	];
	const nav = el('nav', { class: 'tabs', role: 'tablist' });
	for (const [k, label] of tabs)
		nav.append(el('button', { type: 'button', role: 'tab', class: 'tab', 'data-tab': k, text: label, onclick: () => selectTab(k) }));
	const logout = el('button', { type: 'button', class: 'ghost', text: 'Log out', onclick: async () => {
		if (dirty && !confirm('Discard unsaved changes?')) return;
		try { await api('POST', '/api/logout', {}); } catch { /* ignore */ }
		dirty = false;
		session = null;
		showLogin('Logged out.');
	} });
	const header = el('header', { class: 'top' },
		el('div', { class: 'brand' }, el('strong', { text: 'Timelapse' }), el('span', { class: 'muted', text: ' Admin · v' + session.version })),
		nav,
		el('div', { class: 'who' }, el('span', { class: 'muted', text: session.username }), logout));
	const main = el('main', { class: 'content' });
	const saveBar = el('div', { class: 'savebar', hidden: true },
		el('span', { text: 'You have unsaved changes.' }),
		el('button', { type: 'button', class: 'ghost', text: 'Discard', onclick: () => {
			draft = newDraft();
			dirty = false;
			saveBar.hidden = true;
			selectTab(currentTab);
		} }),
		el('button', { type: 'button', class: 'primary', text: 'Save changes', onclick: save }));
	root.replaceChildren(header, main, saveBar);
	if (settings.initialPasswordFileExists)
		toast('You are using the generated initial password.  Change it on the Account tab.');
	if (!routeFromHash()) selectTab(currentTab);
}

const TAB_KEYS = ['status', 'cameras', 'ftp', 'site', 'account'];

/** Opens the tab (and camera) named by the URL fragment: #site, #cameras, #cameras/<id>.  Returns false if there is none. */
function routeFromHash() {
	const m = /^#([a-z]+)(?:\/([a-z0-9]{1,64}))?$/.exec(location.hash);
	if (!m || !TAB_KEYS.includes(m[1]) || !draft) return false;
	if (m[1] === 'cameras' && m[2]) {
		const i = draft.cameras.findIndex(c => c.id === m[2]);
		if (i >= 0) selectedCamera = i;
	}
	selectTab(m[1]);
	return true;
}
window.addEventListener('hashchange', () => { if (session && draft) routeFromHash(); });

function selectTab(k) {
	currentTab = k;
	// Keep the fragment in step (without adding history entries) so a reload stays on this tab.
	if (!location.hash.startsWith('#' + k) || (k !== 'cameras' && location.hash !== '#' + k))
		history.replaceState(null, '', '#' + k);
	for (const b of document.querySelectorAll('.tab')) b.setAttribute('aria-selected', String(b.dataset.tab === k));
	clearInterval(statusTimer);
	const main = document.querySelector('.content');
	main.replaceChildren();
	window.scrollTo(0, 0);
	if (k === 'status') renderStatus(main);
	else if (k === 'cameras') renderCameras(main);
	else if (k === 'ftp') renderFtp(main);
	else if (k === 'site') renderSite(main);
	else if (k === 'account') renderAccount(main);
}

async function save() {
	const btn = document.querySelector('.savebar .primary');
	btn.disabled = true;
	try {
		const r = await api('POST', '/api/settings', { revision: settings.revision, site: draft.site, cameras: draft.cameras, ftp: draft.ftp });
		settings = await api('GET', '/api/settings');
		draft = newDraft();
		dirty = false;
		document.querySelector('.savebar').hidden = true;
		toast('Settings saved.');
		selectTab(currentTab);
		return r;
	}
	catch (err) {
		const list = err.errors && err.errors.length ? err.errors : [err.message];
		showErrors(list);
	}
	finally {
		btn.disabled = false;
	}
}

function showErrors(list) {
	const close = el('button', { type: 'button', class: 'primary', text: 'OK' });
	const ul = el('ul');
	for (const e of list) ul.append(el('li', { text: e }));
	const dlg = el('dialog', { class: 'card' }, el('h2', { text: 'The settings were not saved' }), ul, el('div', { class: 'actions' }, close));
	close.addEventListener('click', () => { dlg.close(); dlg.remove(); });
	document.body.append(dlg);
	dlg.showModal();
}

// ------------------------------------------------------------------ status

function renderStatus(main) {
	const server = el('section', { class: 'card' });
	const camsBox = el('section', { class: 'cams-status' });
	main.append(server, camsBox);
	const clearBtn = el('button', { type: 'button', text: 'Clear caches' });
	const cacheHelp = el('p', { class: 'help', text: 'Timelapse saves each camera\'s list of days with images, so it does not have to walk the whole image archive after a restart, and keeps recently used images and bundle indexes in memory.  New images are picked up automatically.  If you delete, move or edit files in the image archive yourself, clear the caches: the day lists are rebuilt in the background by rescanning every camera\'s folder, which can take a while on slow disks.' });
	clearBtn.addEventListener('click', async () => {
		if (!confirm('Clear all caches and rescan the image archive?')) return;
		clearBtn.disabled = true;
		try {
			await api('POST', '/api/clear-caches', {});
			toast('Caches cleared.  Rescanning the image archive in the background.');
			refresh();
		}
		catch (e) { toast(e.message, true); }
		finally { clearBtn.disabled = false; }
	});
	async function refresh() {
		let s;
		try { s = await api('GET', '/api/status'); }
		catch (e) { server.replaceChildren(el('p', { class: 'error', text: e.message })); return; }
		const kv = el('dl', { class: 'kv' });
		const add = (k, v) => kv.append(el('dt', { text: k }), el('dd', { text: v }));
		add('Version', s.version);
		add('Running since', fmtTime(s.startedTime) + ' (' + fmtAge(s.startedTime).replace(' ago', '') + ')');
		add('Public site', s.publicServiceEnabled ? 'Enabled' : 'Disabled (503)');
		if (s.imageArchive) kv.append(el('dt', { text: 'Image archive' }), el('dd', { text: s.imageArchive.available ? s.imageArchive.path : s.imageArchive.path + ' can\u2019t be read (missing, empty or offline).  Day lists are kept as they are until it is back.', class: s.imageArchive.available ? '' : 'error' }));
		add('Image cache', fmtBytes(s.imageCache.bytes) + ' of ' + fmtBytes(s.imageCache.capacity) + ', ' + s.imageCache.count + ' images, ' +
			(s.imageCache.hits + s.imageCache.misses > 0 ? Math.round(100 * s.imageCache.hits / (s.imageCache.hits + s.imageCache.misses)) + '% hits' : 'no requests yet'));
		add('Memory', fmtBytes(s.memoryBytes));
		add('Platform', s.os + ' · ' + s.runtime);
		server.replaceChildren(el('h2', { text: 'Server' }), kv, el('div', { class: 'actions' }, clearBtn), cacheHelp);

		const cards = [];
		for (const c of s.cameras) {
			const img = el('img', { alt: '', loading: 'lazy', decoding: 'async' });
			if (c.latest) img.src = '/img/' + encodeURIComponent(c.id) + '/' + c.latest + '.jpg';
			const badges = el('div', { class: 'badges' });
			if (!c.visible) badges.append(el('span', { class: 'badge', text: 'Hidden' }));
			else if (!c.listed) badges.append(el('span', { class: 'badge', text: 'Unlisted' }));
			if (c.restricted) badges.append(el('span', { class: 'badge warn', text: 'IP-restricted' }));
			if (c.stale) badges.append(el('span', { class: 'badge warn', text: 'Stale' }));
			if (!c.scanned) badges.append(el('span', { class: 'badge', text: 'Scanning…' }));
			else if (c.rescanning) badges.append(el('span', { class: 'badge', text: 'Rescanning…' }));
			const kv2 = el('dl', { class: 'kv small' });
			const add2 = (k, v, cls) => kv2.append(el('dt', { text: k }), el('dd', { text: v, class: cls }));
			add2('Newest image', c.latest ? fmtTs(c.latest) + ' (' + fmtAge(c.latestTime) + ')' : 'none');
			add2('Archive', c.days ? c.days + ' days, ' + c.firstDay + ' → ' + c.lastDay : 'empty');
			add2('Upload folder', c.dumpDir ? c.dumpDir + (c.dumpDirExists ? '' : '  (missing)') : 'not configured', c.dumpDir && !c.dumpDirExists ? 'error' : null);
			if (c.dumpDir) {
				add2('Ingested', c.ingest.filesIngested + ' files' + (c.ingest.duplicatesDiscarded ? ', ' + c.ingest.duplicatesDiscarded + ' duplicates' : '') + (c.ingest.filesRejected ? ', ' + c.ingest.filesRejected + ' rejected' : '') + ' since start');
				add2('Waiting', String(c.ingest.pendingFiles));
				add2('Last upload', fmtAge(c.ingest.lastIngestTime));
				if (c.ingest.lastError) add2('Last error', c.ingest.lastError + ' (' + fmtAge(c.ingest.lastErrorTime) + ')', 'error');
			}
			if (c.ingest.queuedFiles) add2('Queued', c.ingest.queuedFiles + ' received while the image archive was unavailable; archived automatically when it is back', 'error');
			const pub = publicCameraUrl(c.id);
			const links = el('div', { class: 'cam-links' },
				el('a', { href: '#cameras/' + c.id, text: 'Camera settings' }),
				pub ? el('a', { href: pub, target: '_blank', rel: 'noopener', text: 'Public page ↗', title: pub + (c.visible ? '' : ' (hidden: visitors get a 404)') }) : null);
			cards.push(el('article', { class: 'card cam' },
				el('div', { class: 'thumb' }, img),
				el('div', { class: 'cam-body' }, el('h3', null, c.name + ' ', el('code', { text: c.id })), badges, kv2, links)));
		}
		camsBox.replaceChildren(el('h2', { text: 'Cameras' }), ...(cards.length ? cards : [el('p', { class: 'muted', text: 'No cameras are configured.  Add some on the Cameras tab.' })]));
	}
	refresh();
	statusTimer = setInterval(refresh, 15000);
}

// ------------------------------------------------------------------ cameras

const TIMESTAMP_SOURCES = [
	['FileModified', 'File modified time'],
	['FileCreated', 'File creation time'],
	['RegularExpression', 'Parse file name (regular expression)'],
	['DateTimeBinary', 'File name is a .NET DateTime.ToBinary() value'],
	['DateTimeBinaryWithTempF', 'DateTime.ToBinary() value + temperature (°F)'],
];

function newCamera() {
	return {
		id: '', name: 'New camera', visible: true, listed: true, dumpFolder: '', timestampSource: 'FileModified',
		timeZone: settings.serverTimeZone || '', timestampRegex: '^(\\d{4})(\\d{2})(\\d{2})(\\d{2})(\\d{2})(\\d{2})\\.jpg$',
		timestampRegexGroups: [1, 2, 3, 4, 5, 6], staleMessage: 'Offline', staleAfterHours: 12, allowedIpRanges: [],
	};
}

let selectedCamera = 0;

function renderCameras(main) {
	const list = el('ol', { class: 'cam-list', 'aria-label': 'Cameras, in display order' });
	const editor = el('section', { class: 'card editor' });
	const addBtn = el('button', { type: 'button', class: 'ghost', text: '+ Add camera', onclick: () => {
		draft.cameras.push(newCamera());
		selectedCamera = draft.cameras.length - 1;
		markDirty();
		redraw();
	} });
	const importBtn = el('button', { type: 'button', class: 'ghost', text: 'Import old Config.cfg…', onclick: () => importLegacy(redraw) });
	const legend = el('ul', { class: 'cam-legend', 'aria-label': 'Legend' },
		el('li', { class: 'state-public' }, el('span', { class: 'swatch' }), 'Public'),
		el('li', { class: 'state-unlisted' }, el('span', { class: 'swatch' }), svgIcon('unlisted'), 'Unlisted'),
		el('li', { class: 'state-hidden' }, el('span', { class: 'swatch' }), svgIcon('hidden'), 'Hidden'),
		el('li', null, svgIcon('lock'), 'IP allow list'),
		el('li', null, svgIcon('stale'), 'Stale'));
	main.append(el('div', { class: 'split' },
		el('aside', { class: 'card' }, el('h2', { text: 'Cameras' }), list, legend,
			el('p', { class: 'help', text: 'Drag the handle to change the order on the overview page (or focus it and press ↑ or ↓).' }),
			el('div', { class: 'actions' }, addBtn, importBtn)),
		editor));

	function fillItem(item, c) {
		const st = cameraState(c);
		item.className = 'cam-item state-' + st + (item.classList.contains('selected') ? ' selected' : '');
		const name = c.name || '(unnamed)';
		const pick = item.querySelector('.pick');
		pick.title = name + (c.id ? ' (' + c.id + ')' : '');
		const flags = [];
		if (st !== 'public') flags.push(svgIcon(st, STATE_LABELS[st]));
		if (c.allowedIpRanges.length) flags.push(svgIcon('lock', IP_LABEL));
		const stale = staleLabel(c);
		if (stale) flags.push(svgIcon('stale', stale));
		pick.replaceChildren(el('span', { class: 'name', text: name }), el('span', { class: 'flags' }, ...flags));
		pick.setAttribute('aria-label', name + (st === 'public' ? '' : ', ' + st) + (c.allowedIpRanges.length ? ', IP restricted' : '') + (stale ? ', stale' : ''));
		item.querySelector('.drag-handle').setAttribute('aria-label', 'Move ' + name + ' (drag, or press the up and down arrow keys)');
	}

	function redraw(focusHandleOf) {
		list.replaceChildren();
		draft.cameras.forEach((c, i) => {
			const handle = el('button', { type: 'button', class: 'drag-handle', title: 'Drag to reorder (or press ↑ ↓)' }, svgIcon('grip'));
			const pick = el('button', { type: 'button', class: 'pick', onclick: () => { selectedCamera = i; history.replaceState(null, '', '#cameras/' + (c.id || '')); redraw(); } });
			const item = el('li', { class: i === selectedCamera ? 'selected' : '' }, handle, pick);
			fillItem(item, c);
			handle.addEventListener('pointerdown', e => startDrag(e, i));
			handle.addEventListener('keydown', e => {
				const d = e.key === 'ArrowUp' ? -1 : e.key === 'ArrowDown' ? 1 : 0;
				if (!d) return;
				e.preventDefault();
				const to = i + d;
				if (to < 0 || to >= draft.cameras.length) return;
				moveCamera(i, to);
				redraw(to);
			});
			list.append(item);
		});
		if (focusHandleOf !== undefined && list.children[focusHandleOf]) list.children[focusHandleOf].querySelector('.drag-handle').focus();
		if (draft.cameras.length === 0) {
			editor.classList.remove('state-public', 'state-unlisted', 'state-hidden');
			editor.refreshIndicators = null;
			editor.replaceChildren(el('p', { class: 'muted', text: 'No cameras yet.' }));
			return;
		}
		selectedCamera = Math.min(selectedCamera, draft.cameras.length - 1);
		renderCameraEditor(editor, draft.cameras[selectedCamera], () => {
			draft.cameras.splice(selectedCamera, 1);
			selectedCamera = Math.max(0, selectedCamera - 1);
			markDirty();
			redraw();
		}, () => {
			const item = list.children[selectedCamera];
			if (item) fillItem(item, draft.cameras[selectedCamera]);
		});
	}

	function moveCamera(from, to) {
		const [c] = draft.cameras.splice(from, 1);
		draft.cameras.splice(to, 0, c);
		if (selectedCamera === from) selectedCamera = to;
		else if (from < selectedCamera && to >= selectedCamera) selectedCamera--;
		else if (from > selectedCamera && to <= selectedCamera) selectedCamera++;
		markDirty();
	}

	/**
	 * Drags an item by its handle with pointer events (mouse, touch and pen alike).  The item follows the pointer, the others
	 * slide out of the way, and the list scrolls when the pointer nears its top or bottom edge.
	 */
	function startDrag(e, from) {
		if (e.button !== 0 && e.pointerType === 'mouse') return;
		e.preventDefault();
		const handle = e.currentTarget;
		try { handle.setPointerCapture(e.pointerId); } catch { /* not an active pointer (synthetic events) */ }
		const items = [...list.children];
		const dragged = items[from];
		const tops = items.map(li => li.offsetTop);
		const step = items.length > 1 ? (tops[1] - tops[0]) : dragged.offsetHeight;
		const listTop = () => list.getBoundingClientRect().top;
		const startY = e.clientY - listTop() + list.scrollTop;
		let lastClientY = e.clientY, target = from, scrollTimer = 0;
		dragged.classList.add('dragging');
		list.classList.add('is-dragging');

		const update = () => {
			const dy = lastClientY - listTop() + list.scrollTop - startY;
			dragged.style.transform = 'translateY(' + dy + 'px)';
			const center = tops[from] + dy + dragged.offsetHeight / 2;
			target = from;
			for (let j = 0; j < items.length; j++) {
				if (j === from) continue;
				const mid = tops[j] + items[j].offsetHeight / 2;
				if (j > from && center > mid) target = j;
				if (j < from && center < mid && target > j) target = j;
			}
			for (let j = 0; j < items.length; j++) {
				if (j === from) continue;
				const shift = j > from && j <= target ? -step : j < from && j >= target ? step : 0;
				items[j].style.transform = shift ? 'translateY(' + shift + 'px)' : '';
			}
		};
		const autoScroll = () => {
			const r = list.getBoundingClientRect();
			const edge = 36;
			const v = lastClientY < r.top + edge ? -Math.ceil((r.top + edge - lastClientY) / 4) : lastClientY > r.bottom - edge ? Math.ceil((lastClientY - (r.bottom - edge)) / 4) : 0;
			if (v) { list.scrollTop += v; update(); }
			scrollTimer = requestAnimationFrame(autoScroll);
		};
		const move = ev => { lastClientY = ev.clientY; update(); };
		const end = ev => {
			handle.removeEventListener('pointermove', move);
			handle.removeEventListener('pointerup', end);
			handle.removeEventListener('pointercancel', end);
			cancelAnimationFrame(scrollTimer);
			list.classList.remove('is-dragging');
			for (const li of items) li.style.transform = '';
			dragged.classList.remove('dragging');
			if (ev.type === 'pointerup' && target !== from) {
				moveCamera(from, target);
				redraw(target);
			}
		};
		handle.addEventListener('pointermove', move);
		handle.addEventListener('pointerup', end);
		handle.addEventListener('pointercancel', end);
		scrollTimer = requestAnimationFrame(autoScroll);
		update();
	}

	redraw();
	// Stale is worked out from the newest image, so it comes from the status API.  Update the indicators in place when it
	// arrives, without redrawing the editor (which would take the focus away).
	api('GET', '/api/status').then(s => {
		cameraStatus = {};
		for (const x of s.cameras) cameraStatus[x.id] = { stale: x.stale, latestTime: x.latestTime };
		if (!list.isConnected) return;
		draft.cameras.forEach((c, i) => { if (list.children[i]) fillItem(list.children[i], c); });
		if (editor.refreshIndicators) editor.refreshIndicators();
	}).catch(() => { });
}

function renderCameraEditor(box, c, onDelete, onChange) {
	const bind = (input, prop, conv) => {
		input.addEventListener('input', () => {
			c[prop] = conv ? conv(input) : input.value;
			markDirty();
			if (prop === 'name' || prop === 'id' || prop === 'staleAfterHours') { onChange(); refreshIndicators(); }
		});
		return input;
	};
	const isNew = !settings.cameras.some(x => x.id === c.id && c.id);
	const id = bind(el('input', { value: c.id, maxlength: '64', pattern: '[a-z0-9]{1,64}', spellcheck: false, autocapitalize: 'none', required: true }), 'id', i => i.value.trim().toLowerCase());
	const name = bind(el('input', { value: c.name, maxlength: '100', required: true }), 'name');
	const visible = el('input', { type: 'checkbox', checked: c.visible });
	visible.addEventListener('change', () => { c.visible = visible.checked; markDirty(); onChange(); refreshIndicators(); });
	const listed = el('input', { type: 'checkbox', checked: c.listed });
	listed.addEventListener('change', () => { c.listed = listed.checked; markDirty(); onChange(); refreshIndicators(); });
	const dump = bind(el('input', { value: c.dumpFolder, maxlength: '200', spellcheck: false, placeholder: 'e.g. ' + (c.id || 'camera1') }), 'dumpFolder');
	const tz = bind(el('input', { value: c.timeZone, list: 'tz-list', spellcheck: false, placeholder: settings.serverTimeZone }), 'timeZone');
	let tzList = document.getElementById('tz-list');
	if (!tzList) {
		tzList = el('datalist', { id: 'tz-list' });
		for (const z of settings.timeZones) tzList.append(el('option', { value: z }));
		document.body.append(tzList);
	}
	const src = el('select');
	for (const [v, label] of TIMESTAMP_SOURCES) src.append(el('option', { value: v, text: label, selected: c.timestampSource === v }));
	const regex = bind(el('input', { value: c.timestampRegex, spellcheck: false, class: 'mono' }), 'timestampRegex');
	const groupNames = ['Year', 'Month', 'Day', 'Hour', 'Minute', 'Second'];
	const groups = el('div', { class: 'groups' });
	groupNames.forEach((g, gi) => {
		const inp = el('input', { type: 'number', min: '-1', max: '99', value: String(c.timestampRegexGroups[gi]), 'aria-label': g + ' capture group' });
		inp.addEventListener('input', () => { c.timestampRegexGroups[gi] = parseInt(inp.value, 10); markDirty(); });
		groups.append(el('label', { class: 'group' }, el('span', { text: g }), inp));
	});
	const regexBox = el('div', { class: 'subtle' },
		field('Pattern', regex, 'Matched against the file name.  Uses .NET regular expressions without backtracking constructs (no lookarounds or backreferences).'),
		el('div', { class: 'field' }, el('span', { class: 'label', text: 'Capture group for each part (-1 = use the file’s creation time)' }), groups));
	const showRegex = () => { regexBox.hidden = c.timestampSource !== 'RegularExpression'; };
	src.addEventListener('change', () => { c.timestampSource = src.value; markDirty(); showRegex(); });
	showRegex();

	const testName = el('input', { spellcheck: false, placeholder: 'e.g. 20240101120000.jpg', class: 'mono' });
	const testOut = el('span', { class: 'muted' });
	const testBtn = el('button', { type: 'button', class: 'ghost', text: 'Test', onclick: async () => {
		testOut.textContent = '…';
		try {
			const r = await api('POST', '/api/test-timestamp', { camera: c, fileName: testName.value || '20240101120000.jpg' });
			testOut.textContent = r.ok ? '→ ' + fmtTs(r.timestamp.substring(0, 14)) + (r.timestamp.length > 14 ? '  temp ' + r.timestamp.substring(15) : '') + (r.usedFileTime ? '  (from file time)' : '') : r.error;
			testOut.className = r.ok ? 'ok' : 'error';
		}
		catch (e) { testOut.textContent = e.message; testOut.className = 'error'; }
	} });

	const stale = bind(el('input', { value: c.staleMessage, maxlength: '100' }), 'staleMessage');
	const staleHours = bind(el('input', { type: 'number', min: '0', max: '8760', step: '0.5', value: String(c.staleAfterHours) }), 'staleAfterHours', i => parseFloat(i.value) || 0);
	const ips = el('textarea', { rows: '4', spellcheck: false, class: 'mono', placeholder: 'One per line: 203.0.113.7, 192.168.1.0/24, 10.0.0.5-10.0.0.20, 2001:db8::/32' });
	ips.value = c.allowedIpRanges.join('\n');
	ips.addEventListener('input', () => { c.allowedIpRanges = lines(ips.value); markDirty(); onChange(); refreshIndicators(); });

	const del = el('button', { type: 'button', class: 'danger', text: 'Remove camera', onclick: () => {
		if (confirm('Remove "' + c.name + '" from the configuration?  Its archived images are not deleted.')) onDelete();
	} });
	const preview = c.id && !isNew ? el('a', { href: '/img/' + encodeURIComponent(c.id) + '/latest.jpg', target: '_blank', rel: 'noopener', text: 'Open newest image' }) : null;

	// The camera list's colors and icons, repeated next to the settings they come from (always in full color, so their meaning
	// can be learned here); the editor's left edge has the list's stripe color and its header the camera's current icons.
	const headFlags = el('span', { class: 'flags' });
	const title = el('h2', { text: c.name || 'Camera' });
	const visibleField = checkField('Visible on the public site', visible, 'Hidden cameras get a 404 everywhere, but still archive uploads.');
	const listedField = checkField('Listed on the overview page', listed, 'Unlisted cameras are reachable only by direct link.');
	const ipsField = field('Allowed client addresses', ips, 'If not empty, only these addresses can see this camera; everyone else gets a 404 as if it did not exist.  The client address comes from the TCP connection, or from forwarding headers sent by a trusted proxy (Site tab).');
	const staleField = field('Stale after (hours)', staleHours, '0 = never stale.');
	const marker = (f, name, label) => {
		const ico = svgIcon(name, label);
		ico.classList.add('marker');
		f.querySelector('label').append(ico);
	};
	marker(visibleField, 'hidden', 'In the camera list, this icon and a grey stripe mean the camera is hidden');
	marker(listedField, 'unlisted', 'In the camera list, this icon and an amber stripe mean the camera is unlisted');
	marker(ipsField, 'lock', 'In the camera list, this icon means the camera has an IP allow list');
	marker(staleField, 'stale', 'In the camera list, this icon means the camera is stale: its newest image is older than this');
	const swatch = el('span', { class: 'swatch' });
	const stateText = el('span');
	const stateNote = el('p', { class: 'state-note' }, swatch, stateText);
	const staleNote = el('p', { class: 'help stale-now' });
	function refreshIndicators() {
		const st = cameraState(c);
		const stale = staleLabel(c);
		box.classList.remove('state-public', 'state-unlisted', 'state-hidden');
		box.classList.add('state-' + st);
		stateNote.className = 'state-note state-' + st;
		stateText.textContent = 'Camera list: ' + STATE_NAMES[st] + ' (' + { public: 'green', unlisted: 'amber', hidden: 'grey' }[st] + ' stripe).  ' + STATE_LABELS[st] + '.';
		staleNote.textContent = stale ? stale + '.  Uses the saved setting.' : '';
		staleNote.hidden = !stale;
		const flags = [];
		if (st !== 'public') flags.push(svgIcon(st, STATE_LABELS[st]));
		if (c.allowedIpRanges.length) flags.push(svgIcon('lock', IP_LABEL));
		if (stale) flags.push(svgIcon('stale', stale));
		headFlags.replaceChildren(...flags);
	}
	box.refreshIndicators = refreshIndicators;
	refreshIndicators();

	box.replaceChildren(
		el('div', { class: 'editor-head' }, el('div', { class: 'title' }, title, headFlags), preview),
		el('div', { class: 'cols' },
			field('ID', id, 'Lowercase letters and digits.  Appears in URLs (/' + (c.id || 'id') + ') and names the archive folder; changing it does not move existing images.'),
			field('Name', name)),
		el('div', { class: 'cols' }, visibleField, listedField),
		stateNote,
		el('h3', { text: 'Uploads' }),
		el('div', { class: 'cols' },
			field('Upload folder', dump, 'For uploads placed by another program (e.g. a separate FTP server), relative to the image dump root (' + settings.storage.imageDumpRoot + ').  Empty = no folder.  The built-in FTP server does not need this: create an account for the camera on the FTP tab.'),
			field('Time zone', tz, 'Used to file images by the camera’s local date.  Empty = the server’s time zone.')),
		field('Time stamp source', src),
		regexBox,
		el('div', { class: 'field' }, el('span', { class: 'label', text: 'Try a file name' }), el('div', { class: 'inline' }, testName, testBtn, testOut)),
		el('h3', { text: 'Display' }),
		el('div', { class: 'cols' },
			field('Stale message', stale, 'Shown over the camera’s tile when its newest image is too old.'),
			staleField),
		staleNote,
		el('h3', { text: 'Access' }),
		ipsField,
		el('div', { class: 'actions end' }, del));
}

// ------------------------------------------------------------------ ftp

const TLS_MODES = [
	['Optional', 'Optional: plain FTP or FTPS (AUTH TLS)'],
	['Required', 'Required: FTPS (AUTH TLS) only'],
	['Disabled', 'Disabled: plain FTP only'],
];

function table(headers, rows, emptyText) {
	if (!rows.length) return el('p', { class: 'muted', text: emptyText });
	const thead = el('thead', null, el('tr', null, ...headers.map(h => el('th', { text: h }))));
	const tbody = el('tbody');
	for (const r of rows) tbody.append(el('tr', null, ...r.map(c => el('td', null, c))));
	return el('div', { class: 'table-wrap' }, el('table', { class: 'data' }, thead, tbody));
}

function cameraName(id) {
	const c = settings.cameras.find(x => x.id === id);
	return c ? c.name : id + ' (missing)';
}

function applyFtpUsersResponse(r) {
	settings.ftpUsers = r.ftpUsers;
	// Account changes are saved immediately; keep unsaved edits elsewhere valid against the new revision.
	if (settings.revision === r.previousRevision) settings.revision = r.revision;
}

function renderFtp(main) {
	const statusBox = el('section', { class: 'card' });
	const sessionsBox = el('section', { class: 'card' });
	const usersBox = el('section', { class: 'card' });
	const bansBox = el('section', { class: 'card' });
	const settingsBox = el('section', { class: 'card' });
	const lockoutBox = el('section', { class: 'card' });
	const logBox = el('section', { class: 'card' });
	main.append(statusBox, usersBox, sessionsBox, bansBox, settingsBox, lockoutBox, logBox);
	renderFtpSettings(settingsBox);
	renderFtpLockoutSettings(lockoutBox);
	renderFtpLog(logBox);

	let last = null;
	async function refresh() {
		let s;
		try { s = await api('GET', '/api/ftp/status'); }
		catch (e) { statusBox.replaceChildren(el('h2', { text: 'FTP server' }), el('p', { class: 'error', text: e.message })); return; }
		last = s;
		const f = settings.ftp;
		const kv = el('dl', { class: 'kv' });
		const add = (k, v, cls) => kv.append(el('dt', { text: k }), el('dd', { text: v, class: cls }));
		add('State', !s.enabled ? 'Disabled' : s.running ? 'Running' : 'Not listening', s.enabled && !s.running ? 'error' : null);
		if (s.running) add('Listening on', s.endpoints.join(', '));
		for (const e of s.errors) add('Problem', e, 'error');
		if (s.enabled) {
			add('Passive ports', f.passivePortFirst + '–' + f.passivePortLast + ' (' + s.passiveReservations + ' in use)');
			add('TLS', f.tlsMode);
		}
		const t = s.totals;
		add('Activity', 'Since ' + fmtTime(s.startedTime) + ': ' + t.connections + ' connections, ' + t.logins + ' logins, ' + t.failedLogins + ' failed logins, ' +
			t.uploads + ' images archived (' + fmtBytes(t.uploadBytes) + ')' + (t.rejected ? ', ' + t.rejected + ' rejected' : '') + (t.refused ? ', ' + t.refused + ' connections refused' : ''));
		const help = s.enabled ? el('p', { class: 'help', text:
			'Client setup: server type FTP or FTPS (auth TLS), port ' + f.port + ', passive mode, base folder /.  ' +
			'Forward port ' + f.port + ' and ports ' + f.passivePortFirst + '–' + f.passivePortLast + ' (TCP) to this server' +
			(f.passiveAddress ? '.' : ', and set the passive address below if clients connect through NAT.') }) : null;
		statusBox.replaceChildren(el('h2', { text: 'FTP server' }), kv, ...(help ? [help] : []));

		sessionsBox.replaceChildren(el('h2', { text: 'Connections' }), table(
			['Address', 'Account', 'TLS', 'Connected', 'Last activity', 'Activity', ''],
			s.sessions.map(x => [
				x.ip, x.user || el('span', { class: 'muted', text: '(not logged in)' }), x.tls ? 'Yes' : 'No',
				fmtAge(x.connectedTime), fmtAge(x.lastActivityTime),
				x.transfer ? 'Uploading ' + x.transfer + ' (' + fmtBytes(x.transferBytes) + ')' : (x.lastCommand || ''),
				el('button', { type: 'button', class: 'mini', text: 'Disconnect', onclick: async () => {
					try { await api('POST', '/api/ftp/disconnect', { id: x.id }); toast('Disconnected.'); }
					catch (e) { toast(e.message, true); }
					refresh();
				} }),
			]), 'No one is connected.'));

		renderFtpUsers(usersBox, s, refresh);
		renderFtpBans(bansBox, s, refresh);
	}
	refresh();
	statusTimer = setInterval(refresh, 10000);
}

function renderFtpUsers(box, status, refresh) {
	const stats = new Map(status.users.map(u => [u.username.toLowerCase(), u]));
	const add = el('button', { type: 'button', class: 'ghost', text: '+ Add account', onclick: () => editFtpUser(null, refresh) });
	const rows = settings.ftpUsers.map(u => {
		const st = stats.get(u.username.toLowerCase()) || {};
		const flags = el('div', { class: 'badges' });
		if (!u.enabled) flags.append(el('span', { class: 'badge', text: 'Disabled' }));
		if (u.requireTls) flags.append(el('span', { class: 'badge', text: 'TLS' }));
		if (u.allowedIpRanges.length) flags.append(el('span', { class: 'badge', text: 'IP-restricted' }));
		if (u.importedHash) flags.append(el('span', { class: 'badge warn', text: 'Imported password', title: 'Upgraded to a modern hash at the next login' }));
		if (st.connected) flags.append(el('span', { class: 'badge ok', text: 'Connected' }));
		return [
			el('button', { type: 'button', class: 'link', text: u.username, onclick: () => editFtpUser(u, refresh) }),
			cameraName(u.cameraId),
			flags,
			st.lastLoginTime ? fmtAge(st.lastLoginTime) + ' from ' + st.lastLoginIp : '—',
			st.uploads ? st.uploads + ' (' + fmtBytes(st.uploadBytes) + '), last ' + fmtAge(st.lastUploadTime) : (st.rejected ? '0' : '—'),
			(st.rejected ? st.rejected + ' rejected uploads ' : '') + (st.failedLogins ? st.failedLogins + ' failed logins, last ' + fmtAge(st.lastFailureTime) + ' from ' + st.lastFailureIp : ''),
		];
	});
	box.replaceChildren(
		el('div', { class: 'editor-head' }, el('h2', { text: 'Accounts' }), add),
		el('p', { class: 'help', text: 'Each account uploads images for one camera.  Account changes are saved immediately.  Statistics count since the service started.' }),
		table(['Account', 'Camera', '', 'Last login', 'Images archived', 'Problems'], rows, 'No FTP accounts yet.'));
}

function editFtpUser(u, refresh) {
	const isNew = !u;
	const user = clone(u || { username: '', enabled: true, cameraId: settings.cameras.length ? settings.cameras[0].id : '', requireTls: false, allowedIpRanges: [], notes: '' });
	const name = el('input', { value: user.username, maxlength: '64', spellcheck: false, autocapitalize: 'none', required: true, autocomplete: 'off' });
	const cam = el('select');
	for (const c of settings.cameras) cam.append(el('option', { value: c.id, text: c.name + ' (' + c.id + ')', selected: c.id === user.cameraId }));
	if (!settings.cameras.some(c => c.id === user.cameraId)) cam.append(el('option', { value: user.cameraId, text: user.cameraId + ' (missing)', selected: true }));
	const enabled = el('input', { type: 'checkbox', checked: user.enabled });
	const tls = el('input', { type: 'checkbox', checked: user.requireTls });
	const ips = el('textarea', { rows: '3', spellcheck: false, class: 'mono', placeholder: 'One per line: 203.0.113.7, 192.168.1.0/24, 10.0.0.5-10.0.0.20' });
	ips.value = user.allowedIpRanges.join('\n');
	const notes = el('textarea', { rows: '2', maxlength: '500' });
	notes.value = user.notes;
	const pwMode = el('select');
	for (const [v, label] of (isNew ? [['generate', 'Generate a strong password'], ['set', 'Set a password']] : [['keep', 'Keep the current password'], ['generate', 'Generate a new password'], ['set', 'Set a new password']]))
		pwMode.append(el('option', { value: v, text: label }));
	const pw = el('input', { type: 'password', autocomplete: 'new-password', minlength: '8', maxlength: '256', hidden: true, placeholder: 'At least 8 characters' });
	pwMode.addEventListener('change', () => { pw.hidden = pwMode.value !== 'set'; if (!pw.hidden) pw.focus(); });
	const msg = el('div', { class: 'form-msg', role: 'alert' });
	const saveBtn = el('button', { type: 'submit', class: 'primary', text: isNew ? 'Create account' : 'Save account' });
	const cancel = el('button', { type: 'button', class: 'ghost', text: 'Cancel' });
	const del = isNew ? null : el('button', { type: 'button', class: 'danger', text: 'Delete account' });
	const form = el('form', { method: 'dialog' },
		el('h2', { text: isNew ? 'New FTP account' : 'FTP account ' + u.username }),
		el('div', { class: 'cols' },
			field('Username', name, 'Letters, digits and . _ - @'),
			field('Camera', cam, 'Images uploaded by this account are archived for this camera.  Only saved cameras are listed.')),
		el('div', { class: 'cols' },
			field('Password', pwMode),
			el('div', { class: 'field' }, el('span', { class: 'label', text: ' ' }), pw)),
		el('div', { class: 'cols' },
			checkField('Enabled', enabled),
			checkField('Require TLS (FTPS)', tls, 'Plain FTP logins are refused before the password is sent.')),
		field('Allowed client addresses', ips, 'If not empty, this account can log in only from these addresses.'),
		field('Notes', notes),
		msg,
		el('div', { class: 'actions' }, saveBtn, cancel, del ? el('span', { class: 'spacer' }) : null, del));
	const dlg = el('dialog', { class: 'card wide' }, form);
	const close = () => { dlg.close(); dlg.remove(); };
	cancel.addEventListener('click', close);
	if (del) del.addEventListener('click', async () => {
		if (!confirm('Delete the FTP account "' + u.username + '"?  Its connections are closed.  Images it uploaded stay in the archive.')) return;
		try {
			applyFtpUsersResponse(await api('POST', '/api/ftp/user-delete', { username: u.username }));
			close();
			toast('Account deleted.');
			refresh();
		}
		catch (e) { msg.textContent = e.errors ? e.errors.join(' ') : e.message; }
	});
	form.addEventListener('submit', async e => {
		e.preventDefault();
		msg.textContent = '';
		const body = {
			originalUsername: isNew ? null : u.username,
			user: { username: name.value.trim(), enabled: enabled.checked, cameraId: cam.value, requireTls: tls.checked, allowedIpRanges: lines(ips.value), notes: notes.value.trim() },
			generatePassword: pwMode.value === 'generate',
			newPassword: pwMode.value === 'set' ? pw.value : null,
		};
		if (pwMode.value === 'set' && pw.value.length < 8) { msg.textContent = 'The password must be at least 8 characters.'; return; }
		saveBtn.disabled = true;
		try {
			const r = await api('POST', '/api/ftp/user-save', body);
			applyFtpUsersResponse(r);
			pw.value = '';
			close();
			if (r.generatedPassword) showGeneratedPassword(body.user.username, r.generatedPassword);
			else toast('Account saved.');
			refresh();
		}
		catch (err) { msg.textContent = err.errors ? err.errors.join(' ') : err.message; }
		finally { saveBtn.disabled = false; }
	});
	document.body.append(dlg);
	dlg.showModal();
	if (isNew) name.focus();
}

function showGeneratedPassword(username, password) {
	const box = el('input', { value: password, readonly: true, class: 'mono', 'aria-label': 'Generated password' });
	const copy = el('button', { type: 'button', class: 'ghost', text: 'Copy', onclick: async () => {
		try { await navigator.clipboard.writeText(password); copy.textContent = 'Copied'; }
		catch { box.select(); }
	} });
	const ok = el('button', { type: 'button', class: 'primary', text: 'Done' });
	const f = settings.ftp;
	const dlg = el('dialog', { class: 'card' },
		el('h2', { text: 'Password for ' + username }),
		el('p', { class: 'notice', text: 'This password is shown only once.  Enter it in the camera or recording software now.' }),
		el('div', { class: 'inline' }, box, copy),
		el('p', { class: 'help', text: 'Port ' + f.port + ', passive mode, base folder /.' + (f.tlsMode !== 'Disabled' ? '  FTPS (auth TLS) is available.' : '') }),
		el('div', { class: 'actions' }, ok));
	ok.addEventListener('click', () => { box.value = ''; dlg.close(); dlg.remove(); });
	document.body.append(dlg);
	dlg.showModal();
	box.select();
}

function renderFtpBans(box, s, refresh) {
	const addr = el('input', { placeholder: 'IP address', spellcheck: false, class: 'mono' });
	const minutes = el('select');
	for (const [v, label] of [[60, '1 hour'], [1440, '1 day'], [10080, '1 week'], [43200, '30 days'], [525600, '1 year'], [5256000, '10 years']])
		minutes.append(el('option', { value: String(v), text: label, selected: v === 1440 }));
	const reason = el('input', { placeholder: 'Reason (optional)', maxlength: '200' });
	const banBtn = el('button', { type: 'button', class: 'ghost', text: 'Block', onclick: async () => {
		try {
			const r = await api('POST', '/api/ftp/ban', { address: addr.value.trim(), minutes: parseInt(minutes.value, 10), reason: reason.value });
			toast('Blocked ' + r.key + '.');
			addr.value = reason.value = '';
			refresh();
		}
		catch (e) { toast(e.message, true); }
	} });
	const lk = settings.ftp.lockout;
	box.replaceChildren(
		el('h2', { text: 'Blocked addresses' }),
		el('p', { class: 'help', text: lk.enabled
			? 'An address is blocked for ' + lk.banMinutes + ' minutes after ' + lk.maxFailures + ' failed logins within ' + lk.windowMinutes + ' minutes; each repeat within 24 hours doubles the time (up to ' + Math.round(lk.maxBanMinutes / 60) + ' hours).  IPv6 clients are tracked per /64 network.'
			: 'Automatic blocking is turned off (see Lockout below).  Manual blocks still apply.' }),
		table(['Address', 'Blocked', 'Until', 'Reason', 'Last account tried', 'Refused since', ''],
			s.bans.map(b => [
				el('code', { text: b.key }), fmtTime(b.startTime), fmtTime(b.untilTime), b.reason, b.lastUser || '—', String(b.refused),
				el('button', { type: 'button', class: 'mini', text: 'Unblock', onclick: async () => {
					try { await api('POST', '/api/ftp/unban', { key: b.key }); toast('Unblocked ' + b.key + '.'); }
					catch (e) { toast(e.message, true); }
					refresh();
				} }),
			]), 'No addresses are blocked.'),
		el('div', { class: 'inline block-form' }, addr, minutes, reason, banBtn),
		el('h3', { text: 'Recent failed logins' }),
		table(['Address', 'Failures in window', 'Last account tried', 'Last failure', 'Times blocked (24 h)'],
			s.recentFailures.map(x => [el('code', { text: x.key }), String(x.failures), x.lastUser || '—', fmtAge(x.lastFailureTime), String(x.banCount)]),
			'None.'));
}

function numField(obj, prop, label, help, min, max) {
	const inp = el('input', { type: 'number', min: String(min), max: String(max), step: '1', value: String(obj[prop]) });
	inp.addEventListener('input', () => { obj[prop] = parseInt(inp.value, 10); markDirty(); });
	return field(label, inp, help);
}
function boolField(obj, prop, label, help) {
	const inp = el('input', { type: 'checkbox', checked: obj[prop] });
	inp.addEventListener('change', () => { obj[prop] = inp.checked; markDirty(); });
	return checkField(label, inp, help);
}
function textField(obj, prop, label, help, attrs) {
	const inp = el('input', Object.assign({ value: obj[prop], spellcheck: false }, attrs || {}));
	inp.addEventListener('input', () => { obj[prop] = inp.value.trim(); markDirty(); });
	return field(label, inp, help);
}
function listField(obj, prop, label, help, placeholder) {
	const ta = el('textarea', { rows: '3', spellcheck: false, class: 'mono', placeholder });
	ta.value = obj[prop].join('\n');
	ta.addEventListener('input', () => { obj[prop] = lines(ta.value); markDirty(); });
	return field(label, ta, help);
}

function renderFtpSettings(box) {
	const f = draft.ftp;
	const tls = el('select');
	for (const [v, label] of TLS_MODES) tls.append(el('option', { value: v, text: label, selected: f.tlsMode === v }));
	tls.addEventListener('change', () => { f.tlsMode = tls.value; markDirty(); });
	box.append(
		el('h2', { text: 'Server settings' }),
		el('p', { class: 'help', text: 'Uploads only: downloads, active mode and SFTP are not supported.  Changes take effect when saved; changing ports restarts the FTP listeners and ends open connections.' }),
		boolField(f, 'enabled', 'FTP server enabled', 'The folder-based upload ingestion (Upload folder on the Cameras tab) works whether or not this is on.'),
		el('div', { class: 'cols' },
			numField(f, 'port', 'Port', 'The standard port is 21.  On Linux, ports below 1024 are not allowed; forward 21 to this port on your router instead.', 1, 65535),
			field('TLS (FTPS)', tls, 'Uses the same certificate as the web ports.')),
		el('div', { class: 'cols' },
			numField(f, 'passivePortFirst', 'Passive ports: first', 'Each port carries one transfer at a time per client address.', 1024, 65535),
			numField(f, 'passivePortLast', 'Passive ports: last', 'Must not overlap any other port used by Timelapse.', 1024, 65535)),
		el('div', { class: 'cols' },
			textField(f, 'passiveAddress', 'Passive address', 'Public host name or IPv4 address put in PASV replies (needed behind NAT).  Empty = the address the client connected to.', { maxlength: '253', placeholder: 'e.g. cams.example.com' }),
			boolField(f, 'localPassiveAddressForPrivateClients', 'Use the local address for LAN and VPN clients', 'Clients from private, loopback and CGNAT/VPN (100.64.0.0/10) addresses get the address they connected to.')),
		listField(f, 'bindAddresses', 'Bind addresses', 'Empty = all interfaces.  One IP address per line.', 'e.g. 0.0.0.0'),
		el('h3', { text: 'Limits' }),
		el('div', { class: 'cols' },
			numField(f, 'maxConnections', 'Max connections', null, 1, 10000),
			numField(f, 'maxConnectionsPerIp', 'Max connections per address', null, 1, 1000)),
		el('div', { class: 'cols' },
			numField(f, 'idleTimeoutSeconds', 'Idle timeout (seconds)', null, 10, 3600),
			numField(f, 'maxFileMegabytes', 'Max file size (MiB)', null, 1, 1024)),
		numField(f, 'stagingQuotaMegabytes', 'Staging quota per account (MiB)', 'Room for files with non-image names (e.g. temporary names before a rename).  Leftovers are deleted after 24 hours.', 1, 100000),
		el('h3', { text: 'Logging' }),
		el('div', { class: 'cols' },
			boolField(f, 'logCommands', 'Log every command and reply', 'Passwords are never logged.  Logins, uploads, refusals and blocks are always logged.'),
			numField(f, 'logMaxMegabytes', 'Log size limit (MiB)', 'One file per day; the oldest are deleted beyond this, but never the newest two.  A single day cannot grow past this either.', 1, 100000)));
}

function renderFtpLockoutSettings(box) {
	const l = draft.ftp.lockout;
	box.append(
		el('h2', { text: 'Lockout' }),
		boolField(l, 'enabled', 'Block addresses after repeated failed logins'),
		el('div', { class: 'cols' },
			numField(l, 'maxFailures', 'Failed logins allowed', null, 1, 1000),
			numField(l, 'windowMinutes', 'Within (minutes)', null, 1, 10080)),
		el('div', { class: 'cols' },
			numField(l, 'banMinutes', 'First block (minutes)', 'Doubles for each repeat within 24 hours.', 1, 525600),
			numField(l, 'maxBanMinutes', 'Longest block (minutes)', null, 1, 5256000)),
		listField(l, 'exemptIpRanges', 'Never block', 'Addresses or ranges that are never blocked automatically, e.g. your LAN.  Failed logins from them are still logged.', 'e.g. 192.168.1.0/24'));
}

function renderFtpLog(box) {
	const file = el('select', { 'aria-label': 'Log file' });
	const filter = el('input', { placeholder: 'Filter (text or IP address)', spellcheck: false });
	const count = el('select', { 'aria-label': 'Lines' });
	for (const n of [200, 1000, 5000]) count.append(el('option', { value: String(n), text: 'Last ' + n + ' lines', selected: n === 1000 }));
	const out = el('pre', { class: 'log' });
	const info = el('p', { class: 'help' });
	const dl = el('a', { text: 'Download', class: 'button-link' });
	const show = async () => {
		if (!file.value) { out.textContent = ''; info.textContent = 'No log files yet.'; return; }
		dl.href = '/api/ftp/log-download?file=' + encodeURIComponent(file.value);
		try {
			const r = await api('GET', '/api/ftp/log?file=' + encodeURIComponent(file.value) + '&lines=' + count.value + '&filter=' + encodeURIComponent(filter.value));
			out.textContent = r.lines.join('\n');
			info.textContent = (filter.value ? r.matched + ' matching lines' : r.matched + ' lines') + (r.truncated ? ', showing the last ' + r.lines.length : '') + '.';
			out.scrollTop = out.scrollHeight;
		}
		catch (e) { out.textContent = ''; info.textContent = e.message; }
	};
	let timer = 0;
	filter.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(show, 350); });
	file.addEventListener('change', show);
	count.addEventListener('change', show);
	const reload = el('button', { type: 'button', class: 'ghost', text: 'Refresh', onclick: () => load() });
	async function load() {
		const keep = file.value;
		try {
			const r = await api('GET', '/api/ftp/logs');
			file.replaceChildren(...r.files.map(f => el('option', { value: f.name, text: f.name + ' (' + fmtBytes(f.size) + ')' })));
			if (keep && r.files.some(f => f.name === keep)) file.value = keep;
			info.title = r.folder;
		}
		catch (e) { info.textContent = e.message; }
		show();
	}
	box.append(el('h2', { text: 'Log' }), el('div', { class: 'inline log-controls' }, file, count, filter, reload, dl), info, out);
	load();
}

// ------------------------------------------------------------------ site

function renderSite(main) {
	const s = draft.site;
	const bindText = (input, prop) => { input.addEventListener('input', () => { s[prop] = input.value; markDirty(); }); return input; };
	const title = bindText(el('input', { value: s.title, maxlength: '100' }), 'title');
	const heading = bindText(el('input', { value: s.heading, maxlength: '200' }), 'heading');
	const enabled = el('input', { type: 'checkbox', checked: s.publicServiceEnabled });
	enabled.addEventListener('change', () => { s.publicServiceEnabled = enabled.checked; markDirty(); });
	const proxies = el('textarea', { rows: '3', spellcheck: false, class: 'mono', placeholder: 'e.g. 127.0.0.1' });
	proxies.value = s.trustedProxies.join('\n');
	proxies.addEventListener('input', () => { s.trustedProxies = lines(proxies.value); markDirty(); });
	const origin = bindText(el('input', { value: s.publicOrigin || '', maxlength: '200', spellcheck: false, autocapitalize: 'none', class: 'mono', placeholder: 'e.g. https://timelapse.example.com' }), 'publicOrigin');
	const cf = el('input', { type: 'checkbox', checked: s.useCfConnectingIp });
	cf.addEventListener('change', () => { s.useCfConnectingIp = cf.checked; markDirty(); });
	s.exportAllowedIpRanges ??= [];
	const exporters = el('textarea', { rows: '3', spellcheck: false, class: 'mono', placeholder: 'e.g. 192.168.1.0/24' });
	exporters.value = s.exportAllowedIpRanges.join('\n');
	exporters.addEventListener('input', () => { s.exportAllowedIpRanges = lines(exporters.value); markDirty(); });

	const sv = settings.server, st = settings.storage;
	const kv = el('dl', { class: 'kv' });
	const add = (k, v) => kv.append(el('dt', { text: k }), el('dd', { text: v }));
	add('Public HTTP port', sv.httpPort > 0 ? String(sv.httpPort) : 'disabled');
	add('Public HTTPS port', sv.httpsPort > 0 ? String(sv.httpsPort) : 'disabled');
	add('Admin port (HTTPS)', String(sv.adminHttpsPort));
	add('Public bind addresses', sv.publicBindAddresses.length ? sv.publicBindAddresses.join(', ') : 'all');
	add('Admin bind addresses', sv.adminBindAddresses.length ? sv.adminBindAddresses.join(', ') : 'all');
	add('Admin allowed from', sv.adminAllowedIpRanges.join(', '));
	add('TLS certificate', sv.certificate);
	add('Request log', sv.logRequests ? 'on' : 'off');
	add('Image archive', st.imageArchivePath);
	add('Image dump root', st.imageDumpRoot);
	add('Image cache', st.imageCacheMegabytes + ' MiB');
	add('Upload check interval', st.ingestIntervalSeconds + ' s');
	add('Max image size', st.maxImageMegabytes + ' MiB');
	add('Data directory', settings.dataDir);

	main.append(
		el('section', { class: 'card' }, el('h2', { text: 'Public site' }),
			el('div', { class: 'cols' }, field('Site title', title, 'Browser tab title.'), field('Overview heading', heading, 'Shown at the top of the overview page.  Empty = site title.')),
			field('Public address', origin, 'How visitors reach the public site (scheme, host name and optional port), used for the links to camera pages in this console.  Empty = this console’s host name with the public HTTPS port' + (settings.server.httpsPort > 0 ? ' (' + settings.server.httpsPort + ')' : '') + '.'),
			checkField('Public site enabled', enabled, 'When off, the public site answers 503 Service Unavailable.  Uploads are still archived.')),
		el('section', { class: 'card' }, el('h2', { text: 'Reverse proxies' }),
			field('Trusted proxy addresses', proxies, 'Only connections from these addresses may supply the client address in X-Forwarded-For (read right to left, skipping trusted proxies).  Put WebProxy or cloudflared here.  One address or range per line.'),
			checkField('Use the CF-Connecting-IP header from trusted proxies', cf, 'Enable when Cloudflare (e.g. a Cloudflare Tunnel) is in front of Timelapse.')),
		el('section', { class: 'card' }, el('h2', { text: 'Video export' }),
			field('Allowed client addresses', exporters, 'Visitors from these addresses get an Export video button in the camera viewer, for the cameras they can see.  Their browser downloads every image in the chosen range and encodes the video itself, so each export costs this server as much bandwidth and disk reading as playing the whole range.  Empty = no one.  One address or range per line (0.0.0.0/0 and ::/0 = everyone).  The client address is judged as for cameras: see /testip on the public site.')),
		el('section', { class: 'card' }, el('h2', { text: 'Server and storage' }),
			el('p', { class: 'help', text: 'These settings can only be changed by editing ' + settings.settingsFile + ' on the server, then restarting the service.  This keeps network, TLS and file system configuration out of reach of the web interface.' }),
			kv));
}

function importLegacy(after) {
	const file = el('input', { type: 'file', accept: '.cfg,.xml,text/xml' });
	const text = el('textarea', { rows: '6', class: 'mono', spellcheck: false, placeholder: 'Or paste the contents of Config.cfg here' });
	const out = el('div');
	const close = el('button', { type: 'button', class: 'ghost', text: 'Close' });
	const run = el('button', { type: 'button', class: 'primary', text: 'Read file' });
	const dlg = el('dialog', { class: 'card wide' },
		el('h2', { text: 'Import from the previous version' }),
		el('p', { class: 'help', text: 'Reads the Config.cfg of the old TimelapseService.  Cameras that store images are added (existing IDs are skipped).  User accounts, passwords, third-party cameras, styling, redirects and throttling are not imported.  Nothing is saved until you click Save changes.' }),
		field('Config.cfg', file), text, el('div', { class: 'actions' }, run, close), out);
	close.addEventListener('click', () => { dlg.close(); dlg.remove(); });
	file.addEventListener('change', async () => { if (file.files[0]) text.value = await file.files[0].text(); });
	run.addEventListener('click', async () => {
		out.replaceChildren();
		let r;
		try { r = await api('POST', '/api/legacy-import', { xml: text.value }); }
		catch (e) { out.append(el('p', { class: 'error', text: e.message })); return; }
		const existing = new Set(draft.cameras.map(c => c.id));
		const fresh = r.cameras.filter(c => !existing.has(c.id));
		const ul = el('ul');
		for (const c of r.cameras) ul.append(el('li', { text: c.id + ' — ' + c.name + (existing.has(c.id) ? ' (already configured; skipped)' : '') }));
		const warn = el('ul', { class: 'warnings' });
		for (const w of r.warnings) warn.append(el('li', { text: w }));
		const applySite = el('input', { type: 'checkbox', checked: true });
		const add = el('button', { type: 'button', class: 'primary', text: 'Add ' + fresh.length + ' camera(s)', disabled: fresh.length === 0 && !r.title, onclick: () => {
			// Server-produced objects use PascalCase keys only if serialized that way; normalize to the editor's camelCase shape.
			for (const c of fresh) draft.cameras.push(Object.assign(newCamera(), c));
			if (applySite.checked) {
				if (r.title) draft.site.title = r.title;
				if (r.heading) draft.site.heading = r.heading;
				for (const p of r.trustedProxies) if (!draft.site.trustedProxies.includes(p)) draft.site.trustedProxies.push(p);
			}
			markDirty();
			dlg.close();
			dlg.remove();
			after();
			toast('Imported.  Review the cameras, then click Save changes.');
		} });
		out.append(el('h3', { text: 'Cameras found' }), ul,
			r.warnings.length ? el('h3', { text: 'Notes' }) : null, r.warnings.length ? warn : null,
			r.imageArchivePath ? el('p', { class: 'help', text: 'The old image archive was at ' + r.imageArchivePath + '.  To use it, set Storage.ImageArchivePath in settings.json and restart.' }) : null,
			checkField('Also apply the site title (' + (r.title || 'none') + '), heading and trusted proxies', applySite),
			el('div', { class: 'actions' }, add));
	});
	document.body.append(dlg);
	dlg.showModal();
}

// ------------------------------------------------------------------ account

function renderAccount(main) {
	const cur = el('input', { type: 'password', autocomplete: 'current-password', required: true, maxlength: '256' });
	const p1 = el('input', { type: 'password', autocomplete: 'new-password', required: true, minlength: '10', maxlength: '256' });
	const p2 = el('input', { type: 'password', autocomplete: 'new-password', required: true, minlength: '10', maxlength: '256' });
	const user = el('input', { autocomplete: 'username', value: session.username, maxlength: '64', spellcheck: false, autocapitalize: 'none' });
	const msg = el('p', { class: 'form-msg', role: 'alert' });
	const btn = el('button', { type: 'submit', class: 'primary', text: 'Change password' });
	const form = el('form', { class: 'card narrow' }, el('h2', { text: 'Admin account' }),
		settings.initialPasswordFileExists ? el('p', { class: 'notice', text: 'You are still using the generated initial password (stored in initial-admin-password.txt on the server).  Changing it deletes that file.' }) : null,
		field('Username', user), field('Current password', cur), field('New password', p1, 'At least 10 characters.  A password manager is recommended.'), field('Confirm new password', p2), msg, btn);
	form.addEventListener('submit', async e => {
		e.preventDefault();
		msg.textContent = '';
		if (p1.value !== p2.value) { msg.textContent = 'The new passwords do not match.'; return; }
		btn.disabled = true;
		try {
			const r = await api('POST', '/api/password', { currentPassword: cur.value, newPassword: p1.value, newUsername: user.value.trim() !== session.username ? user.value.trim() : null });
			session.username = r.username;
			settings.initialPasswordFileExists = false;
			cur.value = p1.value = p2.value = '';
			document.querySelector('.who .muted').textContent = r.username;
			toast('Password changed.  Other sessions were logged out.');
			selectTab('account');
		}
		catch (err) {
			msg.textContent = err.errors ? err.errors.join(' ') : err.message;
		}
		finally { btn.disabled = false; }
	});
	main.append(form);
}

// ------------------------------------------------------------------ start

(async () => {
	try {
		const s = await api('GET', '/api/session');
		if (s.loggedIn) { session = s; await showConsole(); }
		else showLogin();
	}
	catch (e) {
		root.replaceChildren(el('p', { class: 'error', text: 'The admin console could not be loaded: ' + e.message }));
	}
})();
