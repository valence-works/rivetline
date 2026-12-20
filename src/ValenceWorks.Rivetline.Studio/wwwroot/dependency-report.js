// Display the saved NuGet graph. Direct selections can also be dependencies of other selections.
export function dependencyReport({ node, button, p, definitions }, { packages }) {
  const key = id => id.toLowerCase();
  const byId = new Map(packages.map(item => [key(item.id), item]));
  const parents = new Map(packages.map(item => [item, []]));
  const feeds = new Map();
  for (const item of packages) {
    feeds.set(item.sourceId, item.sourceName);
    for (const [id, range] of Object.entries(item.dependencies)) {
      parents.get(byId.get(key(id)))?.push(item.id + ' ' + range);
    }
  }

  // One shortest path from a selected root, even for shared or cyclic dependency graphs.
  const ordered = packages.filter(item => item.direct);
  const roots = ordered.length;
  const previous = new Map(ordered.map(item => [item, null]));
  for (const parent of ordered) {
    for (const id of Object.keys(parent.dependencies)) {
      const child = byId.get(key(id));
      if (child && !previous.has(child)) {
        previous.set(child, parent);
        ordered.push(child);
      }
    }
  }
  for (const item of packages) if (!previous.has(item)) ordered.push(item);

  function row(item) {
    const title = node('summary', {}, node('span', { class: 'dependency-name' }, item.id, ' ', node('code', {}, item.version)),
      node('span', { class: 'hint' }, item.sourceName),
      node('span', { class: 'status' + (item.direct ? ' active' : '') }, item.direct ? 'Selected' : 'Dependency'));
    const details = node('details', {}, title);
    details.addEventListener('toggle', () => {
      if (!details.open || details.childElementCount > 1) return;
      const path = [];
      for (let at = item; at; at = previous.get(at)) path.push(at.id);
      const required = parents.get(item);
      const requires = Object.entries(item.dependencies).map(([id, range]) => id + ' ' + range);
      details.append(definitions([
        ...(path.length > 1 ? [['Dependency path', path.reverse().join(' → ')]] : []),
        ...(required.length ? [['Required by', required.join(', ')]] : []),
        ...(requires.length ? [['Requires', requires.join(', ')]] : []),
        ['SHA-512', node('code', {}, item.sha512)]
      ]));
    });
    return details;
  }

  const search = node('input', { type: 'search', placeholder: 'Filter resolved packages', 'aria-label': 'Filter resolved packages' });
  search.addEventListener('keydown', e => { if (e.key === 'Enter') e.preventDefault(); });
  const origin = node('select', { 'aria-label': 'Package role' },
    new Option('All packages', ''), new Option('Selected', 'selected'), new Option('Dependencies', 'dependency'));
  const source = node('select', { 'aria-label': 'Resolved source', hidden: feeds.size < 2 }, new Option('All sources', ''),
    Array.from(feeds, ([id, name]) => new Option(name, id)));
  const list = node('div', { class: 'dependency-rows' });
  const count = node('span', { class: 'hint', role: 'status' });
  const back = button('Previous page', () => show(offset - size));
  const next = button('Next page', () => show(offset + size));
  const size = 20;
  let offset = 0;
  function show(start) {
    const term = key(search.value.trim());
    const matches = ordered.filter(item =>
      (!origin.value || item.direct === (origin.value === 'selected')) &&
      (!source.value || item.sourceId === source.value) &&
      (!term || key([item.id, item.version, item.sourceName, ...parents.get(item)].join(' ')).includes(term)));
    offset = start;
    const visible = matches.slice(start, start + size);
    list.replaceChildren(...visible.map(row));
    count.textContent = matches.length ? (start + 1) + '–' + (start + visible.length) + ' of ' + matches.length
      : 'No matches. Change the search or filters.';
    back.hidden = next.hidden = matches.length <= size;
    back.disabled = start === 0;
    next.disabled = start + size >= matches.length;
  }
  for (const input of [search, origin, source]) input.addEventListener('input', () => show(0));
  show(0);
  const added = packages.length - roots;
  return node('div', { class: 'dependency-report stack' },
    p(roots + ' selected · ' + added + (added === 1 ? ' dependency' : ' dependencies') +
      ' · ' + feeds.size + (feeds.size === 1 ? ' source' : ' sources')),
    node('div', { class: 'catalog-tools' }, search, origin, source), list,
    node('div', { class: 'actions' }, count, back, next));
}
