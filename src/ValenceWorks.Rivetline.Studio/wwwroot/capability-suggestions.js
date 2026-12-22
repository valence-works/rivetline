import { suggestedName } from './manifest-suggestions.js';

const key = value => value.toLowerCase().replace(/[\s._·()/-]+/g, '');
const rolesFor = ({ feature, host }) => [host, feature.target, 'runtime', 'design', 'api'].map(key);

// Preserve the namespace and product path. The same vendor can ship unrelated behaviors.
function family(entry) {
  const roles = rolesFor(entry);
  return entry.feature.packageId.toLowerCase().split('.')
    .filter((segment, i) => !i || !roles.includes(key(segment))).join('.');
}

// Keep product names intact and only strip a host or role at a word boundary.
function behavior(title, entry) {
  const roles = rolesFor(entry);
  for (const boundary of title.matchAll(/(?<=[a-z0-9])(?=[A-Z])|[\s._·()/-]+/g)) {
    const prefix = title.slice(0, boundary.index).trim();
    if (prefix && roles.includes(key(title.slice(boundary.index)))) return prefix;
  }
  return title;
}

function explain(parts, mappedCount, existing, groupId, warning) {
  if (warning) return { confidence: 'Low', reason: warning };
  if (groupId) {
    const multiple = parts.length > 1 || parts[0].members.length > 1;
    return { confidence: 'High', reason: (multiple ? 'Features share the declared group ' : 'Manifest declares group ') + groupId };
  }
  if (existing) return { confidence: 'High', reason: 'These contributions exactly match a capability in your library' };
  if (parts.length === 1) {
    return mappedCount ? { confidence: 'Medium', reason: 'One complete contribution mapping' }
      : { confidence: 'Low', reason: 'One optional feature with no matching contribution' };
  }
  return { confidence: 'Medium', reason: mappedCount === parts.length
    ? 'Contribution names match across hosts' : 'Behavior names and package families match' };
}

export function capabilitySuggestions(entries, library) {
  const byKey = new Map(entries.map(e => [e.feature.key, e]));
  const covered = new Set(), seen = new Set(), candidates = [];
  for (const entry of entries) {
    for (const mapping of entry.existing ?? []) {
      if (seen.has(mapping.key)) continue;
      seen.add(mapping.key);
      const members = mapping.mapping.features.map(id => byKey.get(entry.feature.target + ':' + id));
      if (!members.every(Boolean)) continue;
      for (const member of members) covered.add(member);
      candidates.push({ title: behavior(mapping.title, entry), mapping, members });
    }
  }
  for (const entry of entries) {
    if (covered.has(entry) || !entry.feature.manifestVerified) continue;
    candidates.push({ title: behavior(suggestedName(entry.feature), entry), members: [entry] });
  }

  // A complete mapping is indivisible. Never infer a group from just some of its features.
  const buckets = new Map(), declared = new Map(), groups = [];
  const groupOf = ({ feature }) => feature.manifestVerified ? feature.capabilityGroupId : undefined;
  for (const part of candidates) {
    const ids = new Set(part.members.map(groupOf));
    const id = groupOf(part.members[0]);
    if (ids.size > 1) {
      add([part], { warning: 'The mapped features do not all declare the same group ID' });
      continue;
    }
    const index = id ? declared : buckets;
    const name = id || key(part.title);
    if (!index.has(name)) index.set(name, []);
    index.get(name).push(part);
  }

  function add(parts, { groupId, warning } = {}) {
    const members = parts.flatMap(part => part.members);
    const hosts = new Set(members.map(e => e.feature.target));
    const reused = parts.filter(p => p.mapping).map(p => p.mapping.key);
    const existing = parts.length === reused.length && library.find(c =>
      c.contributions.length === reused.length && reused.every(id => c.contributions.includes(id)));
    let title = parts.find(p => p.mapping)?.title ?? parts[0].title;
    if (groupId && parts.some(part => key(part.title) !== key(title))) {
      const label = groupId.split('.').at(-1).replace(/[-_]+/g, ' ').trim();
      title = (label[0].toUpperCase() + label.slice(1)).slice(0, 60).trim();
    }
    const evidence = explain(parts, reused.length, existing, groupId, warning);
    groups.push({ title, parts, existing, ...evidence, groupId, competing: !!warning, hostCount: hosts.size });
  }

  const warning = 'Competing mappings on the same host need a manual choice';
  for (const [groupId, parts] of declared) {
    // Different contributions may share a host, but overlapping alternatives cannot be selected together.
    const members = parts.flatMap(part => part.members);
    const versions = parts.filter(part => part.mapping?.id).map(part =>
      part.members[0].feature.target + ':' + part.mapping.id);
    if (new Set(members).size !== members.length || new Set(versions).size !== versions.length)
      parts.forEach(part => add([part], { groupId, warning }));
    else add(parts, { groupId });
  }
  for (const [name, parts] of buckets) {
    const mapped = parts.filter(part => part.mapping);
    const hosts = new Set(mapped.map(p => p.members[0].feature.target));
    // Multiple versions or competing mappings on a host require a deliberate choice.
    if (!name || hosts.size !== mapped.length) {
      parts.forEach(part => add([part], { warning }));
      continue;
    }
    const families = new Map();
    for (const part of parts.filter(p => !p.mapping)) {
      const prefix = family(part.members[0]);
      if (!families.has(prefix)) families.set(prefix, []);
      families.get(prefix).push(part);
    }
    const combined = [...mapped];
    for (const [prefix, raw] of families) {
      const related = mapped.some(p => p.members.some(e => family(e) === prefix));
      if (related && raw.every(p => !hosts.has(p.members[0].feature.target))) combined.push(...raw);
      else add(raw);
    }
    if (combined.length) add(combined);
  }
  return groups.sort((a, b) => b.hostCount - a.hostCount || Number(!!a.existing) - Number(!!b.existing) ||
    a.title.localeCompare(b.title));
}

export function suggestCapabilities(ui, page, entries, library, apply, designing = false) {
  const { node, p, button, link } = ui;
  const groups = capabilitySuggestions(entries, library);
  const search = node('input', { type: 'search', 'aria-label': 'Search capability suggestions', autofocus: true,
    placeholder: 'Search by name, package or group ID' });
  const filter = node('select', { 'aria-label': 'Filter suggestions' }, new Option('All suggestions', ''),
    new Option('Multiple hosts', 'paired'), library.length ? new Option('New suggestions', 'new') : null,
    library.length ? new Option('In library', 'saved') : null);
  const count = node('p', { class: 'hint', role: 'status' });
  const list = node('div', { class: 'suggestion-results' });
  const dialog = node('dialog', { class: 'manifest-suggestions capability-suggestions', 'aria-labelledby': 'capability-suggestion-title' },
    node('header', {}, node('h2', { id: 'capability-suggestion-title' }, 'Suggested capabilities'),
      p(designing ? 'Add a group to your draft, then edit its name and host mappings before export.'
        : 'Choose a group to review its contributions and host changes. You decide what to save.', 'hint'),
      node('div', { class: 'feature-tools' }, search, filter), count),
    list, node('div', { class: 'actions dialog-actions' }, button('Cancel', () => dialog.close())));
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  function draw() {
    const term = key(search.value);
    const matches = groups.filter(g => {
      if (filter.value === 'paired' && g.hostCount < 2 || filter.value === 'new' && g.existing ||
          filter.value === 'saved' && !g.existing) return false;
      return !term || key(g.title).includes(term) || g.parts.some(part => part.members.some(({ feature, host }) =>
        [host, feature.id, feature.packageId, feature.displayName, feature.manifestVerified && feature.capabilityGroupId].some(text => text && key(text).includes(term))));
    });
    count.textContent = matches.length + ' of ' + groups.length + ' suggestions';
    list.replaceChildren(...matches.map(group => {
      const { parts, existing, title } = group;
      const review = button(designing ? 'Add to draft' : existing ? 'Customize' : 'Review', () => { dialog.close(); apply(group); });
      const alternative = group.competing ? parts[0].mapping?.key ?? parts[0].members[0].feature.key : group.groupId;
      review.setAttribute('aria-label', [review.textContent, title, alternative].filter(Boolean).join(' '));
      const hosts = new Map();
      for (const { members } of parts) {
        const { feature, host } = members[0];
        const target = feature.target;
        if (!hosts.has(target)) hosts.set(target, { host, count: 0 });
        hosts.get(target).count += members.length;
      }
      return node('article', { class: 'capability-suggestion' },
        node('div', {}, node('h3', {}, title, existing ? node('span', { class: 'feature-tag' }, 'In library') : null),
          node('div', { class: 'feature-route' }, [...hosts.values()].map(({ host, count }) =>
            host + ' · ' + count + (count === 1 ? ' feature' : ' features')).join('   +   ')),
          group.competing ? p(alternative, 'hint') : null,
          node('details', {}, node('summary', {},
              node('span', { class: 'suggestion-confidence ' + group.confidence.toLowerCase() }, group.confidence + ' confidence'),
              ' · ' + group.reason),
            p('Confidence describes the grouping. Studio checks dependencies and compatibility during review.', 'hint'),
            parts.map(({ mapping, members }) => node('div', { class: 'dependency-row' },
              members[0].host + ' · ' + (mapping ? 'Reuse ' + mapping.title : 'New contribution'),
              members.map(({ feature, version }) => p(feature.id + ' · ' + feature.packageId + ' ' + version +
                (feature.manifestVerified && feature.capabilityGroupId ? ' · ' + feature.capabilityGroupId : ''), 'hint')))))),
        node('div', { class: 'actions' }, existing?.href ? link('Inspect', existing.href) : null, review));
    }));
    if (!matches.length) list.append(p(groups.length ? 'No matches. Change the search or filter.'
      : 'No optional contributions found. Review more packages or select individual features.', 'hint'));
    list.scrollTop = 0;
  }
  search.oninput = filter.onchange = draw;
  draw();
  page.append(dialog);
  dialog.showModal();
}
