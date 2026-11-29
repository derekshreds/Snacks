// Settings nav → content (Right from the `settings-nav` zone enters settings-content). DOM-free
// (tests/renderer/settings-nav.test.mjs); views/settings.js gathers the controls and applies the answer.
//
// Right on a nav item enters that item's own section — never the beam's nearest control, which is whatever
// section happens to sit level with the nav on screen (Right from "Playback" used to land on the Profile
// section's "Switch profile"; Right from "Profile" did nothing). Inside the section it returns to the control
// you last used there, else the section's first control. A section without controls (About) is revealed
// instead, with the nav keeping focus.
//
//   sectionEntry({ controls, remembered })  → the control to focus, or null (reveal the section only)

/**
 * The control Right lands on in a section: the remembered one if it is still one of the section's controls,
 * else the first. `controls` = the section's navigable controls in document order.
 */
export function sectionEntry({ controls = [], remembered = null } = {}) {
  if (remembered && controls.includes(remembered)) return remembered;
  return controls[0] ?? null;
}
