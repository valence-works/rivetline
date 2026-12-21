// One page owns the draft. Changing steps within the page keeps the live controls.
let draft;
export function protectChanges(dirty, message = 'Discard unsaved recipe changes?') {
  const owner = { dirty, message };
  draft = owner;
  return () => { if (draft === owner) draft = undefined; };
}

export function canLeave() {
  if (draft?.dirty() && !window.confirm(draft.message)) return false;
  draft = undefined;
  return true;
}

window.addEventListener('beforeunload', event => {
  if (draft?.dirty()) {
    event.preventDefault();
    event.returnValue = true;
  }
});
