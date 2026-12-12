// Date picker popover.  Only days that have images are selectable; month arrows skip months without images.
import { el, icon, formatMonth } from './util.js';

const pad = (n) => String(n).padStart(2, '0');
const dayStr = (y, m, d) => y + '-' + pad(m) + '-' + pad(d);
const monthStr = (y, m) => y + '-' + pad(m);
const daysIn = (y, m) => new Date(Date.UTC(y, m, 0)).getUTCDate();

export class Calendar {
	constructor({ onPick, onYearView }) {
		this.onPick = onPick;
		this.onYearView = onYearView;
		this.months = {}; // "yyyy-MM" -> bitmask of days with images
		this.monthKeys = [];
		this.view = null; // { y, m }
		this.selected = null;
		this.element = el('div', { class: 'calendar', role: 'dialog', 'aria-label': 'Choose a date' });
		this.element.hidden = true;
		this.element.addEventListener('keydown', e => this.onKey(e));
		document.addEventListener('pointerdown', e => {
			if (!this.element.hidden && !this.element.contains(e.target) && !(this.anchor && this.anchor.contains(e.target)))
				this.close();
		});
	}

	setMonths(months) {
		this.months = months || {};
		this.monthKeys = Object.keys(this.months).sort();
		if (!this.element.hidden) this.render();
	}

	/** Adds a day (e.g. a new day appeared while watching live). */
	addDay(day) {
		const k = day.substring(0, 7);
		const d = +day.substring(8, 10);
		const had = k in this.months;
		this.months[k] = (this.months[k] || 0) | (1 << (d - 1));
		if (!had) this.monthKeys = Object.keys(this.months).sort();
	}

	hasDay(y, m, d) {
		const mask = this.months[monthStr(y, m)];
		return !!mask && (mask & (1 << (d - 1))) !== 0;
	}

	get isOpen() { return !this.element.hidden; }

	open(anchor, selectedDay) {
		this.anchor = anchor;
		this.selected = selectedDay;
		const y = +selectedDay.substring(0, 4), m = +selectedDay.substring(5, 7);
		this.view = { y, m };
		this.element.hidden = false;
		anchor.setAttribute('aria-expanded', 'true');
		this.render();
		const sel = this.element.querySelector('.cal-day.selected') || this.element.querySelector('.cal-day:not([disabled])');
		if (sel) sel.focus();
	}

	close() {
		if (this.element.hidden) return;
		this.element.hidden = true;
		if (this.anchor) {
			this.anchor.setAttribute('aria-expanded', 'false');
			this.anchor.focus();
		}
	}

	toggle(anchor, selectedDay) {
		if (this.isOpen) this.close(); else this.open(anchor, selectedDay);
	}

	/** Nearest month with images before/after the viewed one. */
	adjacentMonth(dir) {
		const cur = monthStr(this.view.y, this.view.m);
		const keys = this.monthKeys;
		if (dir < 0) {
			for (let i = keys.length - 1; i >= 0; i--) if (keys[i] < cur) return keys[i];
		}
		else {
			for (let i = 0; i < keys.length; i++) if (keys[i] > cur) return keys[i];
		}
		return null;
	}

	goMonth(key) {
		if (!key) return;
		this.view = { y: +key.substring(0, 4), m: +key.substring(5, 7) };
		this.render();
	}

	render() {
		const { y, m } = this.view;
		const prevKey = this.adjacentMonth(-1), nextKey = this.adjacentMonth(1);
		const prev = el('button', { type: 'button', class: 'iconbtn', 'aria-label': 'Previous month with images', title: 'Previous month with images', disabled: !prevKey, onclick: () => this.goMonth(prevKey) });
		prev.append(icon('prev'));
		const next = el('button', { type: 'button', class: 'iconbtn', 'aria-label': 'Next month with images', title: 'Next month with images', disabled: !nextKey, onclick: () => this.goMonth(nextKey) });
		next.append(icon('next'));
		const year = el('button', { type: 'button', class: 'iconbtn', 'aria-label': 'Whole year (Y)', title: 'Whole year (Y)', onclick: () => { const day = this.selected; this.close(); this.onYearView(day); } });
		year.append(icon('year'));

		const years = [...new Set(this.monthKeys.map(k => +k.substring(0, 4)))];
		const yearSel = el('select', { class: 'cal-year', 'aria-label': 'Year' });
		for (const yr of years) yearSel.append(el('option', { value: String(yr), text: String(yr), selected: yr === y }));
		if (!years.includes(y)) yearSel.append(el('option', { value: String(y), text: String(y), selected: true }));
		yearSel.addEventListener('change', () => {
			const yr = +yearSel.value;
			// Same month in the chosen year if it has images, otherwise the nearest month of that year that does.
			const inYear = this.monthKeys.filter(k => +k.substring(0, 4) === yr);
			const want = monthStr(yr, m);
			const pick = inYear.includes(want) ? want : inYear.reduce((best, k) => best === null || Math.abs(+k.substring(5) - m) < Math.abs(+best.substring(5) - m) ? k : best, null);
			this.goMonth(pick);
		});

		const head = el('div', { class: 'cal-head' }, prev, el('span', { class: 'cal-title', text: formatMonth(y, m) }), yearSel, next, year);
		const grid = el('div', { class: 'cal-grid', role: 'grid' });
		const wd = new Intl.DateTimeFormat(undefined, { weekday: 'narrow', timeZone: 'UTC' });
		for (let i = 0; i < 7; i++)
			grid.append(el('span', { class: 'cal-wd', 'aria-hidden': 'true', text: wd.format(new Date(Date.UTC(2023, 0, 1 + i))) }));
		const firstDow = new Date(Date.UTC(y, m - 1, 1)).getUTCDay();
		for (let i = 0; i < firstDow; i++) grid.append(el('span', { class: 'cal-pad' }));
		const today = new Date();
		const todayStr = dayStr(today.getFullYear(), today.getMonth() + 1, today.getDate());
		const longFmt = new Intl.DateTimeFormat(undefined, { timeZone: 'UTC', weekday: 'long', year: 'numeric', month: 'long', day: 'numeric' });
		for (let d = 1, n = daysIn(y, m); d <= n; d++) {
			const ds = dayStr(y, m, d);
			const has = this.hasDay(y, m, d);
			const b = el('button', {
				type: 'button', class: 'cal-day' + (ds === this.selected ? ' selected' : '') + (ds === todayStr ? ' today' : ''),
				text: String(d), disabled: !has, 'data-day': ds,
				'aria-label': longFmt.format(new Date(Date.UTC(y, m - 1, d))) + (has ? '' : ', no images'),
				'aria-current': ds === this.selected ? 'date' : null,
				onclick: () => { this.close(); this.onPick(ds); },
			});
			grid.append(b);
		}
		this.element.replaceChildren(head, grid);
	}

	onKey(e) {
		if (e.key === 'Escape') {
			e.preventDefault();
			e.stopPropagation();
			this.close();
			return;
		}
		const deltas = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 };
		const cur = document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.day : null;
		if (e.key in deltas && cur) {
			e.preventDefault();
			e.stopPropagation();
			const step = deltas[e.key];
			const dir = Math.sign(step);
			const t = new Date(Date.UTC(+cur.substring(0, 4), +cur.substring(5, 7) - 1, +cur.substring(8, 10)));
			t.setUTCDate(t.getUTCDate() + step);
			for (let i = 0; i < 400; i++) {
				const yy = t.getUTCFullYear(), mm = t.getUTCMonth() + 1, dd = t.getUTCDate();
				if (this.hasDay(yy, mm, dd)) {
					if (yy !== this.view.y || mm !== this.view.m) this.goMonth(monthStr(yy, mm));
					const b = this.element.querySelector('[data-day="' + dayStr(yy, mm, dd) + '"]');
					if (b) b.focus();
					return;
				}
				if (monthStr(yy, mm) < this.monthKeys[0] || monthStr(yy, mm) > this.monthKeys[this.monthKeys.length - 1]) return;
				t.setUTCDate(t.getUTCDate() + dir);
			}
		}
		else if (e.key === 'PageUp' || e.key === 'PageDown') {
			e.preventDefault();
			e.stopPropagation();
			this.goMonth(this.adjacentMonth(e.key === 'PageUp' ? -1 : 1));
			const b = this.element.querySelector('.cal-day:not([disabled])');
			if (b) b.focus();
		}
	}
}
