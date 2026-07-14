/**
 * A tiny in-memory note store backing the resource template in rung 7
 * (`gallery://notes/{noteId}`). Static seed data is enough — the point of the rung
 * is the *template + completion* shape, not a real database. `read` resolves one note
 * by id; `complete` offers ids by prefix. Every id `complete` offers is one `read`
 * can resolve, which is the contract a template owner must keep.
 */
export interface Note {
  id: string;
  title: string;
  body: string;
}

const NOTES: Note[] = [
  { id: 'welcome', title: 'Welcome', body: 'The gallery is a ladder: start at rung 1, climb only when you need the next thing.' },
  { id: 'standup', title: 'Standup', body: 'Desk utilities demo — one registration method per rung, kept deliberately minimal.' },
  { id: 'handover', title: 'Handover', body: 'Ticks resource stops the instant the last subscriber leaves; that is the whole demo.' },
];

export function findNote(id: string): Note | undefined {
  return NOTES.find((n) => n.id === id);
}

/** Ids whose start matches the (case-insensitive) partial input — for completion. */
export function completeNoteIds(value: string): string[] {
  const prefix = value.toLowerCase();
  return NOTES.map((n) => n.id).filter((id) => id.startsWith(prefix));
}

export function allNotes(): readonly Note[] {
  return NOTES;
}
