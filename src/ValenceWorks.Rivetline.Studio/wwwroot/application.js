// The current worker supplies display metadata. No preset is implicit.
export let app;
export function useApplication(profile) {
  app = profile;
}
export const targetName = id => app?.targets[id] ?? id;
export const foundationFor = reference => Object.values(app?.images ?? {}).includes(reference)
  ? '#/recipes/new?preset=' + encodeURIComponent(app.preset) : null;
export const primary = plan => plan?.targets.find(t => t.id === app.primary);
export const matchesReference = () => 'Matches built-in ' + app.capability + ' on all targets.';
