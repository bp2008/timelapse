// Video export: the browser downloads the chosen images, encodes them with WebCodecs (H.264 or H.265) and writes an MP4
// file.  The server only lists the frames and serves the same images as the viewer; it does no video work at all.
//
// Encoded video is saved in IndexedDB as it is made (see exportstore.js), in segments that each start with a key frame,
// so an export can be paused, or interrupted by closing the page, and resumed later from the last saved segment.  Only one
// export runs at a time in a page, and a Web Lock keeps two pages from running the same export.
import { el, iconButton, getJSON, imageUrl, toast, clamp, formatDate, formatDateTime, sleep } from './util.js';
import * as store from './exportstore.js';
import { buildMp4, codecLevel } from './mp4.js';

const STEP_NAMES = { all: 'Every image', hour: 'One per hour', day: 'One per day' };
const KEY_FRAME_SECONDS = 2;          // a key frame (and a saved segment) every this many seconds of video
const DECODED_BUDGET = 400 * 1024 * 1024; // approximate memory for decoded images waiting to be encoded
const MAX_ENCODE_QUEUE = 6;
const BITS_PER_PIXEL = { avc: 0.1, hevc: 0.06 }; // default bit rate per pixel and frame (timelapses change a lot each frame)
// The highest frame rate an encoder is told.  Encoding isn't real time, so the frame rate only matters to the encoder's
// rate control, which spends bitrate / framerate per frame.  A faster video is encoded as if it were this fast, at the same
// bits per frame, and the MP4 file sets the real frame rate.  Hardware encoders often refuse large pictures at high frame
// rates (one tested refused anything above 1080p at more than 30 fps), and Chrome's software H.264 encoder overshot the
// bit rate by 75% at 120 fps but hit it within 1% at 30.
const MAX_ENCODER_FPS = 30;
const DEFAULT_QUALITY = 26; // constant quality: the quantizer (0-51, lower is better)
const KEEP_IMAGES_KEY = 'tl.exportKeepImages';
const KEEP_IMAGES_MAX_USE = 0.7; // stop keeping images once the site uses this share of its storage quota

/** Whether downloaded images are kept in this browser for later exports (on unless turned off). */
function keepImagesSetting() {
	try { return localStorage.getItem(KEEP_IMAGES_KEY) !== '0'; } catch { return true; }
}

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
/** Milliseconds since 1970 of a 14-digit timestamp's wall-clock time, for measuring how far through a range a count is. */
function tsMs(ts) {
	return Date.UTC(+ts.substr(0, 4), +ts.substr(4, 2) - 1, +ts.substr(6, 2), +ts.substr(8, 2), +ts.substr(10, 2), +ts.substr(12, 2));
}

/** A 14-digit local timestamp of a time in milliseconds since 1970 (for formatting with the timestamp formatters). */
function tsOfMs(ms) {
	const d = new Date(ms);
	return d.getFullYear() + pad(d.getMonth() + 1) + pad(d.getDate()) + pad(d.getHours()) + pad(d.getMinutes()) + pad(d.getSeconds());
}

/** How far through the chosen range (0 to 1) a frame list being counted has got. */
function countedFraction(plan, p) {
	if (!plan.through) return 0;
	return clamp((tsMs(plan.through) - tsMs(p.from)) / Math.max(1, tsMs(p.to) - tsMs(p.from)), 0, 1);
}

/** The last day a frame list being counted has covered, as a timestamp ("through" is the start of the next day to count). */
function countedThrough(plan) {
	const d = new Date(tsMs(plan.through) - 1000);
	return d.getUTCFullYear() + pad(d.getUTCMonth() + 1) + pad(d.getUTCDate()) + '235959';
}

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

/** Codec strings to try, best first, for a size and frame rate. */
function codecStrings(codec, w, h, fps) {
	const lv = codecLevel(codec, w, h, fps);
	if (codec === 'hevc') return ['hvc1.1.6.L' + lv + '.B0'];
	const hex = lv.toString(16).padStart(2, '0');
	return ['avc1.6400' + hex, 'avc1.4d00' + hex, 'avc1.42e0' + hex]; // High, Main, Constrained Baseline
}

/**
 * Finds an encoder configuration the browser supports, or null.  Its framerate is at most MAX_ENCODER_FPS (lower if
 * the encoder needs it) and its bitrate is scaled to match, so each frame gets the bits it would get at the video's fps.
 * With quantizer set, the encoder works at constant quality instead (a quantizer is given with each frame).
 */
export async function findConfig(codec, width, height, fps, bitrate, quantizer = false) {
	for (const encFps of new Set([Math.min(fps, MAX_ENCODER_FPS), Math.min(fps, 24), Math.min(fps, 15)])) {
		for (const c of codecStrings(codec, width, height, encFps)) {
			const config = {
				codec: c, width, height, framerate: encFps, latencyMode: 'quality', [codec]: { format: codec },
				...(quantizer ? { bitrateMode: 'quantizer' } : { bitrate: Math.round(bitrate * encFps / fps), bitrateMode: 'variable' }),
			};
			try {
				const r = await VideoEncoder.isConfigSupported(config);
				if (r.supported) return config;
			}
			catch { /* invalid for this browser: try the next */ }
		}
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
		this.encFps = job.config.framerate || job.fps; // lower than job.fps for fast videos: see MAX_ENCODER_FPS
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
		this.keep = false;         // keep downloaded images (set when the run starts)
		this.kept = 0;             // images kept by this run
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

		this.keep = keepImagesSetting() && await this.roomForImages();
		const W = job.width, H = job.height, fps = job.fps;
		const encFps = this.encFps; // frames are timed at the encoder's frame rate; the MP4 file has the real one
		const quantizer = job.config.bitrateMode === 'quantizer' ? { [job.codec]: { quantizer: job.qp } } : null;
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
				const timestamp = Math.round(i * 1e6 / encFps);
				const duration = Math.round(1e6 / encFps);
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
				encoder.encode(frame, { keyFrame: (i - startAt) % gop === 0, ...quantizer });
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

	/** Whether the site has room to keep more images (they must not crowd out the exports themselves). */
	async roomForImages() {
		const est = await store.estimate();
		return !est.quota || (est.usage || 0) < est.quota * KEEP_IMAGES_MAX_USE;
	}

	/** Keeps a downloaded image for later exports, in the background, while there is room. */
	keepImage(ts, blob) {
		if (!this.keep) return;
		if (++this.kept % 50 === 0) {
			this.roomForImages().then(ok => {
				if (!ok && this.keep) { this.keep = false; console.info('Stopped keeping downloaded images: the browser storage for this site is ' + Math.round(KEEP_IMAGES_MAX_USE * 100) + '% full.'); }
			});
		}
		store.putImage(this.job.camera, ts, blob).catch(e => {
			if (this.keep) { this.keep = false; console.warn('Stopped keeping downloaded images: ' + errorText(e), e); }
		});
	}

	/** Fetches and decodes an image (from the kept images if it is there).  Null if the image no longer exists or can't be decoded. */
	async load(ts, signal) {
		try {
			const kept = await store.getImage(this.job.camera, ts);
			if (kept) return await createImageBitmap(kept);
		}
		catch { /* not readable or damaged: download it */ }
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
			let bitmap;
			try { bitmap = await createImageBitmap(blob); }
			catch { return null; } // a damaged image: treated like a missing one
			this.keepImage(ts, blob);
			return bitmap;
		}
	}

	onChunk(chunk, meta) {
		const d = meta && meta.decoderConfig && meta.decoderConfig.description;
		if (d) this.curDesc = this.descIndex(ArrayBuffer.isView(d) ? new Uint8Array(d.buffer, d.byteOffset, d.byteLength) : new Uint8Array(d));
		const frame = Math.round(chunk.timestamp * this.encFps / 1e6);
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
		if (!this.failure) {
			this.failure = e || new Error('Unknown error');
			if (!(e instanceof store.JobDeleted)) console.error('Export ' + this.job.fileName + ' failed:', e);
		}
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
		this.plan = null;      // { key, frames, bytes, through, complete } from the server's frame list
		this.planAbort = null;
		this.queued = null;    // the plan key of an export to start as soon as its images are counted
		this.rows = new Map();
		this.atEdited = false;
		this.bitrateEdited = false;
		this.build();
		this.onManager = kind => {
			if (!this.dialog.open) return;
			if (kind === 'progress') this.updateRunningRow();
			else { this.refreshJobs(); this.updateKept(); }
		};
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
			console.warn(reason);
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
		this.modeSel = el('select');
		this.modeSel.append(el('option', { value: 'bitrate', text: 'Target bit rate' }), el('option', { value: 'quality', text: 'Constant quality' }));
		this.qpIn = el('input', { type: 'number', min: '0', max: '51', step: '1', value: String(DEFAULT_QUALITY), inputmode: 'numeric' });
		this.bitrateField = field('Bit rate (Mbit/s)', this.bitrateIn);
		this.qpField = field('Quality (0–51)', this.qpIn);
		this.modeHelp = el('p', { class: 'ex-help' });
		this.estimate = el('div', { class: 'ex-estimate', role: 'status' });
		this.startBtn = el('button', { type: 'button', class: 'ex-btn primary', text: 'Start export', onclick: () => this.queued ? this.cancelQueued() : this.start() });

		const startTs = this.v.currentTs();
		if (startTs) this.fromIn.value = tsToInput(startTs);
		this.fillSizes();

		const form = el('section', { class: 'ex-section' },
			el('h3', { text: 'New export' }),
			el('div', { class: 'ex-row' }, field('Start', this.fromIn), useCurrent(this.fromIn)),
			el('div', { class: 'ex-row' }, field('End', this.toIn), useCurrent(this.toIn)),
			field('Images', this.stepSel), this.atField, this.hourHelp,
			el('div', { class: 'ex-cols' }, field('Format', this.codecSel), field('Size', this.sizeSel)),
			field('Rate control', this.modeSel),
			el('div', { class: 'ex-cols' }, field('Frame rate (fps)', this.fpsIn), this.bitrateField, this.qpField),
			this.modeHelp,
			this.estimate, this.startBtn);

		this.storageText = el('p', { class: 'ex-help' });
		this.keepIn = el('input', { type: 'checkbox' });
		this.keepIn.checked = keepImagesSetting();
		this.keepIn.addEventListener('change', () => { try { localStorage.setItem(KEEP_IMAGES_KEY, this.keepIn.checked ? '1' : '0'); } catch { } });
		const keep = el('label', { class: 'ex-check' }, this.keepIn, el('span', { text: 'Keep downloaded images in this browser, so exporting them again doesn’t download them again' }));
		this.list = el('ul', { class: 'ex-list' });
		this.clearImagesBtn = el('button', { type: 'button', class: 'ex-btn', text: 'Delete kept images', onclick: () => this.clearImages() });
		this.clearBtn = el('button', { type: 'button', class: 'ex-btn danger', text: 'Delete all saved exports', onclick: () => this.clearAll() });
		const jobs = el('section', { class: 'ex-section' }, el('h3', { text: 'Saved exports' }), this.storageText, keep, this.list,
			el('div', { class: 'ex-buttons' }, this.clearImagesBtn, this.clearBtn));
		this.historyList = el('ul', { class: 'ex-list' });
		this.historySummary = el('summary');
		this.history = el('details', { class: 'ex-history' }, this.historySummary,
			el('p', { class: 'ex-help', text: 'The settings of deleted exports (not their video), to use them again.' }),
			this.historyList,
			el('div', { class: 'ex-buttons' }, el('button', { type: 'button', class: 'ex-btn small', text: 'Forget all', onclick: () => this.clearHistory() })));
		this.history.hidden = true;
		jobs.append(this.history);
		this.body.append(form, jobs);

		const onRange = () => {
			if (!this.atEdited) { const f = inputToTs(this.fromIn.value); if (f) this.atIn.value = f.substr(8, 2) + ':' + f.substr(10, 2) + ':' + f.substr(12, 2); }
			this.updateForm(true);
		};
		this.fromIn.addEventListener('input', onRange);
		this.toIn.addEventListener('input', onRange);
		this.stepSel.addEventListener('change', () => this.updateForm(true));
		this.atIn.addEventListener('input', () => { this.atEdited = true; this.updateForm(true); });
		this.codecSel.addEventListener('change', () => { this.updateForm(false); this.checkQuality(); });
		this.sizeSel.addEventListener('change', () => { this.updateForm(false); this.checkQuality(); });
		this.fpsIn.addEventListener('input', () => this.updateForm(false));
		this.bitrateIn.addEventListener('input', () => { this.bitrateEdited = true; this.updateForm(false); });
		this.modeSel.addEventListener('change', () => this.updateForm(false));
		this.qpIn.addEventListener('input', () => this.updateForm(false));
		onRange();
		this.checkHevc();
		this.checkQuality();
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

	/** Constant quality is offered only where the encoder supports it (hardware encoders usually do; software H.264 doesn't). */
	async checkQuality() {
		const opt = this.modeSel.querySelector('option[value=quality]');
		const [w, h] = this.sizeSel.value.split('x').map(Number);
		const codec = this.codecSel.value;
		const token = this.qualityToken = {};
		const cfg = await findConfig(codec, w, h, 30, 1e6, true);
		if (token !== this.qualityToken) return; // the form changed meanwhile
		opt.disabled = !cfg;
		opt.textContent = cfg ? 'Constant quality' : 'Constant quality (not available for this format and size)';
		if (!cfg && this.modeSel.value === 'quality') { this.modeSel.value = 'bitrate'; this.updateForm(false); }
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
		const mode = this.modeSel.value;
		const qp = +this.qpIn.value;
		let error = null;
		if (!from || !to) error = 'Choose a start and an end.';
		else if (to < from) error = 'The end is before the start.';
		else if (step === 'day' && !at) error = 'Choose a time of day.';
		else if (!(fps >= 1 && fps <= 120)) error = 'The frame rate must be between 1 and 120.';
		else if (mode === 'bitrate' && !(bitrate >= 1e5 && bitrate <= 2e8)) error = 'The bit rate must be between 0.1 and 200 Mbit/s.';
		else if (mode === 'quality' && !(Number.isInteger(qp) && qp >= 0 && qp <= 51)) error = 'The quality must be a whole number from 0 to 51.';
		return { from, to, step, at, w, h, fps, codec, bitrate, mode, qp, error, key: [this.v.cameraId, from, to, step, at].join('|') };
	}

	updateForm(rangeChanged) {
		const step = this.stepSel.value;
		this.atField.hidden = step !== 'day';
		const f = inputToTs(this.fromIn.value);
		this.hourHelp.hidden = step !== 'hour' || !f;
		if (f) this.hourHelp.textContent = 'Each hour, the image nearest to ' + f.substr(10, 2) + ':' + f.substr(12, 2) + ' past the hour (the start’s minutes and seconds).';
		const quality = this.modeSel.value === 'quality';
		this.bitrateField.hidden = quality;
		this.qpField.hidden = !quality;
		this.modeHelp.textContent = quality
			? 'Every image gets the same quality, so the file is as big as the images need.  Lower numbers mean better quality and bigger files: 6 lower makes the file about twice as big.  20 is very high quality; 26 is the default.'
			: 'The encoder aims for this average bit rate, so the file size is known in advance.  Images with a lot of detail get less quality than at constant quality.';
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
		if (this.queued !== p.key) this.queued = null; // a different range: the queued export is cancelled
		if (!p.from || !p.to || p.to < p.from || (p.step === 'day' && !p.at)) { this.showEstimate(); return; }
		const abort = this.planAbort = new AbortController();
		// through: where the next page starts; the images before it are counted.
		const plan = { key: p.key, frames: [], bytes: 0, through: null, complete: false, error: null };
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
				from = plan.through = r.next;
				if (!abort.signal.aborted) this.showEstimate();
			}
			plan.complete = !abort.signal.aborted;
			if (plan.complete) {
				this.updateKept();
				if (this.queued === plan.key) { this.queued = null; this.start(); }
			}
		}
		catch (e) {
			if (abort.signal.aborted) return;
			plan.error = e.status === 404 ? 'Video export is not available for this camera from your network.' : 'The list of images could not be loaded: ' + e.message;
			console.error(plan.error, e);
			if (this.queued === plan.key) { this.queued = null; toast('The queued export was cancelled: ' + plan.error, true); }
		}
		if (!abort.signal.aborted) this.showEstimate();
	}

	/** Counts how many of the planned images are kept in this browser (they won't be downloaded). */
	async updateKept() {
		const plan = this.plan;
		if (!plan || !plan.complete) return;
		try { plan.kept = await store.countKept(this.v.cameraId, plan.frames); }
		catch { plan.kept = 0; }
		if (plan === this.plan) this.showEstimate();
	}

	/** The estimate's text about downloading the images. */
	downloadText(plan) {
		const n = plan.frames.length, k = plan.complete ? plan.kept || 0 : 0;
		if (!k) return 'Downloads about ' + formatBytes(plan.bytes) + ' of images.';
		if (k >= n) return 'All the images are kept in this browser: nothing to download.';
		return 'Downloads about ' + formatBytes(plan.bytes * (n - k) / n) + ' of images (' + nf.format(k) + ' of ' + nf.format(n) + ' are kept in this browser).';
	}

	showEstimate() {
		const p = this.params();
		const plan = this.plan && this.plan.key === p.key ? this.plan : null;
		let lines = [], ok = false, progress = null;
		if (p.error) lines.push(p.error);
		else if (!plan || (!plan.complete && !plan.error && !plan.frames.length)) {
			// Nothing counted yet: a moving bar until the first page arrives, then how far through the range the count is.
			const done = plan?.through ? countedFraction(plan, p) : null;
			lines.push('Counting images' + (done != null ? ': ' + Math.floor(done * 100) + '% (through ' + formatDate(countedThrough(plan)) + ')' : '') + '…');
			progress = done;
		}
		else if (plan.error) lines.push(plan.error);
		else {
			const n = plan.frames.length;
			const counting = !plan.complete;
			if (!counting && n === 0) lines.push('There are no images in this range.');
			else {
				const secs = n / p.fps;
				if (counting) {
					const done = countedFraction(plan, p);
					lines.push('Counting images: ' + Math.floor(done * 100) + '%' + (plan.through ? ' (through ' + formatDate(countedThrough(plan)) + ')' : '') + '…');
					lines.push('So far ' + nf.format(n) + (n === 1 ? ' image' : ' images') + ' → ' + formatDuration(secs) + ' of video at ' + p.fps + ' fps'
						+ (p.mode === 'bitrate' ? ', about ' + formatBytes(p.bitrate * secs / 8 + n * 12) : '') + '. ' + this.downloadText(plan));
					progress = done;
				}
				else {
					lines.push(nf.format(n) + (n === 1 ? ' image' : ' images') + ' → ' + formatDuration(secs) + ' of video at ' + p.fps + ' fps.');
					lines.push((p.mode === 'bitrate' ? 'File size: about ' + formatBytes(p.bitrate * secs / 8 + n * 12) + '.' : 'File size: known as the export goes (constant quality).') + '  ' + this.downloadText(plan));
					ok = true;
				}
			}
		}
		const counting = !p.error && (!plan || (!plan.complete && !plan.error));
		const nodes = lines.map(t => el('p', { text: t }));
		if (counting) {
			// Without a value, a progress element shows as busy (moving) rather than at a fraction.
			const bar = el('progress', { class: 'ex-counting', max: '1', 'aria-label': 'Counting images' });
			if (progress != null) bar.value = progress;
			nodes.splice(1, 0, bar);
		}
		// While the images are counted, Start export queues the export: it starts when the count is done.
		const queued = counting && this.queued === p.key;
		if (queued) nodes.push(el('p', { class: 'ex-queued', text: 'The export starts as soon as the images are counted.' }));
		this.estimate.replaceChildren(...nodes);
		this.startBtn.textContent = queued ? 'Cancel queued export' : 'Start export';
		this.startBtn.disabled = !queued && (!(ok || counting) || !!manager.runner);
		this.startBtn.title = manager.runner && !queued ? 'Another export is running' : counting && !queued ? 'Starts the export when the images are counted' : '';
	}

	cancelQueued() {
		this.queued = null;
		this.showEstimate();
	}

	async start() {
		const p = this.params();
		const plan = this.plan;
		if (p.error) { this.showEstimate(); return; }
		if (!plan || plan.key !== p.key || plan.error) return;
		if (!plan.complete) { this.queued = p.key; this.showEstimate(); return; }
		if (!plan.frames.length) { this.showEstimate(); return; }
		if (manager.runner) { toast('The export could not be started: another export is running.', true); this.showEstimate(); return; }
		this.startBtn.disabled = true;
		try {
			const quality = p.mode === 'quality';
			const config = await findConfig(p.codec, p.w, p.h, p.fps, p.bitrate, quality);
			if (!config) {
				toast('This browser can’t encode ' + (p.codec === 'hevc' ? 'H.265' : 'H.264') + ' at ' + p.w + ' × ' + p.h + (quality ? ' at constant quality.  Choose a target bit rate instead.' : '.  Choose a smaller size or the other format.'), true);
				return;
			}
			const first = plan.frames[0], last = plan.frames[plan.frames.length - 1];
			const job = {
				id: newId(), created: Date.now(), updated: Date.now(),
				camera: this.v.cameraId, cameraName: this.v.info.name,
				from: p.from, to: p.to, first, last, step: p.step, at: p.at,
				codec: p.codec, config, width: p.w, height: p.h, fps: p.fps,
				rateMode: p.mode, bitrate: quality ? null : p.bitrate, qp: quality ? p.qp : null,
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
		let jobs, est, elsewhere, images, history;
		try {
			[jobs, est, elsewhere, images, history] = await Promise.all([store.listJobs(), store.estimate(), runningElsewhere(), store.imageTotals(), store.listHistory()]);
		}
		catch (e) {
			this.storageText.textContent = 'Saved exports could not be read: ' + errorText(e);
			console.error(this.storageText.textContent, e);
			return;
		}
		const used = jobs.reduce((n, j) => n + (j.bytes || 0), 0);
		const parts = [];
		parts.push(jobs.length ? 'Exports use ' + formatBytes(used) + '.'
			: 'None.  Exports are saved in this browser while they are made, so they can be paused and resumed (also after closing the page).');
		if (images.count) parts.push('Kept images use ' + formatBytes(images.bytes) + ' (' + nf.format(images.count) + (images.count === 1 ? ' image).' : ' images).'));
		if (jobs.length || images.count) parts.push('This site uses ' + formatBytes(est.usage) + ' of browser storage' + (est.quota ? ', of ' + formatBytes(est.quota) + ' available.' : '.'));
		this.storageText.textContent = parts.join('  ');
		this.hasImages = images.count > 0;
		this.clearImagesBtn.hidden = !images.count;
		this.clearBtn.hidden = !jobs.length && !images.count;
		this.clearBtn.textContent = images.count ? 'Delete all saved exports and images' : 'Delete all saved exports';
		this.rows.clear();
		this.list.replaceChildren(...jobs.map(j => this.renderJob(j, elsewhere)));
		this.history.hidden = !history.length;
		this.historySummary.textContent = 'Deleted exports (' + history.length + ')';
		this.historyList.replaceChildren(...history.map(h => this.renderHistory(h)));
		this.showEstimate();
	}

	/** A "Use settings" button for a saved or deleted export (only for exports of this camera). */
	useSettingsButton(job) {
		const b = el('button', { type: 'button', class: 'ex-btn small', text: 'Use settings', onclick: () => this.useSettings(job) });
		if (job.camera !== this.v.cameraId || !this.fromIn) {
			b.disabled = true;
			b.title = 'Open ' + (job.cameraName || job.camera) + ' to use these settings';
		}
		else b.title = 'Fill in the form above with this export’s settings, to change them and export again';
		return b;
	}

	/** One line describing an export's images and video settings. */
	detailsText(job) {
		return nf.format(job.total) + ' images (' + (STEP_NAMES[job.step] || job.step).toLowerCase() + ') · ' + (job.codec === 'hevc' ? 'H.265' : 'H.264') + ' ' + job.width + ' × ' + job.height
			+ ' · ' + job.fps + ' fps · ' + (job.rateMode === 'quality' ? 'quality ' + job.qp : (job.bitrate / 1e6) + ' Mbit/s');
	}

	renderHistory(h) {
		const title = el('p', { class: 'ex-job-title' }, el('strong', { text: h.cameraName || h.camera }), ' ', formatDateTime(h.first || h.from) + ' – ' + formatDateTime(h.last || h.to));
		const how = h.status === 'done' ? 'finished' : 'unfinished' + (h.total ? ', ' + Math.floor((h.done || 0) * 100 / h.total) + '%' : '');
		const details = el('p', { class: 'ex-help', text: this.detailsText(h) });
		const when = el('p', { class: 'ex-help', text: 'Deleted ' + formatDateTime(tsOfMs(h.deleted)) + ' (' + how + ').' });
		const forget = el('button', { type: 'button', class: 'ex-btn small', text: 'Forget', title: 'Remove these settings from the list', onclick: () => this.forgetHistory(h.id) });
		return el('li', { class: 'ex-job ex-deleted' }, title, details, when, el('div', { class: 'ex-buttons' }, this.useSettingsButton(h), forget));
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
		const pct = live.total ? Math.floor(live.done * 100 / live.total) + '%' + (live.bytes ? ' (' + formatBytes(live.bytes) + ' so far)' : '') : '';
		if (state === 'running') buttons.append(btn('Pause', () => manager.runner?.pause()));
		if (state === 'paused' || state === 'interrupted' || state === 'error') buttons.append(btn('Resume', () => this.resume(job.id), 'primary'));
		if (state === 'done') buttons.append(btn('Download', () => downloadJob(job).catch(e => toast(errorText(e), true)), 'primary'));
		buttons.append(this.useSettingsButton(job));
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
		const details = el('p', { class: 'ex-help', text: this.detailsText(job) + (job.missing ? ' · ' + job.missing + ' missing images repeated the previous one' : '') });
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
			: pct + (p.rate ? ' · encoding ' + p.rate.toFixed(p.rate < 10 ? 1 : 0) + ' fps' : '') + (p.eta !== null ? ' · ' + formatDuration(p.eta) + ' left' : '')
				+ (r.job.done > 0 && r.job.bytes ? ' · file about ' + formatBytes(r.job.bytes * r.job.total / r.job.done) : '');
	}

	/** Fills in the new-export form with a saved export's settings (of this camera), to change them and export again. */
	useSettings(job) {
		if (job.camera !== this.v.cameraId || !this.fromIn) return;
		const set = (control, value) => { if (value != null) control.value = String(value); };
		set(this.fromIn, tsToInput(job.from));
		set(this.toIn, tsToInput(job.to));
		set(this.stepSel, job.step);
		if (job.at) { this.atIn.value = job.at.substr(0, 2) + ':' + job.at.substr(2, 2) + ':' + job.at.substr(4, 2); this.atEdited = job.step === 'day'; }
		const hevc = this.codecSel.querySelector('option[value=hevc]');
		this.codecSel.value = job.codec === 'hevc' && hevc.disabled ? 'avc' : job.codec;
		const size = job.width + 'x' + job.height;
		if (![...this.sizeSel.options].some(o => o.value === size)) this.sizeSel.append(el('option', { value: size, text: job.width + ' × ' + job.height }));
		this.sizeSel.value = size;
		set(this.fpsIn, job.fps);
		this.modeSel.value = job.rateMode === 'quality' ? 'quality' : 'bitrate';
		this.bitrateEdited = !!job.bitrate; // a constant-quality export: the bit rate goes back to the automatic one
		if (job.bitrate) this.bitrateIn.value = String(job.bitrate / 1e6);
		if (job.qp != null) this.qpIn.value = String(job.qp);
		this.updateForm(true);
		this.checkQuality();
		this.dialog.scrollTo({ top: 0, behavior: 'smooth' });
		this.fromIn.focus({ preventScroll: true });
		if (job.codec === 'hevc' && hevc.disabled) toast('H.265 isn’t available in this browser, so H.264 is selected instead.', true);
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
		if (!confirm('Delete this export and its saved video?  This cannot be undone, but its settings stay under “Deleted exports”, to use again.')) return;
		const r = manager.runner;
		if (r && r.job.id === id) {
			r.pause();
			while (manager.runner === r) await sleep(50);
		}
		try { await store.deleteJob(id); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
	}

	async forgetHistory(id) {
		try { await store.forgetHistory(id); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
	}

	async clearHistory() {
		if (!confirm('Forget the settings of all deleted exports?')) return;
		try { await store.clearHistory(); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
	}

	async clearImages() {
		try { await store.clearImages(); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
		this.updateKept();
	}

	async clearAll() {
		if (!confirm('Stop and delete all saved exports, including unfinished ones' + (this.hasImages ? ', and the kept images' : '') + '?  This cannot be undone, but their settings stay under “Deleted exports”.')) return;
		const r = manager.runner;
		if (r) {
			r.pause();
			while (manager.runner === r) await sleep(50);
		}
		try { await store.clearAll(); }
		catch (e) { toast(errorText(e), true); }
		this.refreshJobs();
		this.updateKept();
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
