// One page owns the draft. Changing steps within the page keeps the live controls.
let draft;
export function protectChanges(dirty, message = 'Discard unsaved recipe changes?') {
  const owner = { dirty, message };
  draft = owner;
  return () => { if (draft === owner) draft = undefined; };
}

// Compare the values used for preview and save. Filtering or opening a disclosure is safe.
export function protectDraft(read, subject) {
  const snapshot = () => JSON.stringify(read());
  const initial = snapshot();
  return protectChanges(() => snapshot() !== initial, 'Discard unsaved ' + subject + ' changes?');
}

// Release only after an asynchronous action (such as sign-out) succeeds.
export function confirmDeparture() {
  const owner = draft;
  if (owner?.dirty() && !window.confirm(owner.message)) return null;
  return () => { if (draft === owner) draft = undefined; };
}

export function canLeave() {
  const release = confirmDeparture();
  if (!release) return false;
  release();
  return true;
}

window.addEventListener('beforeunload', event => {
  if (draft?.dirty()) {
    event.preventDefault();
    event.returnValue = true;
  }
});
