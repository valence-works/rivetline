// A suggestion is an editable starting point. Only the worker decides what can be mapped.
export function suggestedName(feature) {
  const title = feature.displayName?.trim() || feature.id.replace(/([a-z0-9])([A-Z])/g, '$1 $2');
  return title.replace(/\s+/g, ' ').slice(0, 60).trim();
}

const normalize = text => text.toLowerCase().replace(/[\s._-]/g, '');

export function suggestContributions(ui, page, entries, apply, action, initial = '') {
  const { node, p, button } = ui;
  const picked = new Set();
  const byKey = new Map(entries.map(entry => [entry.feature.key, entry]));
  function related(entry) {
    for (const contribution of entry.existing ?? []) {
      const ids = contribution.mapping.features;
      if (ids.length < 2) continue;
      const group = ids.map(id => byKey.get(entry.feature.target + ':' + id));
      if (group.every(Boolean)) return { title: contribution.title, group };
    }
  }
  const search = node('input', { type: 'search', 'aria-label': 'Search suggestions', autofocus: true,
    value: initial, placeholder: 'Search by behavior, package or feature' });
  const targets = new Map(entries.map(e => [e.feature.target, e.host]));
  const host = node('select', { 'aria-label': 'Suggestion host' }, new Option('All hosts', ''),
    [...targets].map(([id, name]) => new Option(name, id)));
  const filters = node('div', { class: 'feature-tools' }, search, targets.size > 1 ? host : null);
  const count = node('p', { class: 'hint', role: 'status' });
  const list = node('div', { class: 'suggestion-results' });
  const submit = button(action, () => {
    dialog.close();
    apply([...picked]);
  }, 'primary');
  const chosen = button('Show selected', () => { onlyPicked = !onlyPicked; draw(); }, 'text-action');
  let onlyPicked = false;
  const dialog = node('dialog', { class: 'manifest-suggestions', 'aria-labelledby': 'suggestion-title' },
    node('header', {}, node('h2', { id: 'suggestion-title' }, 'Suggested contributions'),
      p('Choose behaviors across hosts. Each suggestion comes from a package manifest. You can edit the mappings before saving.', 'hint'),
      filters,
      node('div', { class: 'explore-bar' }, count, chosen)),
    list, node('div', { class: 'actions dialog-actions' }, button('Cancel', () => dialog.close()), submit));
  dialog.addEventListener('keydown', event => {
    if (event.key === 'Escape' && !event.isComposing) {
      event.preventDefault();
      dialog.close();
    }
  });
  dialog.addEventListener('close', () => dialog.remove(), { once: true });
  function draw() {
    const groups = new Map();
    const term = normalize(search.value);
    const matches = entries.filter(({ feature: f, existing, host: name, version }) =>
      (!host.value || host.value === f.target) && normalize([f.id, f.displayName, f.description, f.packageId,
        name, version, ...(f.categories ?? []), ...(existing ?? []).map(c => c.title)].join(' ')).includes(term));
    const visible = onlyPicked ? [...picked] : matches;
    for (const entry of visible) {
      const key = entry.feature.target + ':' + entry.feature.packageId;
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(entry);
    }
    function update() {
      count.textContent = (onlyPicked ? '' : matches.length + ' matching · ') + picked.size + ' selected';
      chosen.textContent = onlyPicked ? 'Show matches' : 'Show selected';
      chosen.disabled = !onlyPicked && !picked.size;
      submit.disabled = !picked.size;
    }
    update();
    filters.hidden = onlyPicked;
    list.replaceChildren();
    const offered = new Set();
    for (const rows of groups.values()) {
      const first = rows[0];
      list.append(node('section', {}, node('h3', {}, first.host, node('span', { class: 'hint' },
        ' · ' + first.feature.packageId + ' ' + first.version)), ...rows.map(entry => {
        const f = entry.feature;
        const match = !onlyPicked && related(entry);
        let include;
        if (match && !offered.has(match.group[0])) {
          offered.add(match.group[0]);
          include = button('Select all ' + match.group.length + ' for ' + match.title, () => {
            for (const item of match.group) picked.add(item);
            onlyPicked = true;
            draw();
            chosen.focus();
          }, 'text-action');
        }
        const check = node('input', { type: 'checkbox', checked: picked.has(entry), onchange: () => {
          if (check.checked) picked.add(entry);
          else picked.delete(entry);
          if (onlyPicked) {
            if (!picked.size) onlyPicked = false;
            draw();
            (onlyPicked ? chosen : search).focus();
          } else update();
        } });
        return node('div', { class: 'suggestion-row' },
          node('label', {}, check, node('span', {}, suggestedName(f),
            f.description ? p(f.description, 'hint') : null,
            entry.existing?.length ? p('Existing mappings · ' + entry.existing.map(c => c.title).join(', '), 'feature-route') : null)),
          node('details', {}, node('summary', {}, f.id),
            p(f.requires.length ? 'Requires ' + f.requires.join(', ') : 'No required features declared.', 'hint'),
            f.publicBooleanSettings.length ? p('Public switches · ' + f.publicBooleanSettings.join(', '), 'hint') : null), include);
      })));
    }
    if (!visible.length) list.append(p('No matches. Try another search or host.', 'hint'));
    list.scrollTop = 0;
  }
  search.oninput = host.onchange = draw;
  draw();
  page.append(dialog);
  dialog.showModal();
}
