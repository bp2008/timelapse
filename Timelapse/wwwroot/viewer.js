// Camera viewer: one camera's archive, with a day timeline, calendar, zoom/pan, and timelapse playback that continues
// across days and then follows new images live.
import {
	el, icon, iconButton, getJSON, HttpError, imageUrl, toast, clamp,
	formatDate, formatDateShort, formatTime, formatTimeShort, formatTemp, relativeAge, dayKey, dayOf, secondsOf,
} from './util.js';
import { ZoomPan } from './zoom.js';
import { Timeline } from './timeline.js';
import { Calendar } from './calendar.js';
import { YearView } from './yearview.js';

const SPEEDS = [0.5, 1, 2, 5, 10, 20, 30, 45, 60]; // maximum frames per second (playback never outruns loading)
// Which images playback shows: every one, or one per clock hour or calendar day (the nearest to the time of the image
// playback started from: its minutes and seconds past the hour, or its time of day).
const STEPS = { all: 'All images', hour: 'Hourly', day: 'Daily' };
const LIVE_POLL_MS = 30000;
const DECODED_BUDGET = 600 * 1024 * 1024; // approximate memory for decoded frames kept ready
const FULL_CONCURRENCY = 6;  // parallel image loads for playback and preloading
const SCRUB_CONCURRENCY = 2; // while dragging the timeline: at most this many in flight, plus one waiting (the newest position)

export function showViewer(root, cameraId) {
	document.body.classList.add('page-viewer');
	new Viewer(root, cameraId).init();
}

/**
 * Loads and decodes frames ahead of time with bounded concurrency and memory.  Decoded <img> elements are swapped into the
 * page directly, so showing a preloaded frame never flickers or re-decodes.
 */
class FrameLoader {
	constructor(cameraId) {
		this.cameraId = cameraId;
		this.entries = new Map(); // ts -> entry, in LRU order
		this.queue = [];
		this.active = 0;
		this.concurrency = FULL_CONCURRENCY;
		this.max = 40;
		this.pinned = null;
	}

	load(ts, priority) {
		let e = this.entries.get(ts);
		if (e) {
			this.entries.delete(ts);
			this.entries.set(ts, e);
			if (priority && e.state === 'queued') {
				const qi = this.queue.indexOf(e);
				if (qi > 0) { this.queue.splice(qi, 1); this.queue.unshift(e); }
			}
			return e.promise;
		}
		e = { ts, state: 'queued', img: null };
		e.promise = new Promise(resolve => { e.resolve = resolve; });
		this.entries.set(ts, e);
		if (priority) this.queue.unshift(e); else this.queue.push(e);
		this.pump();
		this.evict();
		return e.promise;
	}

	isReady(ts) {
		const e = this.entries.get(ts);
		return !!e && e.state === 'done';
	}

	/** Forgets queued (not yet started) requests except those listed. */
	prune(keep) {
		this.queue = this.queue.filter(e => {
			if (keep.has(e.ts)) return true;
			this.entries.delete(e.ts);
			e.resolve(null);
			return false;
		});
	}

	/** Changes how many loads may run at once (loads already running are not interrupted). */
	setConcurrency(n) {
		this.concurrency = n;
		this.pump();
	}

	pump() {
		while (this.active < this.concurrency && this.queue.length) {
			const e = this.queue.shift();
			if (this.entries.get(e.ts) !== e) continue;
			this.start(e);
		}
	}

	start(e) {
		this.active++;
		e.state = 'loading';
		const img = new Image();
		img.decoding = 'async';
		img.draggable = false;
		img.className = 'frame';
		img.src = imageUrl(this.cameraId, e.ts);
		const done = (ok) => {
			this.active--;
			if (ok) {
				e.state = 'done';
				e.img = img;
				this.adjustBudget(img);
				e.resolve(img);
			}
			else {
				e.state = 'error';
				if (this.entries.get(e.ts) === e) this.entries.delete(e.ts);
				e.resolve(null);
			}
			this.pump();
		};
		img.decode().then(() => done(true), () => done(img.complete && img.naturalWidth > 0));
	}

	adjustBudget(img) {
		const bytes = Math.max(1, img.naturalWidth * img.naturalHeight * 4);
		this.max = clamp(Math.floor(DECODED_BUDGET / bytes), 12, 120);
	}

	evict() {
		for (const [ts, e] of this.entries) {
			if (this.entries.size <= this.max) break;
			if (e.state === 'loading' || ts === this.pinned) continue;
			if (e.state === 'queued') {
				const qi = this.queue.indexOf(e);
				if (qi >= 0) this.queue.splice(qi, 1);
				e.resolve(null);
			}
			this.entries.delete(ts);
		}
	}
}

class Viewer {
	constructor(root, cameraId) {
		this.root = root;
		this.cameraId = cameraId;
		this.days = new Map(); // "yyyy-MM-dd" -> { day, frames, temps, prev, next }
		this.dayRequests = new Map();
		this.loader = new FrameLoader(cameraId);
		this.cur = null; // { day, i }
		this.shownTs = null;
		this.playing = false;
		this.playToken = 0;
		this.showToken = 0;
		this.paceWake = { fn: null }; // re-checks the playback wait when the speed changes or playback stops
		this.navSeq = 0;       // increases with every navigation request and every frame shown by playback
		this.displayedSeq = 0; // navSeq of the frame on screen; older requests that finish late are not shown
		this.warmedDays = new Set();
		const savedFps = +localStorage.getItem('tl.fps');
		this.fps = SPEEDS.includes(savedFps) ? savedFps : 10;
		const savedStep = localStorage.getItem('tl.step');
		this.step = Object.hasOwn(STEPS, savedStep) ? savedStep : 'all';
		this.anchor = 0; // seconds since midnight that hourly and daily playback aim for (set when playback starts)
		this.clockSkew = 0;
	}

	// ---------------------------------------------------------------- setup

	async init() {
		this.buildDom();
		try {
			this.info = await getJSON('/api/cameras/' + this.cameraId);
		}
		catch (e) {
			this.fatal(e instanceof HttpError && e.status === 404 ? 'This camera does not exist.' : 'The camera could not be loaded: ' + e.message);
			return;
		}
		this.clockSkew = this.info.serverTime - Date.now();
		this.nameEl.textContent = this.info.name;
		this.siteTitle = this.info.title || '';
		this.restrictedEl.hidden = !this.info.restricted;
		if (this.info.export) this.enableExport();
		getJSON('/api/cameras/' + this.cameraId + '/days').then(d => { this.calendar.setMonths(d.months); this.yearView.refresh(); }).catch(() => { });

		const t = new URLSearchParams(location.search).get('t');
		let start = null;
		if (t && /^\d{14}$/.test(t))
			start = await this.positionNear(dayOf(t), t.substring(8));
		if (!start && this.info.latest)
			start = await this.positionNear(dayOf(this.info.latest), this.info.latest.substring(8));
		if (!start && this.info.lastDay)
			start = await this.positionNear(this.info.lastDay, '235959');
		if (!start) {
			this.fatal(this.info.scanning ? 'The archive is still being scanned.  Try again in a moment.' : 'This camera has no images yet.');
			return;
		}
		this.goTo(start);
		setInterval(() => this.pollLatest(), LIVE_POLL_MS);
		setInterval(() => this.updateLiveBadge(), 15000);
	}

	buildDom() {
		const back = el('a', { class: 'iconbtn', href: '/', title: 'All cameras', 'aria-label': 'All cameras' });
		back.append(icon('back'));
		this.nameEl = el('h1', { class: 'cam-name' });
		this.restrictedEl = el('span', { class: 'restricted-badge', title: 'Restricted camera: only visible from allowed networks' });
		this.restrictedEl.append(icon('lock'));
		this.restrictedEl.hidden = true;

		this.dateBtn = el('button', { type: 'button', class: 'date-btn', 'aria-haspopup': 'dialog', 'aria-expanded': 'false', title: 'Choose a date (C)', onclick: () => this.toggleCalendar() });
		this.dateBtn.append(icon('calendar'), this.dateText = el('span', { class: 'date-text' }));
		this.timeText = el('span', { class: 'time-text' });
		this.tempText = el('span', { class: 'temp-text' });
		this.liveBtn = el('button', { type: 'button', class: 'live-btn', title: 'Jump to the newest image (L)', onclick: () => this.goLatest() });
		this.liveBtn.append(icon('live'), this.liveText = el('span'));

		this.calendar = new Calendar({ onPick: day => this.pickDay(day), onYearView: () => this.openYearView() });
		this.yearView = new YearView({ calendar: this.calendar, onPick: day => this.pickDay(day) });
		const when = el('div', { class: 'when' }, this.dateBtn, this.timeText, this.tempText, this.calendar.element);
		this.topbar = el('header', { class: 'topbar' }, back, el('div', { class: 'cam-title' }, this.nameEl, this.restrictedEl), when, this.liveBtn);

		this.stage = el('div', { class: 'stage', tabindex: '-1' });
		this.spinner = el('div', { class: 'spinner', 'aria-hidden': 'true' });
		this.spinner.hidden = true;
		this.message = el('div', { class: 'stage-message', role: 'status' });
		this.message.hidden = true;
		this.zp = new ZoomPan(this.stage, {
			onSwipe: dir => this.stepFrame(dir),
			onTap: () => this.toggleControls(),
			onChange: scale => { this.zoomBtn.disabled = scale <= 1.001; },
		});

		this.timeline = new Timeline({
			onSeek: (i, final) => this.seek(i, final),
			formatLabel: hms => formatTime(dayKey(this.cur ? this.cur.day : '2000-01-01') + hms),
		});

		this.playBtn = iconButton('play', 'Play (Space)', () => this.togglePlay(), 'play');
		this.prevDayBtn = iconButton('prevDay', 'Previous day (Up)', () => this.stepDay(-1));
		this.prevBtn = iconButton('prev', 'Previous image (Left)', () => this.stepFrame(-1));
		this.nextBtn = iconButton('next', 'Next image (Right)', () => this.stepFrame(1));
		this.nextDayBtn = iconButton('nextDay', 'Next day (Down)', () => this.stepDay(1));

		this.speedSel = el('select', { class: 'speed', 'aria-label': 'Playback speed', title: 'Playback speed ([ and ])' });
		for (const s of SPEEDS) this.speedSel.append(el('option', { value: String(s), text: s + ' fps', selected: s === this.fps }));
		this.speedSel.addEventListener('change', () => this.setFps(+this.speedSel.value));
		this.stepSel = el('select', { class: 'speed step', 'aria-label': 'Images to play' });
		for (const [k, v] of Object.entries(STEPS)) this.stepSel.append(el('option', { value: k, text: v, selected: k === this.step }));
		this.stepSel.addEventListener('change', () => this.setStep(this.stepSel.value));
		this.updateStepTitle();

		this.zoomBtn = iconButton('zoomReset', 'Reset zoom (0)', () => this.zp.reset());
		this.zoomBtn.disabled = true;
		this.downloadLink = el('a', { class: 'iconbtn hide-narrow', title: 'Download this image', 'aria-label': 'Download this image', download: '' });
		this.downloadLink.append(icon('download'));
		this.fsBtn = iconButton('fullscreen', 'Full screen (F)', () => this.toggleFullscreen());
		if (!document.fullscreenEnabled) this.fsBtn.hidden = true;
		const helpBtn = iconButton('help', 'Keyboard shortcuts (?)', () => this.showHelp(), 'hide-narrow');
		this.exportBtn = iconButton('film', 'Export video (E)', () => this.toggleExport(), 'export-btn');
		this.exportBtn.hidden = true;

		const transport = el('div', { class: 'transport' }, this.prevDayBtn, this.prevBtn, this.playBtn, this.nextBtn, this.nextDayBtn);
		const left = el('div', { class: 'ctl-left' }, this.speedSel, this.stepSel);
		const right = el('div', { class: 'ctl-right' }, this.zoomBtn, this.downloadLink, this.exportBtn, this.fsBtn, helpBtn);
		this.controls = el('footer', { class: 'controls' }, this.timeline.element, el('div', { class: 'ctl-row' }, left, transport, right));

		this.viewer = el('div', { class: 'viewer' }, this.stage, this.spinner, this.message, this.topbar, this.controls);
		this.root.append(this.viewer);

		document.addEventListener('keydown', e => this.onKey(e));
		document.addEventListener('fullscreenchange', () => {
			const fs = !!document.fullscreenElement;
			this.fsBtn.replaceChildren(icon(fs ? 'exitFullscreen' : 'fullscreen'));
			this.fsBtn.title = fs ? 'Exit full screen (F)' : 'Full screen (F)';
			this.fsBtn.setAttribute('aria-label', this.fsBtn.title);
		});
		// Auto-hide controls while playing; any pointer movement shows them again.
		this.viewer.addEventListener('pointermove', e => { if (e.pointerType === 'mouse') this.poke(); });
		this.controls.addEventListener('pointerenter', () => { this.overControls = true; this.poke(); });
		this.controls.addEventListener('pointerleave', () => { this.overControls = false; });
		document.addEventListener('visibilitychange', () => { if (!document.hidden) this.pollLatest(); });
	}

	fatal(msg) {
		this.message.textContent = msg;
		this.message.hidden = false;
		this.controls.hidden = true;
		this.dateBtn.disabled = true;
		this.liveBtn.hidden = true;
	}

	// ---------------------------------------------------------------- data

	/** Loads a day's frame list (cached).  warm: ask the server to read the day ahead into its cache (from "HHmmss" or "1" = start). */
	loadDay(day, { fresh = false, warm = null } = {}) {
		if (!fresh && !warm && this.days.has(day)) return Promise.resolve(this.days.get(day));
		if (!fresh && !warm && this.dayRequests.has(day)) return this.dayRequests.get(day);
		const url = '/api/cameras/' + this.cameraId + '/day/' + day + (warm ? '?warm=' + warm : '');
		const p = getJSON(url).then(d => {
			this.days.set(day, d);
			if (this.dayRequests.get(day) === p) this.dayRequests.delete(day);
			return d;
		}, err => {
			if (this.dayRequests.get(day) === p) this.dayRequests.delete(day);
			throw err;
		});
		if (!fresh) this.dayRequests.set(day, p);
		return p;
	}

	/** Position of the frame nearest to a time of day on a day (or the nearest day with frames after it). */
	async positionNear(day, hms) {
		try {
			let d = await this.loadDay(day);
			if (!d.frames.length) {
				const alt = d.next || d.prev;
				if (!alt) return null;
				d = await this.loadDay(alt);
				if (!d.frames.length) return null;
			}
			return { day: d.day, i: nearest(d.frames, secondsOf(hms)) };
		}
		catch (e) {
			toast('Could not load ' + day + ': ' + e.message, true);
			return null;
		}
	}

	tsOf(pos) { return dayKey(pos.day) + this.days.get(pos.day).frames[pos.i]; }

	/** The position delta frames away, crossing into neighboring days as needed.  Null at either end of the archive. */
	async neighbor(pos, delta, warm) {
		let d = this.days.get(pos.day);
		const i = pos.i + delta;
		if (i >= 0 && i < d.frames.length) return { day: pos.day, i };
		for (let hops = 0; hops < 31; hops++) {
			const nd = delta > 0 ? d.next : d.prev;
			if (!nd) return null;
			d = await this.loadDay(nd, warm && delta > 0 && !this.warmedDays.has(nd) ? { warm: '1' } : {});
			if (warm) this.warmedDays.add(nd);
			if (d.frames.length) return { day: nd, i: delta > 0 ? 0 : d.frames.length - 1 };
		}
		return null;
	}

	/**
	 * The position playback shows after pos (every image, or one per hour or day; see STEPS), using only day lists already
	 * loaded.  Returns { pos }, { needDay } (load that day's list and ask again), or {} at the end of the archive.
	 */
	nextLoaded(pos) {
		let d = this.days.get(pos.day);
		if (this.step === 'all' && pos.i + 1 < d.frames.length) return { pos: { day: pos.day, i: pos.i + 1 } };
		if (this.step === 'hour') {
			const j = nextHourStart(d.frames, pos.i);
			if (j >= 0) return { pos: { day: pos.day, i: pickInHour(d.frames, j, this.anchor % 3600) } };
		}
		for (let hops = 0; hops < 1000; hops++) {
			const day = d.next;
			if (!day) return {};
			d = this.days.get(day);
			if (!d) return { needDay: day };
			if (d.frames.length) {
				const i = this.step === 'day' ? nearest(d.frames, this.anchor) : this.step === 'hour' ? pickInHour(d.frames, 0, this.anchor % 3600) : 0;
				return { pos: { day, i } };
			}
		}
		return {};
	}

	/** The next position for playback (see nextLoaded), loading day lists as needed.  Null at the end of the archive. */
	async advance(pos) {
		for (;;) {
			const r = this.nextLoaded(pos);
			if (!r.needDay) return r.pos || null;
			const warm = this.step === 'all' && !this.warmedDays.has(r.needDay);
			if (warm) this.warmedDays.add(r.needDay);
			await this.loadDay(r.needDay, warm ? { warm: '1' } : {});
		}
	}

	/** Upcoming playback timestamps using only day lists already loaded; also reports the next day to fetch, if any. */
	peekAhead(pos, n) {
		const out = [];
		let needDay = null;
		while (out.length < n) {
			const r = this.nextLoaded(pos);
			if (!r.pos) { needDay = r.needDay || null; break; }
			pos = r.pos;
			out.push(this.tsOf(pos));
		}
		return { list: out, needDay };
	}

	// ---------------------------------------------------------------- display

	/** Navigates to a position (stops playback unless asked not to). */
	async goTo(pos, { keepPlaying = false, scrub = false } = {}) {
		if (!keepPlaying) this.pause();
		// While scrubbing, keep few loads in flight so the newest position starts soon; the prune below leaves at most
		// one request waiting, and each new position replaces it.
		this.loader.setConcurrency(scrub ? SCRUB_CONCURRENCY : FULL_CONCURRENCY);
		const token = ++this.showToken;
		const seq = ++this.navSeq;
		this.cur = pos;
		this.updateUi();
		const ts = this.tsOf(pos);
		// Requests that are queued but not started are obsolete now (e.g. earlier positions while dragging the timeline).
		// Loads already in progress keep going: if one finishes before this one, it is shown in the meantime, so fast
		// scrubbing shows a stream of frames instead of nothing until the pointer slows down.
		this.loader.prune(new Set([ts]));
		const img = await this.withSpinner(this.loader.load(ts, true), token);
		if (seq < this.displayedSeq) return; // a newer frame is already on screen
		if (img) this.display(img, ts, seq);
		if (token !== this.showToken) return; // superseded: shown above as an intermediate frame, if it was newer
		if (!img) toast('The image for ' + formatTime(ts) + ' could not be loaded.', true);
		this.preloadAround(pos);
	}

	/** Puts a decoded image on screen. */
	display(img, ts, seq) {
		this.displayedSeq = seq;
		if (this.shownImg !== img) {
			img.alt = this.info.name + ', ' + formatDate(ts) + ' ' + formatTime(ts);
			if (this.shownImg && this.shownImg.parentNode === this.stage) this.stage.replaceChild(img, this.shownImg);
			else this.stage.append(img);
			this.shownImg = img;
			this.zp.attach(img);
		}
		this.shownTs = ts;
		this.loader.pinned = ts;
	}

	async withSpinner(promise, token) {
		const t = setTimeout(() => { if (token === this.showToken) this.spinner.hidden = false; }, 250);
		try { return await promise; }
		finally {
			clearTimeout(t);
			if (token === this.showToken) this.spinner.hidden = true;
		}
	}

	updateUi() {
		const pos = this.cur;
		const d = this.days.get(pos.day);
		if (this.timelineDay !== pos.day || this.timelineCount !== d.frames.length) {
			this.timeline.setFrames(d.frames);
			this.timelineDay = pos.day;
			this.timelineCount = d.frames.length;
		}
		this.timeline.setIndex(pos.i);
		const ts = this.tsOf(pos);
		this.dateText.textContent = formatDate(ts);
		this.dateBtn.setAttribute('aria-label', 'Date: ' + formatDate(ts) + '. Choose a date');
		this.timeText.textContent = formatTime(ts);
		const temp = d.temps ? formatTemp(d.temps[pos.i]) : null;
		this.tempText.textContent = temp || '';
		this.tempText.hidden = !temp;
		this.prevBtn.disabled = pos.i === 0 && !d.prev;
		this.nextBtn.disabled = pos.i === d.frames.length - 1 && !d.next;
		this.prevDayBtn.disabled = !d.prev;
		this.nextDayBtn.disabled = !d.next;
		this.downloadLink.href = imageUrl(this.cameraId, ts);
		this.downloadLink.setAttribute('download', this.cameraId + '-' + ts + '.jpg');
		document.title = this.info.name + ' · ' + formatDateShort(ts) + ' ' + formatTimeShort(ts) + (this.siteTitle ? ' · ' + this.siteTitle : '');
		this.updateLiveBadge();
		this.scheduleUrlUpdate();
	}

	isAtLatest() {
		if (!this.cur || !this.info.latest) return false;
		return this.tsOf(this.cur) >= this.info.latest;
	}

	updateLiveBadge() {
		if (!this.info) return;
		const atLatest = this.isAtLatest();
		this.liveBtn.classList.toggle('is-live', atLatest && !this.info.stale);
		this.liveBtn.classList.toggle('is-stale', atLatest && !!this.info.stale);
		if (atLatest && this.info.stale) {
			this.liveText.textContent = this.info.staleMessage || 'Offline';
			this.liveBtn.title = 'Newest image: ' + (this.info.latestTime ? relativeAge(Date.now() + this.clockSkew - this.info.latestTime) : 'unknown');
		}
		else {
			this.liveText.textContent = atLatest ? 'Live' : 'Latest';
			this.liveBtn.title = atLatest ? 'Showing the newest image; new images appear automatically' : 'Jump to the newest image (L)';
		}
	}

	scheduleUrlUpdate() {
		// Debounced while browsing; throttled (not reset by every frame) while playing.
		if (this.playing && this.urlTimer) return;
		clearTimeout(this.urlTimer);
		this.urlTimer = setTimeout(() => {
			this.urlTimer = null;
			const url = this.isAtLatest() ? '/' + this.cameraId : '/' + this.cameraId + '?t=' + this.tsOf(this.cur);
			if (location.pathname + location.search !== url) history.replaceState(null, '', url);
		}, this.playing ? 1500 : 300);
	}

	/** Preloads a few frames on each side of a paused position (ahead: the frames that playing would show next). */
	preloadAround(pos) {
		if (!this.playing) this.anchor = secondsOf(this.days.get(pos.day).frames[pos.i]); // where playing from here would aim
		const keep = new Set([this.tsOf(pos)]);
		const { list } = this.peekAhead(pos, 4);
		for (const ts of list) { keep.add(ts); this.loader.load(ts, false); }
		const d = this.days.get(pos.day);
		for (let k = 1; k <= 2 && pos.i - k >= 0; k++) {
			const ts = dayKey(pos.day) + d.frames[pos.i - k];
			keep.add(ts);
			this.loader.load(ts, false);
		}
		this.loader.prune(keep);
	}

	/** Keeps the playback buffer full, fetching the next day's list early so day boundaries don't stall. */
	preloadAhead(pos) {
		const n = clamp(Math.round(this.fps * 3), 6, Math.floor(this.loader.max * 0.75));
		const { list, needDay } = this.peekAhead(pos, n);
		const keep = new Set(list);
		keep.add(this.tsOf(pos));
		this.loader.prune(keep);
		for (const ts of list) this.loader.load(ts, false);
		if (needDay && !this.dayRequests.has(needDay)) {
			// Reading a whole day ahead on the server only helps when every image of it is shown.
			const warm = this.step === 'all' && !this.warmedDays.has(needDay) ? '1' : null;
			if (warm) this.warmedDays.add(needDay);
			// Hourly and daily playback may need many day lists for a few seconds of playback: when this one arrives, look
			// further ahead (and fetch the next list) without waiting for the next frame.
			const token = this.playToken;
			this.loadDay(needDay, warm ? { warm } : {}).then(() => {
				if (this.playing && token === this.playToken && this.cur) this.preloadAhead(this.cur);
			}, () => { });
		}
	}

	// ---------------------------------------------------------------- playback

	togglePlay() { if (this.playing) this.pause(); else this.play(); }

	async play() {
		if (this.playing || !this.cur) return;
		if (this.isAtLatest()) {
			toast('Already at the newest image.  Pick an earlier time to play from.');
			return;
		}
		this.playing = true;
		const token = ++this.playToken;
		this.loader.setConcurrency(FULL_CONCURRENCY);
		this.viewer.classList.add('playing');
		this.playBtn.replaceChildren(icon('pause'));
		this.playBtn.title = 'Pause (Space)';
		this.playBtn.setAttribute('aria-label', 'Pause');
		this.poke();
		this.anchor = secondsOf(this.days.get(this.cur.day).frames[this.cur.i]);
		this.updateStepTitle();
		// Ask the server to start reading this day from the current frame onward.
		if (this.step === 'all' && !this.warmedDays.has(this.cur.day)) {
			this.warmedDays.add(this.cur.day);
			this.loadDay(this.cur.day, { warm: this.days.get(this.cur.day).frames[this.cur.i] }).catch(() => { });
		}
		this.preloadAhead(this.cur);
		// Frames are due on a fixed schedule (each one period after the previous due time), so delays in timers or
		// rendering don't add up.  If loading falls behind by more than a frame, the schedule restarts instead of
		// rushing through the backlog.  Frames are put on screen in an animation frame, in step with the display.
		// The period is read while waiting, so a speed change applies at once: time already waited counts toward the
		// new period, and if that is already longer, the next frame is shown immediately.
		let base = -Infinity; // the time the frame on screen was due
		let playedStep = null; // the step (see STEPS) that the last frame shown by this playback was chosen with
		const dueTime = () => token === this.playToken ? base + 1000 / this.fps : -Infinity;
		while (this.playing && token === this.playToken) {
			const step = this.step; // may change while the frame loads
			let next;
			try {
				next = await this.advance(this.cur);
			}
			catch (e) {
				toast('Playback stopped: ' + e.message, true);
				break;
			}
			if (token !== this.playToken) return;
			if (!next) {
				// End of the archive: check for anything newer, otherwise stop here and follow live.
				await this.pollLatest(true);
				if (token !== this.playToken) return;
				next = await this.advance(this.cur).catch(() => null);
				if (!next) {
					// Hourly and daily may have nothing to show although later images exist: explain why nothing played.
					if (this.step !== 'all' && this.step !== playedStep && !this.isAtLatest())
						toast('No later ' + this.step + 's to play in ' + STEPS[this.step] + ' mode.  Switch to ' + STEPS.all + ' to play the rest of this ' + this.step + '.');
					break;
				}
			}
			const ts = this.tsOf(next);
			const showToken = ++this.showToken;
			const img = await this.withSpinner(this.loader.load(ts, true), showToken);
			if (token !== this.playToken) return;
			if (performance.now() - dueTime() > 1000 / this.fps) base = performance.now() - 1000 / this.fps;
			await untilDue(dueTime, this.paceWake);
			if (token !== this.playToken || showToken !== this.showToken) return;
			base = dueTime();
			this.cur = next;
			playedStep = step;
			this.updateUi();
			if (img) this.display(img, ts, ++this.navSeq);
			this.preloadAhead(next);
		}
		if (token === this.playToken) this.pause();
	}

	pause() {
		if (!this.playing) return;
		this.playing = false;
		this.playToken++;
		this.paceWake.fn?.();
		this.viewer.classList.remove('playing', 'controls-hidden');
		this.playBtn.replaceChildren(icon('play'));
		this.playBtn.title = 'Play (Space)';
		this.playBtn.setAttribute('aria-label', 'Play');
		this.warmedDays.clear();
		this.updateStepTitle();
		if (this.cur) {
			this.scheduleUrlUpdate();
			this.preloadAround(this.cur);
		}
	}

	setFps(f) {
		this.fps = f;
		this.speedSel.value = String(f);
		localStorage.setItem('tl.fps', String(f));
		this.paceWake.fn?.(); // playback waiting for its next frame re-checks against the new period
	}

	/** Chooses which images playback shows (a key of STEPS).  While playing, hourly and daily aim for the frame on screen. */
	setStep(step, announce) {
		this.step = step;
		this.stepSel.value = step;
		localStorage.setItem('tl.step', step);
		if (this.playing && this.cur) {
			this.anchor = secondsOf(this.days.get(this.cur.day).frames[this.cur.i]);
			this.warmedDays.clear();
			this.preloadAhead(this.cur);
		}
		else if (this.cur) this.preloadAround(this.cur);
		this.updateStepTitle();
		if (announce) toast(this.stepSel.title);
	}

	cycleStep() {
		const keys = Object.keys(STEPS);
		this.setStep(keys[(keys.indexOf(this.step) + 1) % keys.length], true);
	}

	updateStepTitle() {
		const hms = hmsOf(this.anchor);
		this.stepSel.title = this.step === 'day' ? 'Daily: one image per day' + (this.playing ? ', the nearest to ' + formatTimeShort('20000101' + hms) : ', the nearest to the time playback starts from') + ' (S)'
			: this.step === 'hour' ? 'Hourly: one image per hour' + (this.playing ? ', the nearest to ' + hms.substring(2, 4) + ':' + hms.substring(4) + ' past the hour' : ', the nearest to the minutes past the hour playback starts from') + ' (S)'
				: 'All images (S)';
	}

	changeSpeed(dir) {
		const i = SPEEDS.indexOf(this.fps);
		const ni = clamp((i < 0 ? 4 : i) + dir, 0, SPEEDS.length - 1);
		this.setFps(SPEEDS[ni]);
		toast(SPEEDS[ni] + ' frames per second');
	}

	// ---------------------------------------------------------------- navigation

	async stepFrame(delta) {
		if (!this.cur) return;
		try {
			const p = await this.neighbor(this.cur, delta, false);
			if (p) this.goTo(p);
		}
		catch (e) { toast(e.message, true); }
	}

	async stepDay(dir) {
		if (!this.cur) return;
		const d = this.days.get(this.cur.day);
		const target = dir < 0 ? d.prev : d.next;
		if (!target) return;
		const hms = d.frames[this.cur.i];
		const p = await this.positionNear(target, hms);
		if (p) this.goTo(p);
	}

	async pickDay(day) {
		const hms = this.cur ? this.days.get(this.cur.day).frames[this.cur.i] : '120000';
		const p = await this.positionNear(day, hms);
		if (p) this.goTo(p);
	}

	seek(i, final) {
		if (!this.cur) return;
		if (i === this.cur.i && !final) return;
		this.goTo({ day: this.cur.day, i }, { scrub: !final });
	}

	async goLatest() {
		await this.pollLatest(true);
		if (!this.info.latest) return;
		const p = await this.positionNear(dayOf(this.info.latest), this.info.latest.substring(8));
		if (p) this.goTo(p);
	}

	goEdge(end) {
		if (!this.cur) return;
		const d = this.days.get(this.cur.day);
		this.goTo({ day: this.cur.day, i: end ? d.frames.length - 1 : 0 });
	}

	/** Checks for newer images.  When showing the newest image (and not playing), moves to the new one. */
	async pollLatest(force) {
		if (!this.info || (!force && document.hidden)) return;
		const wasAtLatest = this.isAtLatest() && !this.playing;
		let info;
		try {
			info = await getJSON('/api/cameras/' + this.cameraId);
		}
		catch { return; }
		const changed = info.latest !== this.info.latest;
		this.info = info;
		this.clockSkew = info.serverTime - Date.now();
		if (changed && info.latest) {
			const day = dayOf(info.latest);
			this.calendar.addDay(day);
			try {
				await this.loadDay(day, { fresh: true });
				// The previous last day may now have a "next" day.
				if (this.cur && this.cur.day !== day && this.days.has(this.cur.day) && !this.days.get(this.cur.day).next)
					await this.loadDay(this.cur.day, { fresh: true });
			}
			catch { return; }
			if (this.cur) {
				// Day lists were replaced; re-find the current frame by its time.
				const d = this.days.get(this.cur.day);
				const hms = this.shownTs && dayOf(this.shownTs) === this.cur.day ? this.shownTs.substring(8) : d.frames[Math.min(this.cur.i, d.frames.length - 1)];
				const i = d.frames.indexOf(hms);
				if (i >= 0) this.cur = { day: this.cur.day, i };
			}
			if (wasAtLatest) {
				const p = await this.positionNear(day, info.latest.substring(8));
				if (p) { this.goTo(p); return; }
			}
			if (this.cur) this.updateUi();
		}
		this.updateLiveBadge();
	}

	// ---------------------------------------------------------------- video export

	/** Shows the export button (export is only offered to the networks the admin allowed), marking unfinished exports. */
	async enableExport() {
		this.exportBtn.hidden = false;
		try {
			const ex = await import('./export.js');
			const n = await ex.unfinishedCount();
			this.exportBtn.classList.toggle('has-unfinished', n > 0);
			if (n > 0) {
				this.exportBtn.title = 'Export video (E): ' + n + (n === 1 ? ' unfinished export' : ' unfinished exports');
				this.exportBtn.setAttribute('aria-label', this.exportBtn.title);
			}
		}
		catch { /* the panel reports problems when opened */ }
	}

	async toggleExport() {
		if (this.exportBtn.hidden) return;
		if (!this.exportPanel) {
			let ex;
			try { ex = await import('./export.js'); }
			catch (e) { toast('Video export could not be loaded: ' + e.message, true); return; }
			this.exportPanel ??= new ex.ExportPanel({
				cameraId: this.cameraId,
				info: this.info,
				element: this.viewer,
				currentTs: () => this.cur ? this.tsOf(this.cur) : null,
				sourceSize: () => this.shownImg && this.shownImg.naturalWidth ? { w: this.shownImg.naturalWidth, h: this.shownImg.naturalHeight } : null,
				onExportClosed: () => this.exportBtn.focus(),
			});
		}
		this.pause();
		this.exportPanel.toggle();
	}

	// ---------------------------------------------------------------- chrome

	toggleCalendar() {
		if (!this.cur) return;
		this.pause();
		this.calendar.toggle(this.dateBtn, this.cur.day);
	}

	openYearView() {
		if (!this.cur) return;
		this.pause();
		this.calendar.close();
		if (!this.yearView.element.isConnected) this.viewer.append(this.yearView.element);
		this.yearView.open(this.cur.day, this.dateBtn);
	}

	toggleFullscreen() {
		if (document.fullscreenElement) document.exitFullscreen();
		else this.viewer.requestFullscreen().catch(() => { });
	}

	/** Shows the controls and restarts the auto-hide timer. */
	poke() {
		this.viewer.classList.remove('controls-hidden');
		clearTimeout(this.idleTimer);
		if (this.playing)
			this.idleTimer = setTimeout(() => {
				if (this.playing && !this.overControls && !this.calendar.isOpen) this.viewer.classList.add('controls-hidden');
			}, 2500);
	}

	toggleControls() {
		if (this.viewer.classList.contains('controls-hidden')) this.poke();
		else if (this.playing) this.viewer.classList.add('controls-hidden');
	}

	showHelp() {
		if (!this.helpDialog) {
			const rows = [
				['Space', 'Play / pause'],
				['← →', 'Previous / next image (Shift: 10 images)'],
				['↑ ↓', 'Previous / next day, same time'],
				['Home / End', 'First / last image of the day'],
				['L', 'Newest image'],
				['[ ]', 'Slower / faster'],
				['S', 'Play all images / hourly / daily'],
				['C', 'Calendar'],
				['Y', 'Whole-year calendar'],
				['+ − 0', 'Zoom in / out / reset'],
				['F', 'Full screen'],
				['E', 'Export video (where allowed)'],
				['Wheel, drag, pinch', 'Zoom and pan the image'],
				['Double-click / double-tap', 'Zoom in / reset'],
				['Swipe', 'Previous / next image (when not zoomed)'],
			];
			const table = el('table', { class: 'keys' });
			for (const [k, v] of rows) table.append(el('tr', null, el('th', { scope: 'row', text: k }), el('td', { text: v })));
			const close = iconButton('close', 'Close', () => this.helpDialog.close(), 'dialog-close');
			this.helpDialog = el('dialog', { class: 'help', 'aria-label': 'Keyboard shortcuts' }, el('h2', { text: 'Shortcuts' }), close, table);
			this.helpDialog.addEventListener('click', e => { if (e.target === this.helpDialog) this.helpDialog.close(); });
			this.viewer.append(this.helpDialog);
		}
		this.pause();
		this.helpDialog.showModal();
	}

	onKey(e) {
		if (e.ctrlKey || e.metaKey || e.altKey) return;
		const t = e.target;
		if (t && (t.tagName === 'INPUT' || t.tagName === 'SELECT' || t.tagName === 'TEXTAREA')) return;
		if (this.calendar.isOpen || this.yearView.isOpen || (this.helpDialog && this.helpDialog.open)) return;
		const onButton = t && (t.tagName === 'BUTTON' || t.tagName === 'A');
		this.poke();
		let handled = true;
		switch (e.key) {
			case ' ':
			case 'k':
				if (onButton && e.key === ' ') { handled = false; break; }
				this.togglePlay();
				break;
			case 'ArrowLeft': this.stepFrame(e.shiftKey ? -10 : -1); break;
			case 'ArrowRight': this.stepFrame(e.shiftKey ? 10 : 1); break;
			case 'ArrowUp': case 'PageUp': this.stepDay(-1); break;
			case 'ArrowDown': case 'PageDown': this.stepDay(1); break;
			case 'Home': this.goEdge(false); break;
			case 'End': this.goEdge(true); break;
			case 'l': case 'L': this.goLatest(); break;
			case '[': this.changeSpeed(-1); break;
			case ']': this.changeSpeed(1); break;
			case 's': case 'S': this.cycleStep(); break;
			case 'c': case 'C': case 'd': this.toggleCalendar(); break;
			case 'y': case 'Y': this.openYearView(); break;
			case 'f': case 'F': this.toggleFullscreen(); break;
			case 'e': case 'E': this.toggleExport(); break;
			case '+': case '=': this.zp.zoomCenter(1.5); break;
			case '-': case '_': this.zp.zoomCenter(1 / 1.5); break;
			case '0': this.zp.reset(); break;
			case '?': this.showHelp(); break;
			default: handled = false;
		}
		if (handled) e.preventDefault();
	}
}

/**
 * Resolves in the first animation frame at or after the time getDue() returns (a performance.now() time; within half a
 * typical refresh interval, so a frame that is due just after a refresh doesn't wait a whole extra refresh).  getDue is
 * read again on every check, and calling wake.fn() checks immediately, so the due time may change while waiting.  Falls
 * back to a timer when animation frames are throttled or don't run (hidden or background pages).
 */
function untilDue(getDue, wake) {
	return new Promise(resolve => {
		let done = false, timer = 0;
		const check = () => {
			if (done) return true;
			if (performance.now() < getDue() - 7) return false;
			done = true;
			clearTimeout(timer);
			if (wake.fn === recheck) wake.fn = null;
			resolve();
			return true;
		};
		const arm = () => { // fallback timer, in case animation frames are throttled
			clearTimeout(timer);
			timer = setTimeout(() => { if (!check()) arm(); }, Math.max(0, getDue() - performance.now()) + 34);
		};
		const recheck = () => { if (!check()) arm(); };
		const tick = () => { if (!check()) requestAnimationFrame(tick); };
		wake.fn = recheck;
		arm();
		requestAnimationFrame(tick);
	});
}

/** "HHmmss" for a number of seconds since midnight. */
function hmsOf(sec) {
	const p = n => String(n).padStart(2, '0');
	return p(Math.floor(sec / 3600)) + p(Math.floor(sec / 60) % 60) + p(sec % 60);
}

/** Index of the first frame after frames[i] that is in a later clock hour, or -1. */
function nextHourStart(frames, i) {
	const h = frames[i].substring(0, 2);
	let j = i + 1;
	while (j < frames.length && frames[j].substring(0, 2) === h) j++;
	return j < frames.length ? j : -1;
}

/** Of the frames in the clock hour starting at index j, the index of the one nearest to offset seconds past the hour. */
function pickInHour(frames, j, offset) {
	const h = frames[j].substring(0, 2);
	const target = (+h) * 3600 + offset;
	let best = j, bestDiff = Infinity;
	for (let k = j; k < frames.length && frames[k].substring(0, 2) === h; k++) {
		const diff = Math.abs(secondsOf(frames[k]) - target);
		if (diff < bestDiff) { best = k; bestDiff = diff; }
	}
	return best;
}

/** Index of the frame ("HHmmss") nearest to a number of seconds since midnight. */
function nearest(frames, sec) {
	let best = 0, bestDiff = Infinity;
	for (let i = 0; i < frames.length; i++) {
		const diff = Math.abs(secondsOf(frames[i]) - sec);
		if (diff < bestDiff) { best = i; bestDiff = diff; }
	}
	return best;
}
