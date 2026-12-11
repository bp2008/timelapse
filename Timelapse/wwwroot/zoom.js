// Zoom and pan for the viewer image: mouse wheel (anchored at the cursor), drag, pinch, double-click/double-tap, keyboard.
// When not zoomed, a horizontal swipe calls onSwipe(-1|1) and a single tap calls onTap().
import { clamp } from './util.js';

const MAX_ZOOM = 16;

export class ZoomPan {
	constructor(stage, { onSwipe, onTap, onChange } = {}) {
		this.stage = stage;
		this.img = null;
		this.onSwipe = onSwipe;
		this.onTap = onTap;
		this.onChange = onChange;
		this.scale = 1; // relative to "fit"
		this.x = 0;
		this.y = 0;
		this.nw = 0;
		this.nh = 0;
		this.pointers = new Map();
		this.gesture = null;
		this.lastTap = 0;

		stage.addEventListener('wheel', e => this.onWheel(e), { passive: false });
		stage.addEventListener('pointerdown', e => this.onPointerDown(e));
		stage.addEventListener('pointermove', e => this.onPointerMove(e));
		stage.addEventListener('pointerup', e => this.onPointerUp(e));
		stage.addEventListener('pointercancel', e => this.onPointerUp(e, true));
		stage.addEventListener('dblclick', e => {
			if (e.pointerType === 'touch') return;
			this.toggleAt(e.clientX, e.clientY);
		});
		new ResizeObserver(() => this.layout(true)).observe(stage);
	}

	get zoomed() { return this.scale > 1.001; }

	/** Base scale that fits the whole image in the stage. */
	baseScale() {
		const r = this.stage.getBoundingClientRect();
		if (!this.nw || !this.nh || !r.width || !r.height) return 1;
		return Math.min(r.width / this.nw, r.height / this.nh);
	}

	/** Shows a (decoded) image element.  Keeps the zoom unless the image size changed. */
	attach(img) {
		this.img = img;
		const nw = img.naturalWidth, nh = img.naturalHeight;
		img.style.width = nw + 'px';
		img.style.height = nh + 'px';
		if (nw !== this.nw || nh !== this.nh) {
			this.nw = nw;
			this.nh = nh;
			this.reset();
		}
		else
			this.apply();
	}

	reset() {
		this.scale = 1;
		this.layout(false, true);
	}

	/** Recomputes the transform.  keepCenter: preserve the image point at the stage center (used on resize). */
	layout(keepCenter, recenter) {
		const r = this.stage.getBoundingClientRect();
		const s = this.baseScale() * this.scale;
		if (recenter || !this._lastS) {
			this.x = (r.width - this.nw * s) / 2;
			this.y = (r.height - this.nh * s) / 2;
		}
		else if (keepCenter && this._lastRect) {
			const cx = (this._lastRect.width / 2 - this.x) / this._lastS;
			const cy = (this._lastRect.height / 2 - this.y) / this._lastS;
			this.x = r.width / 2 - cx * s;
			this.y = r.height / 2 - cy * s;
		}
		this._lastRect = { width: r.width, height: r.height };
		this._lastS = s;
		this.constrain();
		this.apply();
	}

	constrain() {
		const r = this._lastRect;
		if (!r) return;
		const s = this.baseScale() * this.scale;
		const w = this.nw * s, h = this.nh * s;
		this.x = w <= r.width ? (r.width - w) / 2 : clamp(this.x, r.width - w, 0);
		this.y = h <= r.height ? (r.height - h) / 2 : clamp(this.y, r.height - h, 0);
	}

	apply() {
		if (!this.img) return;
		const s = this.baseScale() * this.scale;
		this._lastS = s;
		this.img.style.transform = 'translate(' + this.x + 'px,' + this.y + 'px) scale(' + s + ')';
		this.stage.classList.toggle('zoomed', this.zoomed);
		if (this.onChange) this.onChange(this.scale);
	}

	/** Zooms by a factor keeping the given client point fixed. */
	zoomAt(factor, clientX, clientY) {
		const r = this.stage.getBoundingClientRect();
		const px = clientX - r.left, py = clientY - r.top;
		const base = this.baseScale();
		const oldS = base * this.scale;
		const newScale = clamp(this.scale * factor, 1, MAX_ZOOM);
		const newS = base * newScale;
		const ix = (px - this.x) / oldS, iy = (py - this.y) / oldS;
		this.scale = newScale;
		this.x = px - ix * newS;
		this.y = py - iy * newS;
		this.constrain();
		this.apply();
	}

	zoomCenter(factor) {
		const r = this.stage.getBoundingClientRect();
		this.zoomAt(factor, r.left + r.width / 2, r.top + r.height / 2);
	}

	toggleAt(clientX, clientY) {
		if (this.zoomed) this.reset();
		else this.zoomAt(2.5, clientX, clientY);
	}

	panBy(dx, dy) {
		this.x += dx;
		this.y += dy;
		this.constrain();
		this.apply();
	}

	onWheel(e) {
		e.preventDefault();
		let dy = e.deltaY;
		if (e.deltaMode === 1) dy *= 16;
		else if (e.deltaMode === 2) dy *= 400;
		// Trackpad pinch arrives as ctrl+wheel with small deltas; scale it up a little.
		const k = e.ctrlKey ? 0.01 : 0.0015;
		this.zoomAt(Math.exp(-dy * k), e.clientX, e.clientY);
	}

	onPointerDown(e) {
		if (e.button !== 0 && e.pointerType === 'mouse') return;
		if (e.target.closest && e.target.closest('button, a, input, select')) return;
		this.stage.setPointerCapture(e.pointerId);
		this.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
		if (this.pointers.size === 1) {
			this.gesture = { type: 'pan', startX: e.clientX, startY: e.clientY, lastX: e.clientX, lastY: e.clientY, t: performance.now(), moved: false, pointerType: e.pointerType };
		}
		else if (this.pointers.size === 2) {
			const [a, b] = [...this.pointers.values()];
			this.gesture = { type: 'pinch', dist: Math.hypot(a.x - b.x, a.y - b.y), cx: (a.x + b.x) / 2, cy: (a.y + b.y) / 2, moved: true };
		}
	}

	onPointerMove(e) {
		if (!this.pointers.has(e.pointerId)) return;
		this.pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
		const g = this.gesture;
		if (!g) return;
		if (g.type === 'pan') {
			const dx = e.clientX - g.lastX, dy = e.clientY - g.lastY;
			g.lastX = e.clientX;
			g.lastY = e.clientY;
			if (Math.abs(e.clientX - g.startX) + Math.abs(e.clientY - g.startY) > 6) g.moved = true;
			if (this.zoomed) this.panBy(dx, dy);
		}
		else if (g.type === 'pinch' && this.pointers.size >= 2) {
			const [a, b] = [...this.pointers.values()];
			const dist = Math.hypot(a.x - b.x, a.y - b.y);
			const cx = (a.x + b.x) / 2, cy = (a.y + b.y) / 2;
			if (g.dist > 0) this.zoomAt(dist / g.dist, cx, cy);
			this.panBy(cx - g.cx, cy - g.cy);
			g.dist = dist;
			g.cx = cx;
			g.cy = cy;
		}
	}

	onPointerUp(e, cancelled) {
		if (!this.pointers.has(e.pointerId)) return;
		this.pointers.delete(e.pointerId);
		const g = this.gesture;
		if (this.pointers.size === 1 && g && g.type === 'pinch') {
			// Continue as a pan with the remaining finger.
			const [p] = [...this.pointers.values()];
			this.gesture = { type: 'pan', startX: p.x, startY: p.y, lastX: p.x, lastY: p.y, t: performance.now(), moved: true, pointerType: 'touch' };
			return;
		}
		if (this.pointers.size > 0) return;
		this.gesture = null;
		if (!g || g.type !== 'pan' || cancelled) return;
		const dx = e.clientX - g.startX, dy = e.clientY - g.startY;
		const dt = performance.now() - g.t;
		if (!this.zoomed && g.pointerType !== 'mouse' && Math.abs(dx) > 50 && Math.abs(dx) > Math.abs(dy) * 1.5 && dt < 800) {
			if (this.onSwipe) this.onSwipe(dx < 0 ? 1 : -1);
			return;
		}
		if (!g.moved && g.pointerType !== 'mouse') {
			const now = performance.now();
			if (now - this.lastTap < 300) {
				this.lastTap = 0;
				clearTimeout(this.tapTimer);
				this.toggleAt(e.clientX, e.clientY);
			}
			else {
				this.lastTap = now;
				this.tapTimer = setTimeout(() => { if (this.onTap) this.onTap(); }, 300);
			}
		}
	}
}
