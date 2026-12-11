// A 24-hour timeline for one day.  Each frame is drawn as a tick, so gaps (camera offline, night-only cameras) are visible.
// Dragging or clicking seeks to the nearest frame.
import { el, secondsOf, clamp } from './util.js';

export class Timeline {
	constructor({ onSeek, formatLabel }) {
		this.onSeek = onSeek;
		this.formatLabel = formatLabel;
		this.frames = [];
		this.secs = [];
		this.index = -1;
		this.canvas = el('canvas', { class: 'tl-canvas', 'aria-hidden': 'true' });
		this.thumb = el('div', { class: 'tl-thumb', 'aria-hidden': 'true' });
		this.hover = el('div', { class: 'tl-hover', 'aria-hidden': 'true' });
		this.hover.hidden = true;
		const hours = el('div', { class: 'tl-hours', 'aria-hidden': 'true' });
		for (const h of [0, 3, 6, 9, 12, 15, 18, 21, 24]) {
			const label = el('span', { text: String(h).padStart(2, '0') });
			label.style.left = (h / 24 * 100) + '%';
			if (h % 6 !== 0) label.classList.add('minor');
			hours.append(label);
		}
		this.track = el('div', { class: 'tl-track' }, this.canvas, this.thumb, this.hover);
		this.element = el('div', { class: 'timeline', role: 'slider', tabindex: '0', 'aria-label': 'Time of day', 'aria-valuemin': '0' }, this.track, hours);

		this.track.addEventListener('pointerdown', e => {
			if (e.button !== 0 && e.pointerType === 'mouse') return;
			this.track.setPointerCapture(e.pointerId);
			this.dragging = true;
			this.element.classList.add('dragging');
			this.seekToX(e.clientX, false);
		});
		this.track.addEventListener('pointermove', e => {
			this.showHover(e.clientX);
			if (this.dragging) this.seekToX(e.clientX, false);
		});
		const end = (e) => {
			if (!this.dragging) return;
			this.dragging = false;
			this.element.classList.remove('dragging');
			this.seekToX(e.clientX, true);
		};
		this.track.addEventListener('pointerup', end);
		this.track.addEventListener('pointercancel', end);
		this.track.addEventListener('pointerleave', () => { if (!this.dragging) this.hover.hidden = true; });
		new ResizeObserver(() => this.draw()).observe(this.track);
	}

	setFrames(frames) {
		this.frames = frames;
		this.secs = frames.map(secondsOf);
		this.element.setAttribute('aria-valuemax', String(Math.max(0, frames.length - 1)));
		this.draw();
	}

	setIndex(i) {
		this.index = i;
		if (i >= 0 && i < this.secs.length) {
			this.thumb.hidden = false;
			this.thumb.style.left = (this.secs[i] / 86400 * 100) + '%';
			this.element.setAttribute('aria-valuenow', String(i));
			this.element.setAttribute('aria-valuetext', this.formatLabel(this.frames[i]));
		}
		else
			this.thumb.hidden = true;
	}

	nearestIndex(sec) {
		const s = this.secs;
		if (s.length === 0) return -1;
		let lo = 0, hi = s.length - 1;
		while (lo < hi) {
			const mid = (lo + hi) >> 1;
			if (s[mid] < sec) lo = mid + 1; else hi = mid;
		}
		if (lo > 0 && Math.abs(s[lo - 1] - sec) <= Math.abs(s[lo] - sec)) lo--;
		return lo;
	}

	secAtX(clientX) {
		const r = this.track.getBoundingClientRect();
		return clamp((clientX - r.left) / r.width, 0, 1) * 86400;
	}

	seekToX(clientX, final) {
		const i = this.nearestIndex(this.secAtX(clientX));
		if (i >= 0) this.onSeek(i, final);
	}

	showHover(clientX) {
		const i = this.nearestIndex(this.secAtX(clientX));
		if (i < 0) { this.hover.hidden = true; return; }
		this.hover.hidden = false;
		this.hover.textContent = this.formatLabel(this.frames[i]);
		this.hover.style.left = (this.secs[i] / 86400 * 100) + '%';
	}

	draw() {
		const c = this.canvas;
		const r = this.track.getBoundingClientRect();
		const dpr = window.devicePixelRatio || 1;
		const w = Math.max(1, Math.round(r.width * dpr)), h = Math.max(1, Math.round(r.height * dpr));
		if (c.width !== w || c.height !== h) { c.width = w; c.height = h; }
		const ctx = c.getContext('2d');
		ctx.clearRect(0, 0, w, h);
		// Hour grid.
		ctx.fillStyle = 'rgba(255,255,255,0.08)';
		for (let hr = 1; hr < 24; hr++) {
			const x = Math.round(hr / 24 * w);
			ctx.fillRect(x, hr % 6 === 0 ? 0 : Math.round(h * 0.55), Math.max(1, Math.round(dpr)), h);
		}
		// Frame ticks, merged per device pixel column.
		ctx.fillStyle = 'rgba(90,169,255,0.85)';
		const top = Math.round(h * 0.2), height = Math.round(h * 0.6);
		let lastX = -1;
		for (const s of this.secs) {
			const x = Math.floor(s / 86400 * w);
			if (x === lastX) continue;
			lastX = x;
			ctx.fillRect(x, top, Math.max(1, Math.round(dpr)), height);
		}
	}
}
