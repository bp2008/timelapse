// Video export jobs and their encoded output, kept in IndexedDB so an export survives a reload or a closed browser and
// can be resumed later.  Large data (the encoded video) is stored as Blobs, which browsers keep on disk.
//
// Stores:
//   jobs      { id, ...settings and progress }  (see export.js)
//   frames    { id, list: ["yyyyMMddHHmmss", ...] }  the images of a job, in order
//   segments  { job, index, data: Blob, sizes, keys, frames, desc }  encoded video; each starts with a key frame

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
			const r = indexedDB.open(DB_NAME, 1);
			r.onupgradeneeded = () => {
				const db = r.result;
				db.createObjectStore('jobs', { keyPath: 'id' });
				db.createObjectStore('frames', { keyPath: 'id' });
				db.createObjectStore('segments', { keyPath: ['job', 'index'] });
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

/** Deletes a job and everything stored for it. */
export async function deleteJob(id) {
	const db = await openDb();
	const tx = db.transaction(['jobs', 'frames', 'segments'], 'readwrite');
	tx.objectStore('jobs').delete(id);
	tx.objectStore('frames').delete(id);
	tx.objectStore('segments').delete(IDBKeyRange.bound([id, 0], [id, Infinity]));
	await done(tx);
}

/** Deletes every job. */
export async function clearAll() {
	const db = await openDb();
	const tx = db.transaction(['jobs', 'frames', 'segments'], 'readwrite');
	for (const n of ['jobs', 'frames', 'segments']) tx.objectStore(n).clear();
	await done(tx);
}

/** Storage used and available to this site, in bytes ({ usage, quota }; either may be undefined). */
export async function estimate() {
	try { return await navigator.storage.estimate(); }
	catch { return {}; }
}
