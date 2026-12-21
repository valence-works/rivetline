// Display the worker's verified closure. Never add implicit requirements to the user's selection.
export function dependencyDetails({ node, p }, target, required, added) {
  if (!required.length) return 'None';
  const dependencies = new Set(required.map(f => f.id));
  const providers = new Set(required.map(f => f.packageId));
  const packages = added.filter(pkg => providers.has(pkg.id));
  const parents = new Map();
  for (const f of target.closure)
    for (const id of f.requires ?? []) {
      if (!parents.has(id)) parents.set(id, []);
      parents.get(id).push(f.id);
    }
  const seen = new Set();
  const byId = new Map(target.closure.map(f => [f.id, f]));
  const rows = [];
  const roots = target.closure.filter(f => !dependencies.has(f.id) && f.requires?.some(id => dependencies.has(id)));
  for (const root of roots) {
    const stack = [root];
    while (stack.length) {
      const current = stack.pop();
      if (!current || seen.has(current.id)) continue;
      seen.add(current.id);
      if (dependencies.has(current.id)) {
        const pkg = target.packages.find(pkg => pkg.id === current.packageId);
        rows.push(node('div', { class: 'dependency-row' }, current.id,
          p('Required by ' + (parents.get(current.id) ?? []).join(', '), 'hint'),
          pkg ? p(pkg.id + ' · ' + pkg.version, 'hint') : p('Provided by the host', 'hint')));
      }
      for (const id of [...(current.requires ?? [])].reverse())
        if (dependencies.has(id)) stack.push(byId.get(id));
    }
  }
  return node('details', { class: 'dependency-details', open: required.length === 1 },
    node('summary', {}, 'Automatically included · ' + required.length + (required.length === 1 ? ' feature' : ' features') +
      (packages.length ? ' · ' + packages.length + (packages.length === 1 ? ' provider package' : ' provider packages') : '')),
    rows.length ? rows : required.map(f => node('div', {}, f.id)));
}

export function catalogCheck({ node, p }, issues) {
  if (!issues) return null;
  if (!issues.length) return p('Catalog checked · No declared dependency issues', 'hint');
  return node('details', { class: 'dependency-details catalog-check' },
    node('summary', {}, 'Catalog check · ' + issues.length + (issues.length === 1 ? ' finding' : ' findings')),
    p('You can still use unaffected features. Conflicting alternatives must be used separately.', 'hint'),
    issues.map(i => node('div', { class: 'dependency-row' }, i.host + ' · ' + i.chain.join(' → '), p(i.message, 'hint'))));
}

// Preview which pinned packages a Designer mapping needs. The worker recomputes this before export.
export function requiredFeatures(host, roots) {
  const features = new Map(host.features.map(f => [f.id, f]));
  const ids = new Set(roots);
  for (const id of ids)
    for (const dependency of features.get(id)?.requires ?? []) ids.add(dependency);
  return ids;
}

export function requiredPins(host, roots) {
  const pins = new Map(host.packages.map(p => [p.id.toLowerCase(), p]));
  const ids = requiredFeatures(host, roots), needed = new Set();
  const pending = host.features.filter(f => ids.has(f.id) && f.packageId).map(f => f.packageId);
  while (pending.length) {
    const pin = pins.get(pending.pop().toLowerCase());
    if (!pin || needed.has(pin.id)) continue;
    needed.add(pin.id);
    pending.push(...(pin.dependencies ?? []));
  }
  return needed;
}
