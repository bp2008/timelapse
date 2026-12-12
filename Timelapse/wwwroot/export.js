// Video export: the browser downloads the chosen images, encodes them with WebCodecs (H.264 or H.265) and writes an MP4
// file.  The server only lists the frames and serves the same images as the viewer; it does no video work at all.
//
// Encoded video is saved in IndexedDB as it is made (see exportstore.js), in segments that each start with a key frame,
// so an export can be paused, or interrupted by closing the page, and resumed later from the last saved segment.  Only one
// export runs at a time in a page, and a Web Lock keeps two pages from running the same export.
import { el, iconButton, getJSON, imageUrl, toast, clamp, formatDateTime, sleep } from './util.js';
import * as store from './exportstore.js';
import { buildMp4 } from './mp4.js';

const STEP_NAMES = { all: 'Every image', hour: 'One per hour', day: 'One per day' };
const KEY_FRAME_SECONDS = 2;          // a key frame (and a saved segment) every this many seconds of video
const DECODED_BUDGET = 400 * 1024 * 1024; // approximate memory for decoded images waiting to be encoded
const MAX_ENCODE_QUEUE = 6;
const BITS_PER_PIXEL = { avc: 0.1, hevc: 0.06 }; // default bit rate per pixel and frame (timelapses change a lot each frame)

// ------------------------------------------------------------------ helpers

const pad = n => String(n).padStart(2, '0');
const nf = new Intl.NumberFormat();

/** "yyyyMMddHHmmss" to a datetime-local input value. */
function tsToInput(ts) {
	return ts.substr(0, 4) + '-' + ts.substr(4, 2) + '-' + ts.substr(6, 2) + 'T' + ts.substr(8, 2) + ':' + ts.substr(10, 2) + ':' + ts.substr(12, 2);
}

/** A datetime-local input value to "yyyyMMddHHmmss", or null. */
function inputToTs(v) {
	const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2}))?/.exec(v || '');
	return m ? m[1] + m[2] + m[3] + m[4] + m[5] + (m[6] || '00') : null;
}

/** A time input value ("HH:mm" or "HH:mm:ss") to "HHmmss", or null. */
function timeToHms(v) {
	const m = /^(\d{2}):(\d{2})(?::(\d{2}))?/.exec(v || '');
	return m ? m[1] + m[2] + (m[3] || '00') : null;
}

export function formatBytes(n) {
	if (!Number.isFinite(n)) return '?';
	const units = ['bytes', 'KB', 'MB', 'GB', 'TB'];
	let i = 0;
	while (n >= 1000 && i < units.length - 1) { n /= 1000; i++; }
	return (i === 0 ? n : n < 10 ? n.toFixed(1) : Math.round(n)) + ' ' + units[i];
}

export function formatDuration(sec) {
	if (sec < 10) return (Math.round(Math.max(0, sec) * 10) / 10) + ' s';
	sec = Math.round(sec);
	const h = Math.floor(sec / 3600), m = Math.floor(sec / 60) % 60, s = sec % 60;
	return h ? h + ':' + pad(m) + ':' + pad(s) : m + ':' + pad(s);
}

/** Why video export can't work in this browser, or null if it can. */
export function unsupportedReason() {
	if (!window.isSecureContext) return 'Video export needs a secure connection: open this page with https://.';
	if (!('VideoEncoder' in window) || !('VideoFrame' in window)) return 'This browser cannot encode video (it has no WebCodecs).  Try a current version of Chrome, Edge, Firefox or Safari.';
	if (!('indexedDB' in window)) return 'This browser cannot store exports (IndexedDB is not available, e.g. in private browsing).';
	return null;
}

// H.264 levels: [level_idc, max macroblocks per frame, max macroblocks per second]
const AVC_LEVELS = [[30, 1620, 40500], [31, 3600, 108000], [32, 5120, 216000], [40, 8192, 245760], [42, 8704, 522240], [50, 22080, 589824],
	[51, 36864, 983040], [52, 36864, 2073600], [60, 139264, 4177920], [61, 139264, 8355840], [62, 139264, 16711680]];
// H.265 levels: [general_level_idc, max luma samples per picture, max luma samples per second]
const HEVC_LEVELS = [[93, 983040, 33177600], [120, 2228224, 66846720], [123, 2228224, 133693440], [150, 8912896, 267386880], [153, 8912896, 534773760],
	[156, 8912896, 1069547520], [180, 35651584, 1069547520], [183, 35651584, 2139095040], [186, 35651584, 4278190080]];

/** Codec strings to try, best first, for a size and frame rate. */
function codecStrings(codec, w, h, fps) {
	if (codec === 'hevc') {
		const ps = w * h;
		const lv = (HEVC_LEVELS.find(l => ps <= l[1] && ps * fps <= l[2]) || HEVC_LEVELS[HEVC_LEVELS.length - 1])[0];
		return ['hvc1.1.6.L' + lv + '.B0'];
	}
	const mbs = Math.ceil(w / 16) * Math.ceil(h / 16);
	const lv = (AVC_LEVELS.find(l => mbs <= l[1] && mbs * fps <= l[2]) || AVC_LEVELS[AVC_LEVELS.length - 1])[0].toString(16).padStart(2, '0');
	return ['avc1.6400' + lv, 'avc1.4d00' + lv, 'avc1.42e0' + lv]; // High, Main, Constrained Baseline
}

/** Finds an encoder configuration the browser supports, or null. */
export async function findConfig(codec, width, height, fps, bitrate) {
	for (const c of codecStrings(codec, width, height, fps)) {
		const config = {
			codec: c, width, height, bitrate, framerate: fps, bitrateMode: 'variable', latencyMode: 'quality',
			[codec]: { format: codec },
		};
		try {
			const r = await VideoEncoder.isConfigSupported(config);
			if (r.supported) return config;
		}
		catch { /* invalid for this browser: try the next */ }
	}
	return null;
}

function newId() {
	return Date.now().toString(36) + '-' + Math.random().toString(36).substring(2, 8);
}

const lockName = id => 'timelapse-export:' + id;

/** Ids of exports running in some page (this one or another), if the browser can tell. */
async function runningElsewhere() {
	try {
		const q = await navigator.locks.query();
		return new Set((q.held || []).map(l => l.name).filter(n => n.startsWith('timelapse-export:')).map(n => n.substring(17)));
	}
	catch { return new Set(); }
}

// ------------------------------------------------------------------ runner

/** The export running in this page, if any; panels listen for its progress. */
const manager = {
	runner: null,
	listeners: new Set(),
	notify(kind) { for (const f of this.listeners) f(kind); },
};

/**
 * Encodes one job from its first unsaved frame to the end (or until paused).
 */
class Runner {
	constructor(job, frames) {
		this.job = job;
		this.frames = frames;
		this.stopRequested = false;
		this.failure = null;
		this.pending = [];         // encoded samples of the segment being made
		this.pendingDesc = 0;
		this.curDesc = 0;
		this.commits = Promise.resolve();
		this.encoded = job.done;   // frames that came out of the encoder (saved or not)
		this.rateSamples = [];     // [time, encoded] for the encoding rate
		this.rate = 0;
		this.started = 0;
	}

	get progress() {
		const total = this.job.total;
		const remaining = total - this.encoded;
		return {
			done: this.encoded, total, rate: this.rate, missing: this.job.missing,
			eta: this.rate > 0 ? remaining / this.rate : null,
		};
	}

	/** Runs the job; resolves when it is finished, paused or failed. */
	async run() {
		const job = this.job;
		const got = await navigator.locks.request(lockName(job.id), { ifAvailable: true }, async lock => {
			if (!lock) return false;
			await this.encodeAll();
			return true;
		});
		if (!got) throw new Error('This export is running in another tab or window.');
	}

	async encodeAll() {
		const job = this.job;
		job.status = 'running';
		job.error = null;
		await store.putJob(job);
		// Anything saved beyond the job's record (impossible, as both are saved together, but cheap to make sure of).
		await store.deleteSegmentsFrom(job.id, job.segments);
		manager.notify('state');

		const W = job.width, H = job.height, fps = job.fps;
		const encoder = new VideoEncoder({
			output: (chunk, meta) => { try { this.onChunk(chunk, meta); } catch (e) { this.fail(e); } },
			error: e => this.fail(e),
		});
		encoder.configure(job.config);
		const canvas = new OffscreenCanvas(W, H);
		const ctx = canvas.getContext('2d', { alpha: false });
		ctx.imageSmoothingQuality = 'high';
		const abort = new AbortController();
		const total = this.frames.length;
		const startAt = job.done;
		const gop = Math.max(1, Math.round(fps * KEY_FRAME_SECONDS));
		const ahead = clamp(Math.floor(DECODED_BUDGET / Math.max(1, (job.srcWidth || W) * (job.srcHeight || H) * 4)), 3, 12);
		const loads = new Map();
		let warmedDay = null;
		const startLoad = i => {
			if (i >= total || loads.has(i)) return;
			const ts = this.frames[i];
			// Every image of a day will be read: ask the server to read the day ahead in large sequential chunks.
			if (job.step === 'all' && ts.substring(0, 8) !== warmedDay) {
				warmedDay = ts.substring(0, 8);
				const day = ts.substr(0, 4) + '-' + ts.substr(4, 2) + '-' + ts.substr(6, 2);
				getJSON('/api/cameras/' + encodeURIComponent(job.camera) + '/day/' + day + '?warm=' + ts.substring(8)).catch(() => { });
			}
			const p = this.load(ts, abort.signal);
			p.catch(() => { }); // handled when awaited
			loads.set(i, p);
		};
		for (let i = startAt; i < startAt + ahead; i++) startLoad(i);
		this.started = performance.now();
		this.rateSamples = [[this.started, this.encoded]];
		let prev = null;
		try {
			for (let i = startAt; i < total && !this.stopRequested && !this.failure; i++) {
				let src = await loads.get(i);
				loads.delete(i);
				startLoad(i + ahead);
				if (this.stopRequested || this.failure) { src?.close(); break; }
				if (src) { prev?.close(); prev = src; }
				else { job.missing++; src = prev; } // gone from the archive since the list was made: repeat the previous image
				const timestamp = Math.round(i * 1e6 / fps);
				const duration = Math.round(1e6 / fps);
				let frame;
				if (src && src.width === W && src.height === H)
					frame = new VideoFrame(src, { timestamp, duration, alpha: 'discard' });
				else {
					ctx.fillStyle = '#000';
					ctx.fillRect(0, 0, W, H);
					if (src) {
						const s = Math.min(W / src.width, H / src.height);
						const dw = src.width * s, dh = src.height * s;
						ctx.drawImage(src, (W - dw) / 2, (H - dh) / 2, dw, dh);
					}
					frame = new VideoFrame(canvas, { timestamp, duration, alpha: 'discard' });
				}
				encoder.encode(frame, { keyFrame: (i - startAt) % gop === 0 });
				frame.close();
				while (encoder.encodeQueueSize > MAX_ENCODE_QUEUE && !this.failure)
					await Promise.race([new Promise(r => encoder.addEventListener('dequeue', r, { once: true })), sleep(50)]);
			}
		}
		catch (e) {
			this.fail(e);
		}
		abort.abort();
		for (const p of loads.values()) p.then(b => b?.close(), () => { });
		prev?.close();
		if (!this.failure) {
			try { await encoder.flush(); }
			catch (e) { this.fail(e); }
		}
		if (encoder.state !== 'closed') encoder.close();
		if (!this.failure) this.commitPending();
		try { await this.commits; }
		catch (e) { this.fail(e); }

		if (this.failure instanceof store.JobDeleted) {
			job.status = 'deleted';
			manager.notify('state');
			return;
		}
		if (this.failure) {
			job.status = 'error';
			job.error = errorText(this.failure);
		}
		else job.status = job.done >= job.total ? 'done' : 'paused';
		job.updated = Date.now();
		// Saved only if the job still exists (it may have been deleted in another tab).
		if (await store.getJob(job.id).catch(() => null)) await store.putJob(job).catch(() => { });
		manager.notify('state');
	}

	/** Fetches and decodes an image.  Null if the image no longer exists or can't be decoded. */
	async load(ts, signal) {
		for (let attempt = 0; ; attempt++) {
			let blob;
			try {
				const r = await fetch(imageUrl(this.job.camera, ts), { signal, credentials: 'same-origin' });
				if (r.status === 404) return null;
				if (!r.ok) throw new Error('The server answered ' + r.status + ' ' + r.statusText + ' for the image at ' + formatDateTime(ts) + '.');
				blob = await r.blob();
			}
			catch (e) {
				if (signal.aborted) return null;
				if (attempt >= 4) throw e;
				await sleep(1000 * 2 ** attempt, signal); // the connection may come back
				continue;
			}
			try { return await createImageBitmap(blob); }
			catch { return null; } // a damaged image: treated like a missing one
		}
	}

	onChunk(chunk, meta) {
		const d = meta && meta.decoderConfig && meta.decoderConfig.description;
		if (d) this.curDesc = this.descIndex(ArrayBuffer.isView(d) ? new Uint8Array(d.buffer, d.byteOffset, d.byteLength) : new Uint8Array(d));
		const frame = Math.round(chunk.timestamp * this.job.fps / 1e6);
		const key = chunk.type === 'key';
		if (key && this.pending.length) this.commitPending();
		if (!this.pending.length) {
			if (!key) throw new Error('The encoder did not start with a key frame.');
			this.pendingDesc = this.curDesc;
		}
		const data = new Uint8Array(chunk.byteLength);
		chunk.copyTo(data);
		this.pending.push({ data, frame, key });
		this.encoded++;
		const now = performance.now();
		const rs = this.rateSamples;
		if (now - rs[rs.length - 1][0] >= 500) {
			rs.push([now, this.encoded]);
			while (rs.length > 2 && now - rs[1][0] > 6000) rs.shift();
			this.rate = (this.encoded - rs[0][1]) / ((now - rs[0][0]) / 1000);
			manager.notify('progress');
		}
	}

	/** Index of an encoder configuration record (avcC / hvcC) in the job, adding it if new. */
	descIndex(bytes) {
		const descs = this.job.descs;
		for (let i = 0; i < descs.length; i++)
			if (descs[i].length === bytes.length && descs[i].every((b, k) => b === bytes[k])) return i;
		descs.push(bytes.slice());
		return descs.length - 1;
	}

	/** Saves the samples made since the last key frame as one segment, together with the job's progress. */
	commitPending() {
		const samples = this.pending;
		if (!samples.length) return;
		this.pending = [];
		const job = this.job;
		const seg = {
			job: job.id, index: job.segments,
			data: new Blob(samples.map(s => s.data)),
			sizes: Uint32Array.from(samples, s => s.data.length),
			keys: Uint8Array.from(samples, s => s.key ? 1 : 0),
			frames: Uint32Array.from(samples, s => s.frame),
			desc: this.pendingDesc,
		};
		job.segments++;
		job.done = Math.max(job.done, Math.max(...seg.frames) + 1);
		job.bytes += seg.data.size;
		const now = performance.now();
		job.elapsedMs += now - this.started;
		this.started = now;
		job.updated = Date.now();
		const snapshot = { ...job, descs: job.descs.slice() };
		this.commits = this.commits.then(() => store.commitSegment(snapshot, seg)).catch(e => { this.fail(e); });
	}

	fail(e) {
		if (!this.failure) this.failure = e || new Error('Unknown error');
		this.stopRequested = true;
	}

	pause() { this.stopRequested = true; }
}

function errorText(e) {
	if (e && e.name === 'QuotaExceededError') return 'The browser ran out of storage space for this export.  Delete other exports, or free disk space, then resume.';
	return (e && e.message) || String(e);
}

/** Starts (or resumes) a job in this page.  Only one runs at a time. */
async function startRunner(job) {
	if (manager.runner) throw new Error('Another export is running.  Pause it first.');
	const frames = await store.getFrames(job.id);
	if (!frames) throw new Error('This export\'s image list is missing.  Delete it and start again.');
	const r = new Runner(job, frames);
	manager.runner = r;
	manager.notify('state');
	try {
		await r.run();
	}
	finally {
		manager.runner = null;
		manager.notify('state');
	}
	if (job.status === 'done') {
		toast('Export finished: ' + job.fileName);
		downloadJob(job).catch(e => toast('The video could not be saved: ' + errorText(e), true));
	}
	else if (job.status === 'error') toast('Export stopped: ' + job.error, true);
}

/** Saves a finished job's MP4 file. */
async function downloadJob(job) {
	const segs = await store.getSegments(job.id);
	if (segs.length !== job.segments) throw new Error('Some of this export\'s video data is missing.');
	const blob = buildMp4({ codec: job.codec, width: job.width, height: job.height, fps: job.fps, descs: job.descs }, segs);
	const url = URL.createObjectURL(blob);
	const a = el('a', { href: url, download: job.fileName });
	a.hidden = true;
	document.body.append(a);
	a.click();
	a.remove();
	setTimeout(() => URL.revokeObjectURL(url), 120000);
}

/** Number of exports that were paused or interrupted (for a hint on the viewer's export button). */
export async function unfinishedCount() {
	if (unsupportedReason()) return 0;
	try {
		const jobs = await store.listJobs();
		return jobs.filter(j => j.status === 'paused' || j.status === 'running').length;
	}
	catch { return 0; }
}

// ------------------------------------------------------------------ panel

/**
 * The export panel of a camera viewer: a form for a new export, and the list of saved exports (of all cameras) with
 * their storage use.  viewer: { cameraId, info, currentTs(), sourceSize(), element }.
 */
export class ExportPanel {
	constructor(viewer) {
		this.v = viewer;
		this.plan = null;      // { key, frames, bytes, complete } from the server's frame list
		this.planAbort = null;
		this.rows = new Map();
		this.atEdited = false;
		this.bitrateEdited = false;
		this.build();
		this.onManager = kind => { if (this.dialog.open) { if (kind === 'progress') this.updateRunningRow(); else this.refreshJobs(); } };
		manager.listeners.add(this.onManager);
	}

	build() {
		const close = iconButton('close', 'Close', () => this.close(), 'dialog-close');
		this.body = el('div', { class: 'ex-body' });
		this.dialog = el('dialog', { class: 'export-panel', 'aria-labelledby': 'ex-title' },
			el('h2', { id: 'ex-title', text: 'Export video' }), close, this.body);
		this.dialog.addEventListener('keydown', e => { if (e.key === 'Escape') { e.preventDefault(); this.close(); } e.stopPropagation(); });
		this.v.element.append(this.dialog);

		const reason = unsupportedReason();
		if (reason) {
			this.body.append(el('p', { class: 'ex-error', text: reason }));
			return;
		}

		const field = (label, control, ...rest) => el('label', { class: 'ex-field' }, el('span', { class: 'ex-label', text: label }), control, ...rest);
		const useCurrent = (input) => el('button', {
			type: 'button', class: 'ex-btn small', text: 'Image on screen', title: 'Use the time of the image on screen',
			onclick: () => { const ts = this.v.currentTs(); if (ts) { input.value = tsToInput(ts); input.dispatchEvent(new Event('input')); } },
		});
		this.fromIn = el('input', { type: 'datetime-local', step: '1', required: true });
		this.toIn = el('input', { type: 'datetime-local', step: '1', required: true });
		this.stepSel = el('select');
		for (const [k, v] of Object.entries(STEP_NAMES)) this.stepSel.append(el('option', { value: k, text: v }));
		this.atIn = el('input', { type: 'time', step: '1' });
		this.atField = field('Time of day', this.atIn, el('span', { class: 'ex-help', text: 'Each day, the image nearest to this time.' }));
		this.hourHelp = el('p', { class: 'ex-help' });
		this.codecSel = el('select');
		this.codecSel.append(el('option', { value: 'avc', text: 'H.264' }), el('option', { value: 'hevc', text: 'H.265 (HEVC)' }));
		this.sizeSel = el('select');
		this.fpsIn = el('input', { type: 'number', min: '1', max: '120', step: '1', value: '30', inputmode: 'numeric' });
		this.bitrateIn = el('input', { type: 'number', min: '0.1', max: '200', step: '0.1', inputmode: 'decimal' });
		this.estimate = el('div', { class: 'ex-estimate', role: 'status' });
		this.startBtn = el('button', { type: 'button', class: 'ex-btn primary', text: 'Start export', onclick: () => this.start() });

		const startTs = this.v.currentTs();
		if (startTs) this.fromIn.value = tsToInput(startTs);
		this.fillSizes();

		const form = el('section', { class: 'ex-section' },
			el('h3', { text: 'New export' }),
			el('div', { class: 'ex-row' }, field('Start', this.fromIn), useCurrent(this.fromIn)),
			el('div', { class: 'ex-row' }, field('End', this.toIn), useCurrent(this.toIn)),
			field('Images', this.stepSel), this.atField, this.hourHelp,
			el('div', { class: 'ex-cols' }, field('Format', this.codecSel), field('Size', this.sizeSel)),
			el('div', { class: 'ex-cols' }, field('Frame rate (fps)', this.fpsIn), field('Bit rate (Mbit/s)', this.bitrateIn)),
			this.estimate, this.startBtn);

		this.storageText = el('p', { class: 'ex-help' });
		this.list = el('ul', { class: 'ex-list' });
		this.clearBtn = el('button', { type: 'button', class: 'ex-btn danger', text: 'Delete all saved exports', onclick: () => this.clearAll() });
		const jobs = el('section', { class: 'ex-section' }, el('h3', { text: 'Saved exports' }), this.storageText, this.list, this.clearBtn);
		this.body.append(form, jobs);

		const onRange = () => {
			if (!this.atEdited) { const f = inputToTs(this.fromIn.value); if (f) this.atIn.value = f.substr(8, 2) + ':' + f.substr(10, 2) + ':' + f.substr(12, 2); }
			this.updateForm(true);
		};
		this.fromIn.addEventListener('input', onRange);
		this.toIn.addEventListener('input', onRange);
		this.stepSel.addEventListener('change', () => this.updateForm(true));
		this.atIn.addEventListener('input', () => { this.atEdited = true; this.updateForm(true); });
		this.codecSel.addEventListener('change', () => this.updateForm(false));
		this.sizeSel.addEventListener('change', () => this.updateForm(false));
		this.fpsIn.addEventListener('input', () => this.updateForm(false));
		this.bitrateIn.addEventListener('input', () => { this.bitrateEdited = true; this.updateForm(false); });
		onRange();
		this.checkHevc();
	}

	/** Size choices: the camera's own size and smaller standard heights with the same shape. */
	fillSizes() {
		const src = this.v.sourceSize();
		this.src = src;
		this.sizeSel.replaceChildren();
		if (!src) { this.sizeSel.append(el('option', { value: '1920x1080', text: '1920 × 1080' })); return; }
		const even = n => Math.max(2, Math.round(n / 2) * 2);
		this.sizeSel.append(el('option', { value: even(src.w) + 'x' + even(src.h), text: 'Original (' + even(src.w) + ' × ' + even(src.h) + ')' }));
		for (const h of [2160, 1440, 1080, 720, 480]) {
			if (h >= src.h) continue;
			const w = even(src.w * h / src.h);
			this.sizeSel.append(el('option', { value: w + 'x' + h, text: h + 'p (' + w + ' × ' + h + ')' }));
		}
	}

	async checkHevc() {
		const opt = this.codecSel.querySelector('option[value=hevc]');
		const cfg = await findConfig('hevc', 1920, 1080, 30, 5e6);
		if (!cfg) {
			opt.disabled = true;
			opt.textContent = 'H.265 (not available in this browser)';
			if (this.codecSel.value === 'hevc') { this.codecSel.value = 'avc'; this.updateForm(false); }
		}
	}

	/** The form's values, or a reason they aren't usable. */
	params() {
		const from = inputToTs(this.fromIn.value), to = inputToTs(this.toIn.value);
		const step = this.stepSel.value;
		const at = step === 'day' ? timeToHms(this.atIn.value) : from && from.substring(8);
		const [w, h] = this.sizeSel.value.split('x').map(Number);
		const fps = Math.round(+this.fpsIn.value);
		const codec = this.codecSel.value;
		const bitrate = Math.round(+this.bitrateIn.value * 1e6);
		let error = null;
		if (!from || !to) error = 'Choose a start and an end.';
		else if (to < from) error = 'The end is before the start.';
		else if (step === 'day' && !at) error = 'Choose a time of day.';
		else if (!(fps >= 1 && fps <= 120)) error = 'The frame rate must be between 1 and 120.';
		else if (!(bitrate >= 1e5 && bitrate <= 2e8)) error = 'The bit rate must be between 0.1 and 200 Mbit/s.';
		return { from, to, step, at, w, h, fps, codec, bitrate, error, key: [this.v.cameraId, from, to, step, at].join('|') };
	}

	updateForm(rangeChanged) {
		const step = this.stepSel.value;
		this.atField.hidden = step !== 'day';
		const f = inputToTs(this.fromIn.value);
		this.hourHelp.hidden = step !== 'hour' || !f;
		if (f) this.hourHelp.textContent = 'Each hour, the image nearest to ' + f.substr(10, 2) + ':' + f.substr(12, 2) + ' past the hour (the start’s minutes and seconds).';
		if (!this.bitrateEdited) {
			const [w, h] = this.sizeSel.value.split('x').map(Number);
			const fps = clamp(Math.round(+this.fpsIn.value) || 30, 1, 120);
			this.bitrateIn.value = String(clamp(Math.round(w * h * fps * BITS_PER_PIXEL[this.codecSel.value] / 1e5) / 10, 0.5, 200));
		}
		if (rangeChanged) this.loadPlan();
		else this.showEstimate();
	}

	/** Gets the list of images to export from the server (in pages), for the estimate and then the export itself. */
	async loadPlan() {
		const p = this.params();
		this.planAbort?.abort();
		this.plan = null;
		if (!p.from || !p.to || p.to < p.from || (p.step === 'day' && !p.at)) { this.showEstimate(); return; }
		const abort = this.planAbort = new AbortController();
		const plan = { key: p.key, frames: [], bytes: 0, complete: false, error: null };
		this.plan = plan;
		this.showEstimate();
		await sleep(250, abort.signal); // typing in a field: wait for a pause
		let from = p.from;
		try {
			while (from && !abort.signal.aborted) {
				const q = new URLSearchParams({ from, to: p.to, step: p.step });
				if (p.at) q.set('at', p.at);
				const r = await getJSON('/api/cameras/' + encodeURIComponent(this.v.cameraId) + '/frames?' + q, abort.signal);
				plan.frames.push(...r.frames);
				plan.bytes += r.bytes;
				from = r.next;
				if (!abort.signal.aborted) this.showEstimate();
			}
			plan.complete = !abort.signal.aborted;
		}
		catch (e) {
			if (abort.signal.aborted) return;
			plan.error = e.status === 404 ? 'Video export is not available for this camera from your network.' : 'The list of images could not be loaded: ' + e.message;
		}
		if (!abort.signal.aborted) this.showEstimate();
	}

	showEstimate() {
		const p = this.params();
		const plan = this.plan && this.plan.key === p.key ? this.plan : null;
		let lines = [], ok = false;
		if (p.error) lines.push(p.error);
		else if (!plan) lines.push('Counting images…');
		else if (plan.error) lines.push(plan.error);
		else {
			const n = plan.frames.length;
			const counting = !plan.complete;
			if (!counting && n === 0) lines.push('There are no images in this range.');
			else {
				const secs = n / p.fps;
				lines.push((counting ? 'So far ' : '') + nf.format(n) + (n === 1 ? ' image' : ' images') + ' → ' + formatDuration(secs) + ' of video at ' + p.fps + ' fps' + (counting ? '…' : '.'));
				lines.push('File size: about ' + formatBytes(p.bitrate * secs / 8 + n * 12) + '.  Downloads about ' + formatBytes(plan.bytes) + ' of images.');
				ok = !counting;
			}
		}
		this.estimate.replaceChildren(...lines.map(t => el('p', { text: t })));
		this.startBtn.disabled = !ok || !!manager.runner;
		this.startBtn.title = manager.runner ? 'Another export is running' : '';
	}

	async start() {
		const p = this.params();
		const plan = this.plan;
		if (p.error || !plan || plan.key !== p.key || !plan.complete || !plan.frames.length) return;
		this.startBtn.disabled = true;
		try {
			const config = await findConfig(p.codec, p.w, p.h, p.fps, p.bitrate);
			if (!config) {
				toast('This browser can’t encode ' + (p.codec === 'hevc' ? 'H.265' : 'H.264') + ' at ' + p.w + ' × ' + p.h + ', ' + p.fps + ' fps.  Choose a smaller size or the other format.', true);
				return;
			}
			const first = plan.frames[0], last = plan.frames[plan.frames.length - 1];
			const job = {
				id: newId(), created: Date.now(), updated: Date.now(),
				camera: this.v.cameraId, cameraName: this.v.info.name,
				from: p.from, to: p.to, first, last, step: p.step, at: p.at,
				codec: p.codec, config, width: p.w, height: p.h, fps: p.fps, bitrate: p.bitrate,
				srcWidth: this.src ? this.src.w : p.w, srcHeight: this.src ? this.src.h : p.h,
				total: plan.frames.length, imageBytes: plan.bytes,
				status: 'paused', error: null, done: 0, segments: 0, bytes: 0, descs: [], elapsedMs: 0, missing: 0,
				fileName: this.v.cameraId + '_' + first.substring(0, 8) + '-' + first.substring(8) + '_to_' + last.substring(0, 8) + '-' + last.substring(8)
					+ (p.step === 'all' ? '' : p.step === 'hour' ? '_hourly' : '_daily') + '_' + p.fps + 'fps.mp4',
			};
			try { await navigator.storage.persist?.(); } catch { /* best effort: ask the browser not to evict the exports */ }
			await store.createJob(job, plan.frames);
			this.refreshJobs();
			startRunner(job).catch(e => toast(errorText(e), true));
		}
		catch (e) {
			toast('The export could not be started: ' + errorText(e), true);
		}
		finally {
			this.showEstimate();
		}
	}

	// ---------------------------------------------------------------- saved exports

	async refreshJobs() {
		if (!this.list) return;
		let jobs, est, elsewhere;
		try {
			[jobs, est, elsewhere] = await Promise.all([store.listJobs(), store.estimate(), runningElsewhere()]);
		}
		catch (e) {
			this.storageText.textContent = 'Saved exports could not be read: ' + errorText(e);
			return;
		}
		const used = jobs.reduce((n, j) => n + (j.bytes || 0), 0);
		this.storageText.textContent = jobs.length
			? 'Exports use ' + formatBytes(used) + '.  This site uses ' + formatBytes(est.usage) + ' of browser storage' + (est.quota ? ', of ' + formatBytes(est.quota) + ' available.' : '.')
			: 'None.  Exports are saved in this browser while they are made, so they can be paused and resumed (also after closing the page).';
		this.clearBtn.hidden = !jobs.length;
		this.rows.clear();
		this.list.replaceChildren(...jobs.map(j => this.renderJob(j, elsewhere)));
		this.showEstimate();
	}

	renderJob(job, elsewhere) {
		const mine = manager.runner && manager.runner.job.id === job.id;
		const live = mine ? manager.runner.job : job;
		const bar = el('progress', { max: String(live.total), value: String(live.done) });
		const status = el('p', { class: 'ex-status' });
		const buttons = el('div', { class: 'ex-buttons' });
		const btn = (text, onclick, cls) => el('button', { type: 'button', class: 'ex-btn small' + (cls ? ' ' + cls : ''), text, onclick });
		let state = live.status;
		if (state === 'running' && !mine) state = elsewhere.has(job.id) ? 'elsewhere' : 'interrupted';
		const pct = live.total ? Math.floor(live.done * 100 / live.total) + '%' : '';
		if (state === 'running') buttons.append(btn('Pause', () => manager.runner?.pause()));
		if (state === 'paused' || state === 'interrupted' || state === 'error') buttons.append(btn('Resume', () => this.resume(job.id), 'primary'));
		if (state === 'done') buttons.append(btn('Download', () => downloadJob(job).catch(e => toast(errorText(e), true)), 'primary'));
		if (state !== 'elsewhere') buttons.append(btn('Delete', () => this.deleteJob(job.id), 'danger'));
		status.textContent = {
			running: 'Starting…',
			paused: 'Paused at ' + pct + '.',
			interrupted: 'Interrupted at ' + pct + '.',
			elsewhere: 'Running in another tab or window (' + pct + ').',
			error: 'Stopped at ' + pct + ': ' + (job.error || 'error'),
			done: 'Done: ' + formatBytes(job.bytes) + ', ' + formatDuration(job.total / job.fps) + ' of video.',
		}[state] || state;
		bar.hidden = state === 'done';
		const title = el('p', { class: 'ex-job-title' }, el('strong', { text: job.cameraName || job.camera }), ' ', formatDateTime(job.first) + ' – ' + formatDateTime(job.last));
		const details = el('p', { class: 'ex-help', text: nf.format(job.total) + ' images (' + STEP_NAMES[job.step].toLowerCase() + ') · ' + (job.codec === 'hevc' ? 'H.265' : 'H.264') + ' ' + job.width + ' × ' + job.height + ' · ' + job.fps + ' fps · ' + (job.bitrate / 1e6) + ' Mbit/s' + (job.missing ? ' · ' + job.missing + ' missing images repeated the previous one' : '') });
		const li = el('li', { class: 'ex-job state-' + state }, title, details, bar, status, buttons);
		this.rows.set(job.id, { bar, status });
		if (mine) this.updateRunningRow();
		return li;
	}

	updateRunningRow() {
		const r = manager.runner;
		const row = r && this.rows.get(r.job.id);
		if (!row) return;
		const p = r.progress;
		row.bar.max = p.total;
		row.bar.value = p.done;
		const pct = p.total ? (p.done * 100 / p.total).toFixed(1) + '%' : '';
		row.status.textContent = r.stopRequested && !r.failure ? 'Pausing at ' + pct + '…'
			: pct + (p.rate ? ' · encoding ' + p.rate.toFixed(p.rate < 10 ? 1 : 0) + ' fps' : '') + (p.eta !== null ? ' · ' + formatDuration(p.eta) + ' left' : '');
	}

	async resume(id) {
		try {
			const job = await store.getJob(id);
			if (!job) { this.refreshJobs(); return; }
			if (job.status === 'error' || job.status === 'running') job.status = 'paused';
			startRunner(job).catch(e => { toast(errorText(e), true); this.refreshJobs(); });
		}
		catch (e) { toast(errorText(e), true); }
	}

	async deleteJob(id) {
		if (!confirm('Delete this export and its saved video?  This cannot be undone.')) return;
		const r = manager.runner;
		if (r && r.job.id === id) {
			r.pause();
			while (manager.runner === r) await sleep(50);
		}
		try { await store.deleteJob(id); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
	}

	async clearAll() {
		if (!confirm('Stop and delete all saved exports, including unfinished ones?  This cannot be undone.')) return;
		const r = manager.runner;
		if (r) {
			r.pause();
			while (manager.runner === r) await sleep(50);
		}
		try { await store.clearAll(); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
	}

	// ---------------------------------------------------------------- open / close

	get isOpen() { return this.dialog.open; }

	open() {
		if (!this.dialog.open) {
			if (this.sizeSel && !this.src) { this.fillSizes(); this.updateForm(false); }
			this.dialog.show();
			this.refreshJobs();
			(this.dialog.querySelector('input, select, button:not(.dialog-close)') || this.dialog).focus();
		}
	}

	close() {
		if (this.dialog.open) this.dialog.close();
		this.v.onExportClosed?.();
	}

	toggle() { if (this.dialog.open) this.close(); else this.open(); }
}
