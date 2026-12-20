// Only the user's choices cross the authoring boundary. The worker reopens the verified
// sources and compiles the declarations when the user asks for an export.
export function applicationDesigner(ui, current, page, describe, review) {
  const { node, api, heading, label, link, primaryLink, button, p, panel, state } = ui;
  const path = '/application-bundles/';
  const zero = '00000000-0000-0000-0000-000000000000';
  const stack = (...items) => node('div', { class: 'stack' }, ...items);
  const columns = (...items) => node('div', { class: 'bundle-columns' }, items);
  const actions = (...items) => node('div', { class: 'actions' }, items);
  const hint = text => p(text, 'hint');
  const more = (title, ...items) => node('details', { class: 'bundle-hosts' }, node('summary', {}, title), stack(...items));
  const check = (text, checked, onChange) => node('label', { class: 'check' },
    node('input', { type: 'checkbox', checked, onchange: e => onChange(e.target.checked) }), text);
  const field = (obj, key, title, opts = {}) => label(title, node('input', {
    value: obj[key], required: true, maxlength: 60, pattern: '.*\\S.*', ...opts,
    oninput: e => { obj[key] = e.target.value; }
  }));
  function choice(obj, key, title, items, change) {
    const select = node('select', { required: true, onchange: e => {
      obj[key] = e.target.value;
      change?.();
    } }, items.map(([value, name]) => new Option(name, value)));
    select.value = obj[key];
    return label(title, select);
  }
  const error = node('p', { class: 'form-error', role: 'alert' });
  let reference = '', match, selection, inventory, design;
  const steps = ['Hosts', 'Feeds', 'Features', 'Presets', 'Review'];
  function show(step, title, intro, content, back, action, next, busy = 'Checking your choices…') {
    error.textContent = '';
    const progress = node('p', { role: 'status', class: 'hint' });
    const controls = node('fieldset', { class: 'bundle-fields' }, content, progress, error,
      node('div', { class: 'bundle-actions' }, back ? button('Back', back) : link('Cancel', '#/applications', 'button'),
        node('button', { type: 'submit', class: 'primary' }, action)));
    const form = node('form', { onsubmit: async event => {
      event.preventDefault();
      if (controls.disabled) return;
      controls.disabled = true;
      error.textContent = '';
      progress.textContent = busy;
      try { await next(); }
      catch (e) { if (current()) { error.textContent = e.message; error.scrollIntoView({ block: 'nearest' }); } }
      finally { progress.textContent = ''; controls.disabled = false; }
    } }, controls);
    page.replaceChildren(node('ol', { class: 'steps author-steps', 'aria-label': 'Application progress' },
      steps.map((text, i) => node('li', { class: i <= step ? 'reached' : '', 'aria-current': i === step ? 'step' : null },
        node('span', {}, i + 1), text))), heading(title, intro), form);
    page.querySelector('h1').tabIndex = -1;
    page.querySelector('h1').focus();
    window.scrollTo(0, 0);
  }

  function hosts() {
    const bases = state.bases.filter(b => !b.archived && !b.builtIn);
    const input = node('input', { value: reference, required: true, maxlength: 512, list: 'known-hosts',
      placeholder: 'registry.example.com/team/host@sha256:…', oninput: e => { reference = e.target.value.trim(); } });
    show(0, 'Start with a base image', 'Studio looks up the matching hosts and package requirements for this exact digest.',
      panel('Foundation image', stack(label('Pinned base image', input, 'Paste a reference or choose a saved image.'),
        node('datalist', { id: 'known-hosts' }, bases.map(b => node('option', { value: b.reference }, b.name))),
        hint('The worker needs a compatible host definition. You can still build a manual recipe with any other image.'),
        link('Browse registries and pin an image', '#/explore'))), null, 'Find compatible hosts', async () => {
        const result = await api(path + 'hosts', { reference });
        if (!current()) return;
        if (result.revision !== match?.revision || selection?.reference !== reference) {
          design = inventory = null;
          selection = { reference, revision: result.revision, platform: result.platforms.includes(state.settings.defaultPlatform)
            ? state.settings.defaultPlatform : result.platforms[0], targets: {}, sources: {} };
          for (const host of result.hosts) selection.targets[host.id] = host.label;
          for (const source of result.sources)
            selection.sources[source.key] = result.connections.find(c => c.location === source.url)?.id || zero;
        }
        match = result;
        feeds();
      });
  }

  function feeds() {
    show(1, 'Connect the build inputs', match.product + ' · Choose the images and trusted feeds for this application.',
      stack(panel('Hosts', stack(match.hosts.map(h => stack(field(selection.targets, h.id, h.id + ' display name'),
        node('code', {}, h.image))), choice(selection, 'platform', 'Build platform', match.platforms.map(p => [p, p])))),
      panel('Package sources', stack(match.sources.map(s => stack(
        choice(selection.sources, s.key, s.key + ' · ' + s.packages + ' packages',
          [[zero, 'Connect public feed'], ...match.connections.map(c => [c.id, c.name])]),
        hint('Published source · ' + s.url))),
        hint('Continuing registers these hosts and new public feeds in the workspace. Studio verifies package hashes before reading feature metadata. Credentials stay on the worker.')))),
      hosts, 'Connect and discover', async () => {
        const result = await api(path + 'discover', selection);
        if (!current()) return;
        inventory = result.hosts;
        selection = result.selection;
        for (const s of match.sources)
          if (!match.connections.some(c => c.id === selection.sources[s.key]))
            match.connections.push({ name: s.key, id: selection.sources[s.key], location: s.url });
        design ??= { name: match.product, id: match.product.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, ''),
          version: '1.0.0', capability: '', description: '', contributions: [newPart()], readiness: !!match.readiness };
        features();
      }, 'Downloading pinned packages and inspecting feature manifests. This can take a few minutes…');
  }

  function newPart() { return { title: '', target: match.primary, features: [], assets: [], settings: [] }; }
  function hostSummary(host) {
    const name = selection.targets[host.id];
    const pins = host.packages;
    const optional = pins.filter(pin => pin.optional).length;
    return more(name + ' · ' + host.enabled.length + ' enabled features · ' + (pins.length - optional) +
      ' baseline packages' + (optional ? ' · ' + optional + ' optional' : ''),
      hint('Enabled at startup'), p(host.enabled.join(' · ')),
      more('Package versions and sources', pins.map(pin => node('div', {}, pin.id + ' ' + pin.version,
        hint(pin.source + (pin.optional ? ' · Optional' : ''))))));
  }

  function contribution(part, index) {
    const box = stack();
    function redraw() {
      const host = inventory.find(h => h.id === part.target);
      const results = stack(), extra = stack(), selected = stack();
      const query = node('input', { type: 'search', placeholder: 'Search features or packages', oninput: filter,
        onkeydown: e => { if (e.key === 'Enter') e.preventDefault(); } });
      const candidates = host.features.filter(f => !host.enabled.includes(f.id));
      function toggle(list, value, yes) {
        if (yes) list.push(value);
        else if (list.includes(value)) list.splice(list.indexOf(value), 1);
      }
      function details() {
        const picked = host.features.filter(f => part.features.includes(f.id));
        const optional = host.packages.filter(p => p.optional && picked.some(f => f.packageId === p.id));
        const assets = host.assets.filter(a => optional.some(p => p.id === a.packageId) && (!a.requiredBy || part.features.includes(a.requiredBy)));
        part.assets = part.assets.filter(entry => assets.some(a => a.entry === entry));
        selected.replaceChildren(part.features.length ? p(part.features.join(' · '), 'author-picked') : hint('Choose at least one feature.'));
        extra.replaceChildren(...optional.map(a => hint('Adds ' + a.id + ' ' + a.version)),
          ...picked.filter(f => match.guidance[f.id]).map(f => p(match.guidance[f.id], 'author-tip')),
          ...assets.map(a => check('Include ' + a.entry, part.assets.includes(a.entry), yes => toggle(part.assets, a.entry, yes))));
      }
      function filter() {
        const search = query.value.toLowerCase().trim();
        const rows = candidates.filter(f => [f.id, f.packageId, f.displayName].join(' ').toLowerCase().includes(search));
        results.replaceChildren(...rows.map(f => check(node('span', {}, f.id, hint(f.packageId +
          (f.requires.length ? ' · Requires ' + f.requires.join(', ') : ''))), part.features.includes(f.id), yes => {
          toggle(part.features, f.id, yes); details();
        })));
        if (!rows.length) results.append(hint('No optional features match this search on this host.'));
      }
      const settings = host.features.filter(f => host.enabled.includes(f.id)).flatMap(f =>
        f.publicBooleanSettings.map(name => ({ feature: f.id, name, value: true })));
      const settingsBox = more('Enable public settings', settings.map(setting => {
        const matches = s => s.name === setting.name && s.feature === setting.feature;
        return check(node('span', {}, setting.name, hint(setting.feature)), part.settings.some(matches), yes => {
          if (yes) part.settings.push(setting);
          else part.settings = part.settings.filter(s => !matches(s));
        });
      }));
      results.classList.add('author-results');
      box.replaceChildren(columns(field(part, 'title', 'Contribution name'), choice(part, 'target', 'Run on',
        inventory.map(h => [h.id, selection.targets[h.id]]), () => {
          Object.assign(part, { features: [], assets: [], settings: [] }); redraw();
        })), label('Optional features', query), selected, results, extra);
      if (settings.length) box.append(settingsBox);
      filter(); details();
    }
    redraw();
    const card = panel('Contribution ' + (index + 1), box);
    if (design.contributions.length > 1) card.append(actions(button('Remove contribution', () => {
      design.contributions.splice(index, 1); features();
    })));
    return card;
  }

  function features() {
    show(2, 'Compose a capability', 'Group features by what they let a user do. Each contribution runs on one host.',
      stack(panel('What’s already included', ...inventory.map(hostSummary)),
        panel('Capability', stack(field(design, 'capability', 'Capability name'),
          field(design, 'description', 'What does it do?', { required: false, maxlength: 300 }))),
        design.contributions.map(contribution), actions(button('Add contribution', () => {
          design.contributions.push(newPart()); features();
          page.querySelectorAll('input[required]')[design.contributions.length].focus();
        }))), feeds, 'Define presets', () => {
        for (const part of design.contributions) {
          if (!part.features.length) throw new Error('Choose a feature for each contribution.');
          const host = inventory.find(h => h.id === part.target);
          const missing = host.assets.find(a => part.features.includes(a.requiredBy) && !part.assets.includes(a.entry));
          if (missing) throw new Error('Include ' + missing.entry + ' for ' + part.title + '.');
        }
        presets();
      });
  }

  function presets() {
    design.baseline ??= design.name;
    design.extended ??= design.baseline + ' + ' + design.capability;
    design.baselineTemplate ??= design.baseline;
    design.extendedTemplate ??= design.extended;
    show(3, 'Name the starting points', 'Presets define what to build. Recipe templates are the choices your team sees.',
      stack(panel('Application', stack(field(design, 'name', 'Application name'),
        columns(field(design, 'id', 'Application ID', { maxlength: 50 }), field(design, 'version', 'Version')))),
        panel('Base features', columns(field(design, 'baseline', 'Baseline preset'), field(design, 'baselineTemplate', 'Baseline template'))),
        panel('With ' + design.capability, columns(field(design, 'extended', 'Extended preset'), field(design, 'extendedTemplate', 'Extended template'))),
        match.readiness ? check('Offer a runtime readiness check at ' + match.readiness, design.readiness, yes => { design.readiness = yes; }) : null),
      features, 'Review application', summary);
  }

  function summary() {
    const template = (title, preset) => title === preset ? title : title + ' → ' + preset;
    show(4, 'Review ' + design.name, design.id + ' · v' + design.version + ' · ' + selection.platform,
      stack(panel('Recipe templates', stack(p(template(design.baselineTemplate, design.baseline) + ' · Baseline'),
        p(template(design.extendedTemplate, design.extended) + ' · Adds ' + design.capability))),
      inventory.map(host => panel(selection.targets[host.id], stack(
        node('code', {}, match.hosts.find(h => h.id === host.id).image), hostSummary(host),
        ...host.packages.filter(pin => pin.optional && host.features.some(f => f.packageId === pin.id &&
          design.contributions.some(c => c.target === host.id && c.features.includes(f.id))))
          .map(pin => hint('Adds ' + pin.id + ' ' + pin.version + ' from ' + pin.source)),
        ...design.contributions.filter(c => c.target === host.id).map(c => stack(node('h3', {}, c.title),
          p(c.features.join(' · ')),
          ...c.settings.map(s => hint(s.feature + ' · ' + s.name + ' enabled')),
          ...c.assets.map(entry => hint('Include ' + entry)))),
        !design.contributions.some(c => c.target === host.id) ? hint('Unchanged in both presets.') : null)))),
      presets, 'Check and export', async () => {
        const result = await api(path + 'create', { ...design, selection });
        if (!current()) return;
        const install = button('Review installation', async () => {
          install.disabled = true;
          try {
            const pending = await api(path + 'review-export/' + result.id, {});
            if (current()) review(pending);
          } catch (e) { error.textContent = e.message; install.disabled = false; }
        });
        page.replaceChildren(heading('Your application is ready', 'Both presets passed composition checks. Install the application to create a recipe and build its images.'),
          describe(result.summary, false), panel('Portable bundle', stack(hint(result.name + ' · ' + (result.bytes / 1048576).toFixed(1) + ' MiB'),
            actions(primaryLink('Download bundle', '/api' + path + 'download/' + result.id), install, button('Edit choices', summary)), error)));
        window.scrollTo(0, 0);
      }, 'Checking both presets, package hashes and the portable ZIP with the receiving planner…');
  }
  hosts();
}
