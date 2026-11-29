// Cast & crew row: round portraits (initials when there is no photo) in a shelf; each opens the person page.
// The people-circle tile recipe: the portrait rests at its focused size × 0.94 and
// lifts with its shadow when current, its siblings recede; the circle never changes radius and nothing draws a ring.
// The name brightens with it; names and roles sit outside the scaled box (static captions).
//
//   castRow(item.cast, { crew: item.crew, heading: 'Cast & crew', rowId: 'cast' })
// One card per person (several characters are joined; a director who also acts reads once), keyed by person id.
// No photo (crew carry none on the wire): the initials on a two-stop gradient in the person's own stable hue, the
// typographic-tile language, never a blank grey circle.

import { html, nothing, vars } from '../core/render.js';
import { hrefForPerson } from '../core/routes.js';
import { initials } from '../core/format.js';
import { castAndCrew } from '../views/detail-model.js';
import { avatarHue } from '../views/home-reasons.js';
import { artwork } from './artwork.js';
import './shelf.js';

export function personCard(person, { focusKey } = {}) {
  const role = person.characters.join(' / ');
  const href = hrefForPerson(person.personId);
  return html`<article class="card card--artist card--person">
    <a class="card-link" data-look="tile" href=${href ?? nothing} data-focus-key=${focusKey ?? `person-${person.id}`}
        aria-label=${role ? `${person.name}, ${role}` : person.name}>
      <div class="card-art" ${vars({ '--type-h': avatarHue(person.name) })}>${artwork(person.profile, 'portrait', { fallback: initials(person.name) })}</div>
      <div class="card-body">
        <div class="card-title cast-name">${person.name}</div>
        ${role ? html`<div class="card-subtitle cast-role">${role}</div>` : nothing}
      </div>
    </a>
  </article>`;
}

export function castRow(cast, { crew = [], heading = 'Cast & crew', rowId = 'cast' } = {}) {
  const people = castAndCrew(cast, crew);
  if (!people.length) return nothing;
  return html`<snacks-shelf class="shelf--cast" .heading=${heading} .items=${people} .variant=${'artist'} .rowId=${rowId}
    .renderItem=${(person) => personCard(person, { focusKey: `${rowId}:${person.id}` })}></snacks-shelf>`;
}
