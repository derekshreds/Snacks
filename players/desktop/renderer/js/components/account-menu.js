// Account menu from the top-bar avatar: who you are, which server, switch profile,
// settings, change server, sign out.

import { html } from '../core/render.js';
import { session } from '../core/session.js';
import { openMenu } from './menu.js';
import { avatar } from './avatar.js';
import { confirmDialog } from './sheet.js';
import { toastError } from './toast.js';

function hostOf(url) {
  try {
    return new URL(url).host;
  } catch {
    return url ?? '';
  }
}

export function openAccountMenu(anchor) {
  const profile = session.activeProfile;
  const { server, profiles } = session.current;
  return openMenu({
    anchor,
    label: 'Account',
    className: 'menu--account',
    header: html`<div class="menu-header">
      ${avatar(profile, { size: 'md' })}
      <div>
        <div class="menu-header-name">${profile?.displayName ?? 'Profile'}</div>
        <div class="menu-header-meta">${server?.name ? `${server.name} · ` : ''}${hostOf(server?.url)}</div>
      </div>
    </div>`,
    items: [
      { label: profiles.length > 1 ? 'Switch profile' : 'Profiles', icon: 'users', onSelect: () => { location.hash = '#/profiles'; } },
      { label: 'Settings', icon: 'settings', onSelect: () => { location.hash = '#/settings'; } },
      { kind: 'separator' },
      { label: 'Change server…', icon: 'server', onSelect: () => { location.hash = '#/connect'; } },
      {
        label: 'Sign out',
        icon: 'sign-out',
        danger: true,
        onSelect: async () => {
          const ok = await confirmDialog({
            title: `Sign out ${profile?.displayName ?? ''}?`.trim(),
            message: 'You’ll need your password to use this profile on this device again. Household profiles added by the same sign-in are signed out too.',
            confirmLabel: 'Sign out',
            destructive: true,
          });
          if (!ok) return;
          try {
            await session.signOut(profile?.key);
          } catch (error) {
            toastError(error, "Couldn't sign out.");
          }
        },
      },
    ],
  });
}
