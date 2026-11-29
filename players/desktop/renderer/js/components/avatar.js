// Profile avatar: initials on the profile's color (User.avatar = { color, initials }).
//   avatar(profile, { size: 'sm' | 'md' | 'lg' | 'xl' })

import { html } from '../core/render.js';
import { vars } from '../core/render.js';
import { initials } from '../core/format.js';
import { safeColor } from '../core/images.js';

export function avatar(profile, { size = 'md', className = '' } = {}) {
  const color = safeColor(profile?.avatar?.color);
  const letters = (profile?.avatar?.initials || initials(profile?.displayName ?? profile?.username)).slice(0, 2);
  return html`<span class="avatar avatar-${size} ${className}" aria-hidden="true" ${vars({ '--avatar-color': color })}>${letters}</span>`;
}
