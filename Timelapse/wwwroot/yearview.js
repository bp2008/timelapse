// Full-year calendar: all twelve months of one year at once, sized to fill the window.  Days with images are buttons;
// days without are plain text.  Uses the day masks held by the month calendar (Calendar).
import { el, icon, iconButton } from './util.js';

const pad = (n) => String(n).padStart(2, '0');
const dayStr = (y, m, d) => y + '-' + pad(m) + '-' + pad(d);
const daysIn = (y, m) => new Date(Date.UTC(y, m, 0)).getUTCDate();

// Month block geometry in units of one day cell (u): 7 columns plus padding wide; a title row, a weekday row and six week
// rows tall.  Gaps between blocks are also in units of u.
const BLOCK_W = 7.6, BLOCK_H = 8.9, GAP_X = 1.0, GAP_Y = 0.5;
const COLUMN_CHOICES = [1, 2, 3, 4, 6, 12];
const MAX_CELL = 64;   // px; larger cells just look bloated
const MIN_CELL = 12;   // px; below this, use fewer columns and scroll instead (phones still fit the whole year)

/** Picks the column count (and cell size in px) that makes the twelve months as large as possible within w x h. */
export function fitYear(w, h) {
	let best = { cols: 3, cell: 0, scroll: false };
	for (const cols of COLUMN_CHOICES) {
		const rows = Math.ceil(12 / cols);
		const cell = Math.min(w / (cols * BLOCK_W + (cols - 1) * GAP_X), h / (rows * BLOCK_H + (rows - 1) * GAP_Y));
		if (cell > best.cell) best = { cols, cell, scroll: false };
	}
	if (best.cell < MIN_CELL) {
		// Too small to tap: as many columns as fit the width at a usable size, scrolling vertically.
		let cols = 1;
		for (const c of COLUMN_CHOICES) if (w / (c * BLOCK_W + (c - 1) * GAP_X) >= MIN_CELL) cols = c;
		best = { cols, cell: Math.min(w / (cols * BLOCK_W + (cols - 1) * GAP_X), 40), scroll: true };
	}
	best.cell = Math.max(8, Math.min(MAX_CELL, Math.floor(best.cell * 4) / 4));
	return best;
}

export class YearView {
	/**
	 * @param calendar the month Calendar, whose day masks (hasDay, monthKeys) say which days have images
	 * @param onPick called with "yyyy-MM-dd" when a day is chosen
	 */
	constructor({ calendar, onPick }) {
		this.calendar = calendar;
		this.onPick = onPick;
		this.year = null;
		this.selected = null;
		this.prevBtn = iconButton('prev', 'Previous year with images (Page Up)', () => this.goYear(this.adjacentYear(-1)));
		this.nextBtn = iconButton('next', 'Next year with images (Page Down)', () => this.goYear(this.adjacentYear(1)));
		this.yearSel = el('select', { class: 'yv-year', 'aria-label': 'Year' });
		this.yearSel.addEventListener('change', () => this.goYear(+this.yearSel.value));
		this.summary = el('span', { class: 'yv-summary' });
		const close = iconButton('close', 'Close (Esc)', () => this.close(), 'yv-close');
		const head = el('div', { class: 'yv-head' }, this.prevBtn, this.yearSel, this.nextBtn, this.summary, close);
		this.months = el('div', { class: 'yv-months' });
		this.body = el('div', { class: 'yv-body' }, this.months);
		this.element = el('dialog', { class: 'yearview', 'aria-label': 'Choose a date' }, head, this.body);
		this.element.addEventListener('keydown', e => this.onKey(e));
		this.element.addEventListener('close', () => { if (this.returnFocus) this.returnFocus.focus(); });
		this.months.addEventListener('click', e => {
			const b = e.target.closest('button.yv-day');
			if (b) { this.close(); this.onPick(b.dataset.day); }
		});
		this.months.addEventListener('focusin', e => {
			if (e.target.classList.contains('yv-day')) this.setRoving(e.target);
		});
		new ResizeObserver(() => { if (this.isOpen) this.layout(); }).observe(this.body);
	}

	get isOpen() { return this.element.open; }

	open(selectedDay, returnFocus) {
		this.selected = selectedDay;
		this.returnFocus = returnFocus;
		this.year = +selectedDay.substring(0, 4);
		this.render();
		this.element.showModal();
		this.layout();
		this.focusDay(this.selected) || this.focusFirst();
	}

	close() {
		if (this.isOpen) this.element.close();
	}

	/** Re-renders after the day masks changed (e.g. they finished loading). */
	refresh() {
		if (this.isOpen) { this.render(); this.layout(); }
	}

	years() {
		return [...new Set(this.calendar.monthKeys.map(k => +k.substring(0, 4)))];
	}

	adjacentYear(dir) {
		const ys = this.years();
		if (dir < 0) { for (let i = ys.length - 1; i >= 0; i--) if (ys[i] < this.year) return ys[i]; }
		else { for (const y of ys) if (y > this.year) return y; }
		return null;
	}

	goYear(y) {
		if (!y || y === this.year) return;
		this.year = y;
		this.render();
		this.layout();
		this.focusDay(this.selected) || this.focusFirst();
	}

	render() {
		const y = this.year;
		const ys = this.years();
		if (!ys.includes(y)) { ys.push(y); ys.sort((a, b) => a - b); }
		this.yearSel.replaceChildren(...ys.map(yr => el('option', { value: String(yr), text: String(yr), selected: yr === y })));
		this.prevBtn.disabled = !this.adjacentYear(-1);
		this.nextBtn.disabled = !this.adjacentYear(1);

		const monthFmt = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', month: 'long' });
		const longFmt = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', weekday: 'long', year: 'numeric', month: 'long', day: 'numeric' });
		const wdFmt = new Intl.DateTimeFormat(undefined, { weekday: 'narrow', timeZone: 'UTC' });
		const weekdays = [];
		for (let i = 0; i < 7; i++) weekdays.push(wdFmt.format(new Date(Date.UTC(2023, 0, 1 + i))));
		const now = new Date();
		const todayStr = dayStr(now.getFullYear(), now.getMonth() + 1, now.getDate());

		let total = 0;
		const blocks = [];
		for (let m = 1; m <= 12; m++) {
			const grid = el('div', { class: 'yv-grid' });
			for (const w of weekdays) grid.append(el('span', { class: 'yv-wd', 'aria-hidden': 'true', text: w }));
			const firstDow = new Date(Date.UTC(y, m - 1, 1)).getUTCDay();
			for (let i = 0; i < firstDow; i++) grid.append(el('span', { class: 'yv-pad' }));
			let count = 0;
			for (let d = 1, n = daysIn(y, m); d <= n; d++) {
				const ds = dayStr(y, m, d);
				const cls = (ds === this.selected ? ' selected' : '') + (ds === todayStr ? ' today' : '');
				if (this.calendar.hasDay(y, m, d)) {
					count++;
					grid.append(el('button', {
						type: 'button', class: 'yv-day' + cls, text: String(d), tabindex: '-1', 'data-day': ds,
						'aria-label': longFmt.format(new Date(Date.UTC(y, m - 1, d))),
						'aria-current': ds === this.selected ? 'date' : null,
					}));
				}
				else
					grid.append(el('span', { class: 'yv-day off' + cls, text: String(d), 'aria-hidden': 'true' }));
			}
			total += count;
			const name = monthFmt.format(new Date(Date.UTC(y, m - 1, 1)));
			blocks.push(el('section', { class: 'yv-month' + (count ? '' : ' no-images'), role: 'group', 'aria-label': name + (count ? '' : ', no images') },
				el('h3', { class: 'yv-title', text: name }), grid));
		}
		this.months.replaceChildren(...blocks);
		this.summary.textContent = total === 1 ? '1 day with images' : total + ' days with images';
		const first = this.months.querySelector('button.yv-day');
		if (first) first.tabIndex = 0;
	}

	/** Sizes the cells so the year fills the available space. */
	layout() {
		const cs = getComputedStyle(this.body);
		const w = this.body.clientWidth - parseFloat(cs.paddingLeft) - parseFloat(cs.paddingRight);
		const h = this.body.clientHeight - parseFloat(cs.paddingTop) - parseFloat(cs.paddingBottom);
		if (w <= 0 || h <= 0) return;
		const fit = fitYear(w, h);
		this.element.style.setProperty('--u', fit.cell + 'px');
		this.months.style.gridTemplateColumns = 'repeat(' + fit.cols + ', auto)';
		this.body.classList.toggle('scroll', fit.scroll);
	}

	setRoving(b) {
		for (const x of this.months.querySelectorAll('button.yv-day[tabindex="0"]')) if (x !== b) x.tabIndex = -1;
		b.tabIndex = 0;
	}

	focusDay(ds) {
		const b = ds && this.months.querySelector('button[data-day="' + ds + '"]');
		if (!b) return false;
		this.setRoving(b);
		b.focus();
		return true;
	}

	focusFirst() {
		const b = this.months.querySelector('button.yv-day');
		if (b) { this.setRoving(b); b.focus(); }
	}

	/** Moves focus from a day by a number of days, skipping days without images (crossing into other years if needed). */
	moveFocus(from, step) {
		const t = new Date(Date.UTC(+from.substring(0, 4), +from.substring(5, 7) - 1, +from.substring(8, 10)));
		const dir = Math.sign(step);
		const keys = this.calendar.monthKeys;
		if (!keys.length) return;
		t.setUTCDate(t.getUTCDate() + step);
		for (let i = 0; i < 4000; i++) {
			const yy = t.getUTCFullYear(), mm = t.getUTCMonth() + 1, dd = t.getUTCDate();
			const mk = yy + '-' + pad(mm);
			if (mk < keys[0] || mk > keys[keys.length - 1]) return;
			if (this.calendar.hasDay(yy, mm, dd)) {
				if (yy !== this.year) { this.year = yy; this.render(); this.layout(); }
				this.focusDay(dayStr(yy, mm, dd));
				return;
			}
			t.setUTCDate(t.getUTCDate() + dir);
		}
	}

	onKey(e) {
		const cur = document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.day : null;
		const deltas = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 };
		if (e.key in deltas && cur) {
			e.preventDefault();
			this.moveFocus(cur, deltas[e.key]);
		}
		else if (e.key === 'PageUp' || e.key === 'PageDown') {
			e.preventDefault();
			this.goYear(this.adjacentYear(e.key === 'PageUp' ? -1 : 1));
		}
		else if ((e.key === 'Home' || e.key === 'End') && cur) {
			e.preventDefault();
			const all = this.months.querySelectorAll('button.yv-day');
			const b = all[e.key === 'Home' ? 0 : all.length - 1];
			if (b) { this.setRoving(b); b.focus(); }
		}
		// Escape closes the dialog natively.  Keys must not reach the viewer's shortcuts behind it.
		e.stopPropagation();
	}
}
