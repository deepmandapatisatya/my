// Shared helpers for every page. Plain ES module - no build step, no framework.

export const $ = (selector) => document.querySelector(selector);

/** Escape text before putting it into innerHTML (prevents HTML injection). */
export const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

export const money = (paise) => `₹${(paise / 100).toFixed(2)}`;
export const when = (ms) => (ms ? new Date(ms).toLocaleString('en-IN', { dateStyle: 'medium', timeStyle: 'short' }) : '-');
export const mmss = (seconds) => {
  const s = Math.max(0, Math.round(seconds));
  return `${String(Math.floor(s / 60)).padStart(2, '0')}:${String(s % 60).padStart(2, '0')}`;
};

/** fetch() wrapper: sends/receives JSON and throws an Error with the server's message. */
export async function api(url, options = {}) {
  const res = await fetch(url, {
    method: options.method || 'GET',
    headers: options.body ? { 'content-type': 'application/json' } : undefined,
    body: options.body ? JSON.stringify(options.body) : undefined,
  });
  const data = await res.json().catch(() => ({}));
  if (!res.ok) throw new Error(data.error || `Request failed (${res.status})`);
  return data;
}

/** The id/code in the URL: /m/WASH-01 -> "WASH-01" */
export const lastPathPart = () => decodeURIComponent(location.pathname.split('/').filter(Boolean).pop() || '');

export function showError(message) {
  const box = $('#error');
  if (!box) return alert(message);
  box.textContent = message;
  box.hidden = !message;
}
