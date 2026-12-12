// Video export jobs and their encoded output, kept in IndexedDB so an export survives a reload or a closed browser and
// can be resumed later.  Large data (the encoded video) is stored as Blobs, which browsers keep on disk.
//
// Stores:
//   jobs      { id, ...settings and progress }  (see export.js)
//   frames    { id, list: ["yyyyMMddHHmmss", ...] }  the images of a job, in order
//   segments  { job, index, data: Blob, sizes, keys, frames, desc }  encoded video; each starts with a key frame
//   images    { camera, ts, data: Blob, size }  downloaded camera images kept for later exports (optional; see export.js)
//   meta      { key: 'images', bytes, count }  totals of the images store, updated with it
//   history   { id, deleted, ...settings }  the settings of deleted exports, so they can be used again (no video)

const DB_NAME = 'timelapse-export';
let dbPromise = null;

function req(r) {
	return new Promise((resolve, reject) => { r.onsuccess = () => resolve(r.result); r.onerror = () => reject(r.error); });
}

function done(tx) {
	return new Promise((resolve, reject) => {
		tx.oncomplete = () => resolve();
		tx.onerror = () => reject(tx.error);
		tx.onabort = () => reject(tx.error || new Error('The storage transaction was aborted.'));
	});
}

export function openDb() {
	if (!dbPromise) {
		dbPromise = new Promise((resolve, reject) => {
			const r = indexedDB.open(DB_NAME, 3);
			r.onupgradeneeded = e => {
				const db = r.result;
				if (e.oldVersion < 1) {
					db.createObjectStore('jobs', { keyPath: 'id' });
					db.createObjectStore('frames', { keyPath: 'id' });
					db.createObjectStore('segments', { keyPath: ['job', 'index'] });
				}
				if (e.oldVersion < 2) {
					db.createObjectStore('images', { keyPath: ['camera', 'ts'] });
					db.createObjectStore('meta', { keyPath: 'key' });
				}
				if (e.oldVersion < 3) db.createObjectStore('history', { keyPath: 'id' });
			};
			r.onsuccess = () => {
				const db = r.result;
				// Another tab deleting or upgrading the database: let go of it, and open it again when next needed.
				db.onversionchange = () => { db.close(); dbPromise = null; };
				resolve(db);
			};
			r.onerror = () => { dbPromise = null; reject(r.error); };
			r.onblocked = () => { /* another tab still has the old version open; it closes on versionchange */ };
		});
	}
	return dbPromise;
}

async function store(name, mode) {
	const db = await openDb();
	const tx = db.transaction(name, mode);
	return { tx, s: tx.objectStore(name) };
}

/** Adds a new job with its frame list. */
export async function createJob(job, frames) {
	const db = await openDb();
	const tx = db.transaction(['jobs', 'frames'], 'readwrite');
	tx.objectStore('jobs').put(job);
	tx.objectStore('frames').put({ id: job.id, list: frames });
	await done(tx);
}

export async function putJob(job) {
	const { tx, s } = await store('jobs', 'readwrite');
	s.put(job);
	await done(tx);
}

export async function getJob(id) {
	const { s } = await store('jobs', 'readonly');
	return req(s.get(id));
}

/** All jobs, newest first. */
export async function listJobs() {
	const { s } = await store('jobs', 'readonly');
	const all = await req(s.getAll());
	return all.sort((a, b) => b.created - a.created);
}

export async function getFrames(id) {
	const { s } = await store('frames', 'readonly');
	const r = await req(s.get(id));
	return r ? r.list : null;
}

/**
 * Stores an encoded segment and the job's new progress together, so they can never disagree.  Fails with a JobDeleted
 * error if the job was deleted meanwhile (e.g. in another tab), without bringing it back.
 */
export async function commitSegment(job, segment) {
	const db = await openDb();
	const tx = db.transaction(['jobs', 'segments'], 'readwrite');
	const jobs = tx.objectStore('jobs');
	const r = jobs.getKey(job.id);
	r.onsuccess = () => {
		if (r.result === undefined) { tx.abort(); return; }
		tx.objectStore('segments').put(segment);
		jobs.put(job);
	};
	try { await done(tx); }
	catch (e) {
		if (r.readyState === 'done' && r.result === undefined) throw new JobDeleted();
		throw e;
	}
}

/** The job no longer exists. */
export class JobDeleted extends Error {
	constructor() { super('This export was deleted.'); this.name = 'JobDeleted'; }
}

/** A job's segments, in order. */
export async function getSegments(id) {
	const { s } = await store('segments', 'readonly');
	return req(s.getAll(IDBKeyRange.bound([id, 0], [id, Infinity])));
}

/** Deletes segments from index "from" on (work that was encoded but is being redone). */
export async function deleteSegmentsFrom(id, from) {
	const { tx, s } = await store('segments', 'readwrite');
	s.delete(IDBKeyRange.bound([id, from], [id, Infinity]));
	await done(tx);
}

// ------------------------------------------------------------------ history of deleted exports

const HISTORY_MAX = 50;
// What a history record keeps of a job: its settings and a little about how far it got, but no video.
const HISTORY_FIELDS = ['camera', 'cameraName', 'from', 'to', 'first', 'last', 'step', 'at', 'codec', 'width', 'height', 'fps',
	'rateMode', 'bitrate', 'qp', 'total', 'done', 'bytes', 'status', 'created', 'fileName'];
const SETTINGS_FIELDS = ['camera', 'from', 'to', 'step', 'at', 'codec', 'width', 'height', 'fps', 'rateMode', 'bitrate', 'qp'];
const settingsKey = r => SETTINGS_FIELDS.map(f => r[f] ?? '').join('|');

/**
 * Adds history records for jobs about to be deleted, in a transaction that includes the history store.  An older record
 * with the same settings is replaced, and only the newest HISTORY_MAX records are kept.
 */
function addHistory(tx, jobs) {
	if (!jobs.length) return;
	const history = tx.objectStore('history');
	const all = history.getAll();
	all.onsuccess = () => {
		// Later than every record so far, so the order (and which records are dropped) is exact even within a millisecond.
		const now = all.result.reduce((t, r) => Math.max(t, r.deleted + 1), Date.now());
		const added = jobs.map((job, i) => {
			const r = { id: job.id, deleted: now + i };
			for (const f of HISTORY_FIELDS) r[f] = job[f] ?? null;
			return r;
		});
		const keys = new Set(added.map(settingsKey));
		const kept = all.result.filter(r => !keys.has(settingsKey(r)));
		for (const r of all.result) if (keys.has(settingsKey(r))) history.delete(r.id);
		for (const r of added) history.put(r);
		kept.sort((a, b) => b.deleted - a.deleted);
		for (const r of kept.slice(Math.max(0, HISTORY_MAX - added.length))) history.delete(r.id);
	};
}

/** Deleted exports' settings, most recently deleted first. */
export async function listHistory() {
	const { s } = await store('history', 'readonly');
	const all = await req(s.getAll());
	return all.sort((a, b) => b.deleted - a.deleted);
}

export async function forgetHistory(id) {
	const { tx, s } = await store('history', 'readwrite');
	s.delete(id);
	await done(tx);
}

export async function clearHistory() {
	const { tx, s } = await store('history', 'readwrite');
	s.clear();
	await done(tx);
}

/** Deletes a job and everything stored for it, keeping its settings in the history. */
export async function deleteJob(id) {
	const db = await openDb();
	const tx = db.transaction(['jobs', 'frames', 'segments', 'history'], 'readwrite');
	const jobs = tx.objectStore('jobs');
	const j = jobs.get(id);
	j.onsuccess = () => {
		if (j.result) addHistory(tx, [j.result]);
		jobs.delete(id);
		tx.objectStore('frames').delete(id);
		tx.objectStore('segments').delete(IDBKeyRange.bound([id, 0], [id, Infinity]));
	};
	await done(tx);
}

/** Deletes every job and every kept image, keeping the jobs' settings in the history. */
export async function clearAll() {
	const db = await openDb();
	const names = ['jobs', 'frames', 'segments', 'images', 'meta'];
	const tx = db.transaction([...names, 'history'], 'readwrite');
	const all = tx.objectStore('jobs').getAll();
	all.onsuccess = () => {
		addHistory(tx, all.result.sort((a, b) => a.created - b.created));
		for (const n of names) tx.objectStore(n).clear();
	};
	await done(tx);
}

// ------------------------------------------------------------------ kept images

/** A kept image (a Blob), or null. */
export async function getImage(camera, ts) {
	const { s } = await store('images', 'readonly');
	const r = await req(s.get([camera, ts]));
	return r ? r.data : null;
}

/** Keeps a downloaded image, unless it is kept already, and updates the totals in the same transaction. */
export async function putImage(camera, ts, blob) {
	const db = await openDb();
	const tx = db.transaction(['images', 'meta'], 'readwrite');
	const images = tx.objectStore('images'), meta = tx.objectStore('meta');
	const k = images.getKey([camera, ts]);
	k.onsuccess = () => {
		if (k.result !== undefined) return;
		images.put({ camera, ts, data: blob, size: blob.size });
		const m = meta.get('images');
		m.onsuccess = () => {
			const t = m.result || { key: 'images', bytes: 0, count: 0 };
			t.bytes += blob.size;
			t.count++;
			meta.put(t);
		};
	};
	await done(tx);
}

/** Totals of the kept images: { bytes, count }. */
export async function imageTotals() {
	const { s } = await store('meta', 'readonly');
	const t = await req(s.get('images'));
	return t ? { bytes: t.bytes, count: t.count } : { bytes: 0, count: 0 };
}

/** How many of a camera's images (timestamps, ascending) are kept. */
export async function countKept(camera, frames) {
	if (!frames.length) return 0;
	const { s } = await store('images', 'readonly');
	const keys = await req(s.getAllKeys(IDBKeyRange.bound([camera, frames[0]], [camera, frames[frames.length - 1]])));
	const kept = new Set(keys.map(k => k[1]));
	let n = 0;
	for (const ts of frames) if (kept.has(ts)) n++;
	return n;
}

/** Deletes every kept image. */
export async function clearImages() {
	const db = await openDb();
	const tx = db.transaction(['images', 'meta'], 'readwrite');
	tx.objectStore('images').clear();
	tx.objectStore('meta').clear();
	await done(tx);
}

/** Storage used and available to this site, in bytes ({ usage, quota }; either may be undefined). */
export async function estimate() {
	try { return await navigator.storage.estimate(); }
	catch { return {}; }
}
