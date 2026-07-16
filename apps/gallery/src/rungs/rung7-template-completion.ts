// RUNG 7 · registerResourceTemplate + completions
// register: a parameterised URI (gallery://notes/{noteId}) with a `read` and per-variable
//           `complete` callbacks, both served live from your app's state.
// agent gets: read ONE item by id (not a whole stream) with the id autocompleted.
// stop here if: callers want to look up items by id and you can autocomplete those ids.
import type { PlatformClient } from '@platform/platform';
import { completeNoteIds, findNote } from '../notes.js';
import { pushActivity } from '../store.js';

export function registerRung7(client: PlatformClient): void {
  client.registerResourceTemplate({
    uriTemplate: 'gallery://notes/{noteId}',
    name: 'Gallery note',
    description: 'One note by id, e.g. gallery://notes/welcome. Read live from the note store.',
    mimeType: 'application/json',
    // Answer a concrete expansion. `variables` are extracted from the URI — and TYPED
    // from `uriTemplate` itself ({ noteId: string } here), so a misspelt key won't
    // compile. Throw for an unknown id — a clean structured error, never a hang.
    read: ({ noteId }) => {
      const note = findNote(noteId);
      if (!note) throw new Error(`no note '${noteId}'`);
      pushActivity('resource', `note '${noteId}' read`);
      return note;
    },
    // Autocomplete the noteId variable from the store. Every id offered is one `read`
    // can resolve — don't advertise unreadable ids.
    complete: {
      noteId: (value) => completeNoteIds(value),
    },
  });
}
