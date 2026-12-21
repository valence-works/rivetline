import { dependencyDetails } from './feature-dependencies.js';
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

export const featureKey = (target, id) => target + ':' + id;

export function hostChanges(plan, baseline) {
  return plan.targets.map(target => {
    const before = baseline.targets.find(t => t.id === target.id);
    const added = target.packages.filter(pkg => !before.packages.some(p => p.id === pkg.id));
    const direct = target.enabled.filter(id => !before.enabled.includes(id));
    const required = target.closure.filter(f => !direct.includes(f.id) && !before.closure.some(b => b.id === f.id));
    const changed = added.length || direct.length || required.length || target.settings.length || target.assets.length;
    return { target, before, added, direct, required, changed };
  });
}

export function reviewHosts(ui, plan, baseline) {
  const { node, p, definitions } = ui;
  const names = values => values.join(', ') || 'None';
  return hostChanges(plan, baseline).map(({ target, added, direct, required, changed }) =>
    node('section', { class: 'host-impact' }, node('h3', {}, targetName(target.id)),
      changed ? definitions([
        ['Added packages', added.length > 4 ? node('details', {},
          node('summary', {}, added.length + ' packages'), added.map(pkg => node('div', {}, pkg.id + ' ' + pkg.version)))
          : names(added.map(pkg => pkg.id + ' ' + pkg.version))],
        ['Direct additions', names(direct)],
        ['New dependencies', dependencyDetails(ui, target, required, added)],
        ...(target.settings.length ? [['Settings', names(target.settings.map(s => s.feature + '.' + s.name + ' = ' + s.value))]] : []),
        ...(target.assets.length ? [['Package files', names(target.assets.map(a => a.destination))]] : [])
      ]) : p('Unchanged', 'hint')));
}
