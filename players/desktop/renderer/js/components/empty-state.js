// Designed empty / error states with guidance.
//   emptyState({ icon: 'search', title: 'No matches', body: 'Try a different word.', actions: html`…` })
//   errorState(error, { onRetry })

import { html, nothing } from '../core/render.js';
import { icon } from './icons.js';

export function emptyState({ icon: iconName = 'sparkles', title, body = null, actions = null, className = '' } = {}) {
  return html`<div class="empty-state ${className}">
    <div class="empty-state-icon" aria-hidden="true">${icon(iconName)}</div>
    <h2 class="empty-state-title">${title}</h2>
    ${body ? html`<p class="empty-state-body">${body}</p>` : nothing}
    ${actions ? html`<div class="empty-state-actions">${actions}</div>` : nothing}
  </div>`;
}

/** Friendly copy for an ApiError (or anything thrown while loading a view). */
export function errorState(error, { onRetry, title } = {}) {
  const code = error?.code;
  const copy = code === 'unreachable'
    ? { icon: 'wifi-off', title: "Can't reach your server", body: 'Check that your Snacks server is running and this device is on the same network.' }
    : code === 'not_found'
      ? { icon: 'search', title: "This isn't here anymore", body: 'It may have been removed from the library, or your profile no longer has access.' }
      : code === 'server_disabled'
        ? { icon: 'server', title: 'Media server is off', body: 'An admin can turn it on in Snacks → Settings → Media Server.' }
        : { icon: 'alert', title: title ?? 'Something went wrong', body: error?.message || 'Please try again.' };
  // Retrying a missing title never helps: offer the way back instead.
  if (code === 'not_found') return emptyState({ ...copy, actions: wayBack() });
  return emptyState({
    ...copy,
    actions: onRetry ? html`<button class="btn btn-primary" @click=${onRetry}>${icon('refresh')}<span>Try again</span></button>` : null,
  });
}

/** "Go back" (when this view was reached from another one) and "Home". */
function wayBack() {
  const canGoBack = (globalThis.history?.state?.idx ?? 0) > 0;
  return html`${canGoBack
    ? html`<button class="btn btn-primary" @click=${() => history.back()}>${icon('arrow-left')}<span>Go back</span></button>`
    : nothing}
    <a class="btn ${canGoBack ? 'btn-secondary' : 'btn-primary'}" href="#/home">${icon('home')}<span>Home</span></a>`;
}
