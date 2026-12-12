// A minimal MP4 (ISO BMFF) writer for one H.264 or H.265 video track, used by video export.  The encoded samples are
// stored as Blobs (in IndexedDB) and only the header is built here, so the file is assembled without reading the video
// data into memory: the result is a Blob made of the header followed by the stored Blobs.
//
// Layout: ftyp, moov (sample tables), mdat (each stored segment is one chunk).  The moov box comes first, so players can
// start before the whole file is read ("fast start").

const enc = new TextEncoder();

/** Concatenates byte arrays. */
function concat(parts) {
	let n = 0;
	for (const p of parts) n += p.length;
	const out = new Uint8Array(n);
	let o = 0;
	for (const p of parts) { out.set(p, o); o += p.length; }
	return out;
}

/** Big-endian unsigned integers of the given byte widths, e.g. u(4, x). */
function u(bytes, value) {
	const a = new Uint8Array(bytes);
	let v = BigInt(Math.round(value));
	for (let i = bytes - 1; i >= 0; i--) { a[i] = Number(v & 0xffn); v >>= 8n; }
	return a;
}

function fourcc(s) { return enc.encode(s); }

function box(type, ...payload) {
	const body = concat(payload);
	return concat([u(4, body.length + 8), fourcc(type), body]);
}

function fullBox(type, version, flags, ...payload) {
	return box(type, u(1, version), u(3, flags), ...payload);
}

/** A big-endian array of 32-bit values (for sample tables, which can have millions of entries). */
function u32s(values) {
	const a = new Uint8Array(values.length * 4);
	const v = new DataView(a.buffer);
	for (let i = 0; i < values.length; i++) v.setUint32(i * 4, values[i]);
	return a;
}

// ------------------------------------------------------------------ codec levels

// H.264 levels: [level_idc, max macroblocks per frame, max macroblocks per second]
const AVC_LEVELS = [[30, 1620, 40500], [31, 3600, 108000], [32, 5120, 216000], [40, 8192, 245760], [42, 8704, 522240], [50, 22080, 589824],
	[51, 36864, 983040], [52, 36864, 2073600], [60, 139264, 4177920], [61, 139264, 8355840], [62, 139264, 16711680]];
// H.265 levels: [general_level_idc, max luma samples per picture, max luma samples per second]
const HEVC_LEVELS = [[93, 983040, 33177600], [120, 2228224, 66846720], [123, 2228224, 133693440], [150, 8912896, 267386880], [153, 8912896, 534773760],
	[156, 8912896, 1069547520], [180, 35651584, 1069547520], [183, 35651584, 2139095040], [186, 35651584, 4278190080]];

/** The lowest level (level_idc, e.g. 51 or 153) that allows a picture size at a frame rate. */
export function codecLevel(codec, w, h, fps) {
	if (codec === 'hevc') {
		const ps = w * h;
		return (HEVC_LEVELS.find(l => ps <= l[1] && ps * fps <= l[2]) || HEVC_LEVELS[HEVC_LEVELS.length - 1])[0];
	}
	const mbs = Math.ceil(w / 16) * Math.ceil(h / 16);
	return (AVC_LEVELS.find(l => mbs <= l[1] && mbs * fps <= l[2]) || AVC_LEVELS[AVC_LEVELS.length - 1])[0];
}

/** The index in a NAL unit of its RBSP byte number n (counted from start), skipping emulation prevention bytes. */
function rbspIndex(nal, start, n) {
	let zeros = 0;
	for (let i = start; i < nal.length; i++) {
		const b = nal[i];
		if (zeros >= 2 && b === 3) { zeros = 0; continue; }
		if (n-- === 0) return i;
		zeros = b === 0 ? zeros + 1 : 0;
	}
	return -1;
}

/**
 * A copy of an avcC / hvcC record whose level is at least what the picture size and frame rate need, in the record and
 * in its parameter sets.  The encoder is told a lower frame rate than the video's (see export.js), so the level it writes
 * can be too low for the video as played.  Levels are only raised.  (Level values are 9 or more, so writing one can't
 * create a start code or need emulation prevention.)
 */
export function withLevel(codec, desc, w, h, fps) {
	const d = desc.slice();
	const need = codecLevel(codec, w, h, fps);
	const raise = i => { if (i >= 0 && i < d.length && d[i] < need) d[i] = need; };
	try {
		if (codec === 'hevc') {
			if (d.length < 23) return desc;
			raise(12); // general_level_idc
			let o = 23;
			for (let a = d[22]; a > 0; a--) {
				const type = d[o] & 0x3f, count = (d[o + 1] << 8) | d[o + 2];
				o += 3;
				for (let k = 0; k < count; k++) {
					const len = (d[o] << 8) | d[o + 1], nal = o + 2;
					// profile_tier_level's general_level_idc: RBSP byte 15 of a VPS, 12 of an SPS (after the 2-byte NAL header).
					if (type === 32) raise(rbspIndex(d.subarray(0, nal + len), nal + 2, 15));
					else if (type === 33) raise(rbspIndex(d.subarray(0, nal + len), nal + 2, 12));
					o = nal + len;
				}
			}
		}
		else {
			if (d.length < 7) return desc;
			raise(3); // AVCLevelIndication
			let o = 6;
			for (let k = d[5] & 0x1f; k > 0; k--) {
				const len = (d[o] << 8) | d[o + 1];
				raise(o + 2 + 3); // the SPS's level_idc: after the NAL header, profile_idc and the constraint flags
				o += 2 + len;
			}
		}
	}
	catch { return desc; }
	return d;
}

const MATRIX = concat([u(4, 0x00010000), u(4, 0), u(4, 0), u(4, 0), u(4, 0x00010000), u(4, 0), u(4, 0), u(4, 0), u(4, 0x40000000)]);

/**
 * Builds the MP4 file.
 * track: { codec: 'avc' | 'hevc', width, height, fps (integer), descs: [Uint8Array] (avcC / hvcC payloads) }
 * segments: in order, each { data: Blob, sizes: Uint32Array, keys: Uint8Array (1 = key frame), frames: Uint32Array
 *   (each sample's frame number, in decode order), desc: index into descs }
 * Returns a Blob of type video/mp4.
 */
export function buildMp4(track, segments) {
	const timescale = track.fps * 1000; // one frame = 1000 ticks
	const sampleCount = segments.reduce((n, s) => n + s.sizes.length, 0);
	let dataBytes = 0;
	for (const s of segments) dataBytes += s.data.size;

	// Composition offsets: samples are stored in decode order; a sample's presentation time is its frame number.  Encoders
	// without B-frames (the usual case for WebCodecs) produce no offsets at all.
	const offsets = new Int32Array(sampleCount);
	let k = 0, minOffset = 0, anyOffset = false;
	for (const s of segments)
		for (let i = 0; i < s.frames.length; i++, k++) {
			const off = s.frames[i] - k;
			offsets[k] = off;
			if (off) anyOffset = true;
			if (off < minOffset) minOffset = off;
		}
	const shift = -minOffset; // offsets must not be negative (ctts version 0); an edit list hides the delay

	const ftyp = box('ftyp', fourcc('isom'), u(4, 0x200), fourcc('isom'), fourcc('iso2'), fourcc(track.codec === 'hevc' ? 'hvc1' : 'avc1'), fourcc('mp41'));
	const durationTicks = sampleCount * 1000;
	const durationMs = Math.round(sampleCount * 1000 / track.fps);

	const moovFor = (use64, firstChunkOffset) => {
		const chunkOffsets = [];
		let off = firstChunkOffset;
		for (const s of segments) { chunkOffsets.push(off); off += s.data.size; }
		return buildMoov(track, segments, { timescale, durationTicks, durationMs, sampleCount, offsets: anyOffset ? offsets : null, shift, use64, chunkOffsets });
	};
	// The moov box's size doesn't depend on the offsets' values, only on their width.
	let use64 = false;
	let moovSize = moovFor(false, 0).length;
	if (ftyp.length + moovSize + 16 + dataBytes > 0xffffffff) {
		use64 = true;
		moovSize = moovFor(true, 0).length;
	}
	const mdatHeader = ftyp.length + moovSize + 8 + dataBytes > 0xffffffff
		? concat([u(4, 1), fourcc('mdat'), u(8, 16 + dataBytes)])
		: concat([u(4, 8 + dataBytes), fourcc('mdat')]);
	const moov = moovFor(use64, ftyp.length + moovSize + mdatHeader.length);
	return new Blob([ftyp, moov, mdatHeader, ...segments.map(s => s.data)], { type: 'video/mp4' });
}

function buildMoov(track, segments, t) {
	const long = t.durationTicks > 0xffffffff || t.durationMs > 0xffffffff;
	const mvhd = long
		? fullBox('mvhd', 1, 0, u(8, 0), u(8, 0), u(4, 1000), u(8, t.durationMs), u(4, 0x00010000), u(2, 0x0100), u(10, 0), MATRIX, u(24, 0), u(4, 2))
		: fullBox('mvhd', 0, 0, u(4, 0), u(4, 0), u(4, 1000), u(4, t.durationMs), u(4, 0x00010000), u(2, 0x0100), u(10, 0), MATRIX, u(24, 0), u(4, 2));
	const tkhd = long
		? fullBox('tkhd', 1, 3, u(8, 0), u(8, 0), u(4, 1), u(4, 0), u(8, t.durationMs), u(8, 0), u(2, 0), u(2, 0), u(2, 0), u(2, 0), MATRIX, u(4, track.width * 65536), u(4, track.height * 65536))
		: fullBox('tkhd', 0, 3, u(4, 0), u(4, 0), u(4, 1), u(4, 0), u(4, t.durationMs), u(8, 0), u(2, 0), u(2, 0), u(2, 0), u(2, 0), MATRIX, u(4, track.width * 65536), u(4, track.height * 65536));
	const edts = t.shift > 0
		? box('edts', fullBox('elst', long ? 1 : 0, 0, u(4, 1), u(long ? 8 : 4, t.durationMs), u(long ? 8 : 4, t.shift * 1000), u(4, 0x00010000)))
		: new Uint8Array(0);
	const mdhd = long
		? fullBox('mdhd', 1, 0, u(8, 0), u(8, 0), u(4, t.timescale), u(8, t.durationTicks), u(2, 0x55c4), u(2, 0))
		: fullBox('mdhd', 0, 0, u(4, 0), u(4, 0), u(4, t.timescale), u(4, t.durationTicks), u(2, 0x55c4), u(2, 0));
	const hdlr = fullBox('hdlr', 0, 0, u(4, 0), fourcc('vide'), u(12, 0), enc.encode('VideoHandler\0'));
	const vmhd = fullBox('vmhd', 0, 1, u(8, 0));
	const dinf = box('dinf', fullBox('dref', 0, 0, u(4, 1), fullBox('url ', 0, 1)));
	const stbl = box('stbl', stsd(track), stts(t), t.offsets ? ctts(t.offsets, t.shift) : new Uint8Array(0), stss(segments, t.sampleCount),
		stsc(segments), stsz(segments, t.sampleCount), chunkOffsets(t.chunkOffsets, t.use64));
	const minf = box('minf', vmhd, dinf, stbl);
	const mdia = box('mdia', mdhd, hdlr, minf);
	return box('moov', mvhd, box('trak', tkhd, edts, mdia));
}

function stsd(track) {
	const type = track.codec === 'hevc' ? 'hvc1' : 'avc1';
	const configType = track.codec === 'hevc' ? 'hvcC' : 'avcC';
	const entries = track.descs.map(d => box(type,
		u(6, 0), u(2, 1),                      // reserved, data_reference_index
		u(16, 0),                              // pre_defined, reserved
		u(2, track.width), u(2, track.height),
		u(4, 0x00480000), u(4, 0x00480000),    // 72 dpi
		u(4, 0), u(2, 1),                      // reserved, frame_count
		u(32, 0),                              // compressorname
		u(2, 0x0018), u(2, 0xffff),            // depth, pre_defined = -1
		box(configType, withLevel(track.codec, d, track.width, track.height, track.fps)),
		box('pasp', u(4, 1), u(4, 1))));
	return fullBox('stsd', 0, 0, u(4, entries.length), ...entries);
}

function stts(t) {
	return fullBox('stts', 0, 0, u(4, 1), u(4, t.sampleCount), u(4, 1000));
}

function ctts(offsets, shift) {
	const runs = [];
	for (let i = 0; i < offsets.length; i++) {
		const v = (offsets[i] + shift) * 1000;
		if (runs.length && runs[runs.length - 1][1] === v) runs[runs.length - 1][0]++;
		else runs.push([1, v]);
	}
	return fullBox('ctts', 0, 0, u(4, runs.length), u32s(runs.flat()));
}

function stss(segments, sampleCount) {
	const keys = [];
	let n = 1;
	for (const s of segments)
		for (let i = 0; i < s.keys.length; i++, n++)
			if (s.keys[i]) keys.push(n);
	if (keys.length === sampleCount) return new Uint8Array(0); // every sample is a sync sample: the box is left out
	return fullBox('stss', 0, 0, u(4, keys.length), u32s(keys));
}

function stsc(segments) {
	const rows = [];
	segments.forEach((s, i) => {
		const last = rows[rows.length - 1];
		if (last && last[1] === s.sizes.length && last[2] === s.desc + 1) return;
		rows.push([i + 1, s.sizes.length, s.desc + 1]);
	});
	return fullBox('stsc', 0, 0, u(4, rows.length), u32s(rows.flat()));
}

function stsz(segments, sampleCount) {
	const sizes = new Uint32Array(sampleCount);
	let o = 0;
	for (const s of segments) { sizes.set(s.sizes, o); o += s.sizes.length; }
	return fullBox('stsz', 0, 0, u(4, 0), u(4, sampleCount), u32s(sizes));
}

function chunkOffsets(offsets, use64) {
	if (!use64) return fullBox('stco', 0, 0, u(4, offsets.length), u32s(offsets));
	return fullBox('co64', 0, 0, u(4, offsets.length), concat(offsets.map(o => u(8, o))));
}
