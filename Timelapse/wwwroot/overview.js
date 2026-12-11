// Camera overview: a grid of the newest image from every listed camera.
import { el, getJSON, icon, imageUrl, relativeAge, formatDateTime, formatTemp, toast } from './util.js';

const REFRESH_MS = 60000;
const DENSITIES = [
	{ key: 's', label: 'Small tiles' },
	{ key: 'm', label: 'Medium tiles' },
	{ key: 'l', label: 'Large tiles' },
];

export function showOverview(root) {
	document.body.classList.add('page-overview');
	let density = localStorage.getItem('tl.density') || 'm';
	if (!DENSITIES.some(d => d.key === density)) density = 'm';

	const heading = el('h1', { class: 'site-title' });
	const densityGroup = el('div', { class: 'segmented', role: 'group', 'aria-label': 'Tile size' });
	for (const d of DENSITIES) {
		const b = el('button', { type: 'button', class: 'seg', 'aria-pressed': String(d.key === density), title: d.label, 'aria-label': d.label, 'data-density': d.key, onclick: () => setDensity(d.key) });
		b.append(el('span', { class: 'seg-dot seg-' + d.key, 'aria-hidden': 'true' }));
		densityGroup.append(b);
	}
	const header = el('header', { class: 'overview-header' }, heading, densityGroup);
	const grid = el('main', { class: 'grid density-' + density, 'aria-busy': 'true' });
	const footer = el('footer', { class: 'overview-footer' });
	root.append(header, grid, footer);

	function setDensity(k) {
		density = k;
		localStorage.setItem('tl.density', k);
		grid.className = 'grid density-' + k;
		for (const b of densityGroup.children)
			b.setAttribute('aria-pressed', String(b.dataset.density === k));
	}

	const tiles = new Map(); // camera id -> { a, img, name, age, meta, data }
	let clockSkew = 0; // server time - client time

	function buildTile(c) {
		const img = el('img', { class: 'tile-img', alt: '', decoding: 'async', loading: 'lazy', draggable: false });
		img.addEventListener('load', () => a.classList.add('loaded'));
		img.addEventListener('error', () => a.classList.add('noimage'));
		const name = el('span', { class: 'tile-name' });
		const age = el('span', { class: 'tile-age' });
		const temp = el('span', { class: 'tile-temp' });
		const lock = el('span', { class: 'tile-lock', title: 'Restricted camera: only visible from allowed networks' });
		lock.append(icon('lock'));
		const stale = el('span', { class: 'tile-stale' });
		const caption = el('span', { class: 'tile-caption' }, el('span', { class: 'tile-title' }, lock, name), el('span', { class: 'tile-meta' }, temp, age));
		const a = el('a', { class: 'tile', href: '/' + c.id }, el('span', { class: 'tile-frame' }, img, stale), caption);
		const t = { a, img, name, age, temp, lock, stale, data: null };
		tiles.set(c.id, t);
		return t;
	}

	function updateTile(t, c) {
		const prev = t.data;
		t.data = c;
		t.name.textContent = c.name;
		t.lock.hidden = !c.restricted;
		const tempText = formatTemp(c.temp);
		t.temp.textContent = tempText || '';
		t.temp.hidden = !tempText;
		t.a.classList.toggle('stale', !!c.stale);
		t.stale.textContent = c.stale ? (c.staleMessage || 'Offline') : '';
		t.stale.hidden = !c.stale;
		if (c.latest) {
			if (!prev || prev.latest !== c.latest) {
				t.img.src = imageUrl(c.id, c.latest);
				t.img.alt = c.name + ', ' + formatDateTime(c.latest);
			}
			t.a.classList.remove('noimage');
		}
		else {
			t.img.removeAttribute('src');
			t.a.classList.add('noimage');
		}
		updateAge(t);
	}

	function updateAge(t) {
		const c = t.data;
		if (!c || !c.latestTime) {
			t.age.textContent = c && c.latest ? '' : 'No images';
			t.age.title = '';
			return;
		}
		t.age.textContent = relativeAge(Date.now() + clockSkew - c.latestTime);
		t.age.title = formatDateTime(c.latest) + ' (camera time)';
	}

	async function refresh(initial) {
		try {
			const data = await getJSON('/api/cameras');
			clockSkew = data.serverTime - Date.now();
			heading.textContent = data.heading || data.title || 'Cameras';
			document.title = data.title || 'Cameras';
			const seen = new Set();
			for (const c of data.cameras) {
				seen.add(c.id);
				let t = tiles.get(c.id);
				if (!t) t = buildTile(c);
				updateTile(t, c);
			}
			// Keep tiles in server order; remove cameras that disappeared.
			for (const [id, t] of tiles) {
				if (!seen.has(id)) {
					t.a.remove();
					tiles.delete(id);
				}
			}
			const ordered = data.cameras.map(c => tiles.get(c.id).a);
			if (ordered.some((a, i) => grid.children[i] !== a))
				grid.replaceChildren(...ordered);
			if (data.cameras.length === 0)
				grid.replaceChildren(el('p', { class: 'empty', text: 'There are no cameras to show.' }));
			grid.setAttribute('aria-busy', 'false');
			footer.textContent = '';
		}
		catch (e) {
			if (initial)
				grid.replaceChildren(el('p', { class: 'empty', text: 'The camera list could not be loaded. ' + e.message }));
			else
				toast('Could not refresh: ' + e.message, true);
		}
	}

	refresh(true);
	let timer = setInterval(() => refresh(false), REFRESH_MS);
	setInterval(() => { for (const t of tiles.values()) updateAge(t); }, 15000);
	// Refresh promptly when the tab becomes visible again; don't poll while hidden.
	document.addEventListener('visibilitychange', () => {
		clearInterval(timer);
		if (!document.hidden) {
			refresh(false);
			timer = setInterval(() => refresh(false), REFRESH_MS);
		}
	});
}
