import { suggestCapabilities } from './capability-suggestions.js';
import { catalogCheck, requiredFeatures, requiredPins } from './feature-dependencies.js';
import { suggestContributions, suggestedName } from './manifest-suggestions.js';
import { protectChanges } from './unsaved.js';
import { customHosts } from './custom-hosts.js';

// Only the user's choices cross the authoring boundary. The worker reopens the verified
// sources and compiles the declarations when the user asks for an export.
export function applicationDesigner(ui, current, page, describe, review, custom) {
  const { node, api, heading, label, link, primaryLink, button, p, panel, state } = ui;
  const path = '/application-bundles/';
  const zero = '00000000-0000-0000-0000-000000000000';
  let reference = '', match, selection, inventory, design;
  let goBack = feeds;
  const steps = custom ? ['Application', 'Hosts', 'Inputs', 'Baseline', 'Mappings', 'Presets', 'Review']
    : ['Hosts', 'Feeds', 'Features', 'Presets', 'Review'];
  const controls = authoringControls(ui, current, page, steps, '#/applications');
  const { stack, columns, actions, more, show, choice, field, check, hint, error } = controls;

  function hosts() {
    const bases = state.bases.filter(b => !b.archived && !b.builtIn);
    const input = node('input', { value: reference, required: true, maxlength: 512, list: 'known-hosts',
      placeholder: 'registry.example.com/team/host@sha256:…', oninput: e => { reference = e.target.value.trim(); } });
    show(0, 'Start with a base image', 'Studio looks up the matching hosts and package requirements for this exact digest.',
      panel('Foundation image', stack(label('Pinned base image', input, 'Paste a reference or choose a saved image.'),
        node('datalist', { id: 'known-hosts' }, bases.map(b => node('option', { value: b.reference }, b.name))),
        hint('The worker needs a compatible host definition. You can still build a manual recipe with any other image.'),
        actions(link('Browse registries and pin an image', '#/explore'), link('Design from scratch', '#/applications/design')))), null, 'Find compatible hosts', async () => {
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

  function newPart(group = 0) {
    const choices = inventory.filter(h => h.features.some(f => !h.enabled.includes(f.id)));
    const target = choices.find(h => h.id === match.primary) ?? choices[0];
    return { group, title: '', target: target?.id ?? match.primary, features: [], assets: [], settings: [] };
  }
  function optionalPackages(host, roots) {
    const ids = requiredPins(host, roots);
    return host.packages.filter(pin => pin.optional && ids.has(pin.id));
  }
  function availableAssets(host, roots) {
    const required = requiredFeatures(host, roots);
    const optional = optionalPackages(host, roots);
    return host.assets.filter(a => optional.some(p => p.id === a.packageId) && (!a.requiredBy || required.has(a.requiredBy)));
  }
  function hostSummary(host) {
    const name = selection.targets[host.id];
    const pins = host.packages;
    const optional = pins.filter(pin => pin.optional).length;
    return more(name + ' · ' + host.enabled.length + ' enabled feature' + (host.enabled.length === 1 ? '' : 's') +
      ' · ' + (pins.length - optional) + ' baseline package' + (pins.length - optional === 1 ? '' : 's') + (optional ? ' · ' + optional + ' optional' : ''),
      hint('Enabled at startup'), p(host.enabled.join(' · ') || 'No features enabled by this preset.'),
      more('Package versions and sources', pins.map(pin => node('div', {}, pin.id + ' ' + pin.version,
        hint(pin.source + (pin.optional ? ' · Optional' : ''))))));
  }

  let editing;
  function editMapping(part) {
    editing = part;
    features();
    page.querySelector('.design-editing input')?.focus();
  }

  function contribution(part, index) {
    if (part !== editing && part.title.trim() && part.features.length) {
      return node('div', { class: 'design-complete' },
        node('div', {}, p(part.title), hint(selection.targets[part.target] + ' · ' + part.features.join(', '))),
        button('Edit mapping', () => editMapping(part)));
    }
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
        const optional = optionalPackages(host, part.features);
        const assets = availableAssets(host, part.features);
        part.assets = part.assets.filter(entry => assets.some(a => a.entry === entry));
        selected.replaceChildren(part.features.length ? p(part.features.join(' · '), 'author-picked') : hint('Choose at least one feature.'));
        extra.replaceChildren(...optional.map(a => hint('Adds ' + a.id + ' ' + a.version)),
          ...picked.filter(f => Object.hasOwn(match.guidance, f.id)).map(f => p(match.guidance[f.id], 'author-tip')),
          ...assets.map(a => check('Include ' + a.entry, part.assets.includes(a.entry), yes => toggle(part.assets, a.entry, yes))));
      }
      function filter() {
        const search = query.value.toLowerCase().trim();
        const rows = candidates.filter(f => [f.id, f.packageId, f.displayName].join(' ').toLowerCase().includes(search));
        results.replaceChildren(...rows.map(f => check(node('span', {}, f.id, hint((f.packageId || 'Built into the image') +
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
        inventory.filter(h => h.id === part.target || h.features.some(f => !h.enabled.includes(f.id))).map(h => [h.id, selection.targets[h.id]]), () => {
          Object.assign(part, { features: [], assets: [], settings: [] }); redraw();
        })), label('Optional features', query), selected, results, extra);
      if (settings.length) box.append(settingsBox);
      filter(); details();
    }
    redraw();
    const card = panel('Contribution ' + (index + 1), box);
    if (part === editing) card.classList.add('design-editing');
    if (design.contributions.filter(c => c.group === part.group).length > 1) card.append(actions(button('Remove contribution', () => {
      design.contributions.splice(index, 1); editMapping(design.contributions.find(c => c.group === part.group));
    })));
    return card;
  }

  const capabilityNames = () => [design.capability, ...design.otherCapabilities];
  function suggestions(group, parts) {
    const entries = inventory.flatMap(host => host.features
      .filter(f => f.packageId && f.manifestId && !f.manifestId.startsWith('cshells:') &&
        !host.enabled.includes(f.id) && !parts.some(c => c.target === host.id && c.features.includes(f.id)))
      .map(f => ({ feature: { ...f, target: host.id, key: host.id + ':' + f.id, manifestVerified: true }, host: selection.targets[host.id],
        version: host.packages.find(pin => pin.id === f.packageId).version })));
    if (!entries.length) return null;
    const blank = parts.every(c => !c.title.trim() && !c.features.length && !c.assets.length && !c.settings.length);
    return actions(blank ? button('Suggest capabilities', () =>
      suggestCapabilities(ui, page, entries, [], suggestion =>
        add(suggestion.parts.flatMap(p => p.members), suggestion.title), true)) : null,
      button('Suggest contributions', () => suggestContributions(ui, page, entries, add, 'Add to capability')));

    function add(picks, suggestedTitle) {
      controls.markChanged();
      const names = new Set(design.contributions.map(c => c.title.trim().toLowerCase()));
      const empty = parts.filter(c => !c.title.trim() && !c.features.length && !c.assets.length && !c.settings.length);
      const added = [];
      for (const { feature, host } of picks) {
        const part = empty.shift() ?? newPart(group);
        const base = suggestedName(feature);
        let title = base;
        for (let n = 1; names.has(title.toLowerCase()); n++) {
          const suffix = n === 1 ? ' · ' + host.slice(0, 25) : ' ' + n;
          title = base.slice(0, 60 - suffix.length) + suffix;
        }
        names.add(title.toLowerCase());
        Object.assign(part, { title, target: feature.target, features: [feature.id] });
        if (!design.contributions.includes(part)) design.contributions.push(part);
        added.push(part);
      }
      if (!capabilityNames()[group].trim()) {
        const title = suggestedTitle || suggestedName(picks[0].feature);
        if (!group) design.capability = title;
        else design.otherCapabilities[group - 1] = title;
      }
      editMapping(added[0]);
    }
  }

  function capability(group) {
    const parts = design.contributions.filter(c => c.group === group);
    if (editing?.group !== group && capabilityNames()[group].trim() && parts.every(c => c.title.trim() && c.features.length)) {
      return node('section', { class: 'panel' }, node('div', { class: 'bundle-title' },
        node('h2', {}, capabilityNames()[group]), button('Edit capability', () => editMapping(parts[0]))),
        stack(parts.map(part => hint(selection.targets[part.target] + ' · ' + part.title + ' · ' + part.features.join(', ')))));
    }
    const name = group === 0 ? field(design, 'capability', 'Capability name')
      : field(design.otherCapabilities, group - 1, 'Capability name');
    const remove = button('Remove capability', () => {
      design.otherCapabilities.splice(group - 1, 1);
      design.contributions = design.contributions.filter(c => c.group !== group);
      for (const c of design.contributions) if (c.group > group) c.group--;
      for (const p of design.otherPresets) p.capabilities = p.capabilities.filter(i => i !== group).map(i => i > group ? i - 1 : i);
      editMapping(design.contributions[0]);
    });
    const mappings = design.contributions.flatMap((part, i) => part.group === group ? [contribution(part, i)] : []);
    return node('section', { class: 'stack design-capability' },
      panel('Capability ' + (group + 1), stack(name, suggestions(group, parts), group === 0
        ? field(design, 'description', 'What does it do?', { required: false, maxlength: 300 })
        : actions(remove))),
      mappings, actions(button('Add contribution', () => {
        const part = newPart(group);
        const other = custom && inventory.find(h => !design.contributions.some(c => c.group === group && c.target === h.id) &&
          h.features.some(f => !h.enabled.includes(f.id)));
        if (other) part.target = other.id;
        design.contributions.push(part);
        editMapping(part);
      })));
  }

  function features() {
    if (!design.contributions.includes(editing)) editing = design.contributions[0];
    design.otherCapabilities ??= [];
    design.otherPresets ??= [];
    show(steps.length - 3, 'Map capabilities to hosts', 'A capability is one choice for the user. Add a contribution for each host that needs to change.',
      stack(panel('What’s already included', ...inventory.map(hostSummary), catalogCheck(ui, inventory.flatMap(h => h.issues ?? []))),
        capabilityNames().map((_, group) => capability(group)),
        actions(button('Add capability', () => {
          design.otherCapabilities.push('');
          editing = newPart(design.otherCapabilities.length);
          design.contributions.push(editing);
          features();
          [...page.querySelectorAll('.design-capability')].at(-1).querySelector('input').focus();
        }))), goBack, 'Define presets', () => {
        const unique = names => new Set(names.map(s => s.trim().toLowerCase())).size === names.length;
        if (!unique(capabilityNames()) || !unique(design.contributions.map(part => part.title)))
          throw Error('Give each capability and each contribution a distinct name.');
        for (const part of design.contributions) {
          if (!part.features.length) throw new Error('Choose a feature for each contribution.');
          const host = inventory.find(h => h.id === part.target);
          const missing = availableAssets(host, part.features).find(a => a.requiredBy && !part.assets.includes(a.entry));
          if (missing) {
            editMapping(part);
            throw new Error('Include ' + missing.entry + ' for ' + part.title + '.');
          }
        }
        presets();
      });
  }

  function presets() {
    design.baseline ??= design.name;
    design.extended ??= design.baseline + ' + ' + design.capability;
    design.baselineTemplate ??= design.baseline;
    design.extendedTemplate ??= design.extended;
    const choices = capabilityNames();
    function extra(item, index) {
      return panel('Additional preset ' + (index + 1), stack(field(item, 'name', 'Preset name'),
        hint('Include these capabilities with the baseline. This name also appears in Create recipe.'),
        choices.map((name, i) => check(name, item.capabilities.includes(i), on => {
          if (on) item.capabilities.push(i);
          else item.capabilities = item.capabilities.filter(x => x !== i);
        })), actions(button('Remove preset', () => { design.otherPresets.splice(index, 1); presets(); }))));
    }
    show(steps.length - 2, 'Name the starting points', 'Presets define what to build. Recipe templates are the choices your team sees.',
      stack(custom ? null : panel('Application', stack(field(design, 'name', 'Application name'),
        columns(field(design, 'id', 'Application ID', { maxlength: 50 }), field(design, 'version', 'Version')))),
        panel('Base features', columns(field(design, 'baseline', 'Baseline preset'), field(design, 'baselineTemplate', 'Baseline template'))),
        panel('With ' + design.capability, columns(field(design, 'extended', 'Extended preset'), field(design, 'extendedTemplate', 'Extended template'))),
        design.otherPresets.map(extra),
        choices.length > 1 ? actions(button('Add preset', () => {
          design.otherPresets.push({ name: '', capabilities: [] });
          presets();
          [...page.querySelectorAll('input[required]')].at(-1).focus();
        })) : null,
        match.readiness ? check('Offer a runtime readiness check at ' + match.readiness, design.readiness, yes => { design.readiness = yes; }) : null),
      features, 'Review application', () => {
        if (design.otherPresets.some(item => !item.capabilities.length)) throw Error('Choose a capability for each additional preset.');
        return summary();
      });
  }

  // A workspace can have unrelated repositories. Pin only the one associated with this design.
  let repositoryId = '';
  async function summary() {
    let repositories = [], warning;
    if (state.settings.gitRecipes && !state.settings.applicationLibrary) {
      try { repositories = await api('/git-repositories'); }
      catch { warning = hint('Could not load Git connections. You can still build without Git.'); }
      if (!current()) return;
    }
    const repository = node('select', { onchange: e => {
      repositoryId = e.target.value;
      if (warning) warning.hidden = true;
      error.textContent = '';
    } },
      new Option(match.source ? 'Keep the source provided by the host' : 'No Git repository', ''),
      repositories.map(r => new Option(r.remote + ' · ' + r.branch, r.id)));
    const unavailable = repositoryId && !repositories.some(r => r.id === repositoryId) ? repositoryId : null;
    if (unavailable) {
      warning = hint('Your selected repository is unavailable. Choose a replacement or explicitly clear the selection.');
      const missing = new Option('Previously selected repository (unavailable)', unavailable);
      missing.disabled = true;
      repository.add(missing);
    }
    repository.value = repositoryId;
    const template = (title, preset) => title === preset ? title : title + ' → ' + preset;
    show(steps.length - 1, 'Review ' + design.name, design.id + ' · v' + design.version + ' · ' + selection.platform,
      stack(panel('Recipe templates', stack(p(template(design.baselineTemplate, design.baseline) + ' · Baseline'),
        p(template(design.extendedTemplate, design.extended) + ' · Adds ' + design.capability),
        ...design.otherPresets.map(item => p(item.name + ' · Adds ' + item.capabilities.map(i => capabilityNames()[i]).join(', '))))),
      panel('Build record', stack(
        p('Each build records ' + design.id + ' v' + design.version + ' and a fingerprint of the inputs used for all its images.'),
        repositories.length || unavailable ? label('Git repository (optional)', repository) : null,
        repositories.length ? hint('Choose a linked branch to record its current commit when you export. Studio won’t push your changes.') : null,
        warning)),
      selection.custom?.probe ? panel('Readiness check', p(selection.targets[selection.custom.probe.target] + ' · HTTP ' +
        selection.custom.probe.port + selection.custom.probe.path)) : null,
      inventory.map(host => panel(selection.targets[host.id], stack(
        node('code', {}, match.hosts.find(h => h.id === host.id).image),
        custom ? hint((host.id === match.primary ? 'Primary · ' : '') + host.id + ' · ' +
          match.hosts.find(h => h.id === host.id).options.runtimeKind) : null,
        hostSummary(host),
        ...design.contributions.filter(c => c.target === host.id).map(c => stack(node('h3', {}, capabilityNames()[c.group] + ' · ' + c.title),
          p(c.features.join(' · ')),
          ...optionalPackages(host, c.features)
            .map(pin => hint('Adds ' + pin.id + ' ' + pin.version + ' from ' + pin.source)),
          ...c.settings.map(s => hint(s.feature + ' · ' + s.name + ' enabled')),
          ...c.assets.map(entry => hint('Include ' + entry)))),
        !design.contributions.some(c => c.target === host.id) ? hint('Unchanged in every preset.') : null)))),
      presets, 'Check and export', async () => {
        if (repositoryId === unavailable) throw Error('Choose a different source for the build record before exporting.');
        const result = await api(path + 'create', { ...design, selection, gitRepositoryId: repositoryId || null });
        if (!current()) return;
        controls.markSaved();
        const install = button('Review installation', async () => {
          install.disabled = true;
          try {
            const pending = await api(path + 'review-export/' + result.id + (ui.upgradeFrom ? '?from=' + encodeURIComponent(ui.upgradeFrom) : ''), {});
            if (current()) review(pending);
          } catch (e) { error.textContent = e.message; install.disabled = false; }
        });
        page.replaceChildren(heading('Your application is ready', 'All presets passed composition checks. Install the application to create a recipe and build its images.'),
          describe(result.summary, false), panel('Portable bundle', stack(hint(result.name + ' · ' + (result.bytes / 1048576).toFixed(1) + ' MiB'),
            actions(primaryLink('Download bundle', ui.apiUrl(path + 'download/' + result.id)), install, button('Edit choices', summary)), error)));
        window.scrollTo(0, 0);
      }, 'Checking all presets, package hashes and the portable ZIP with the receiving planner…');
  }
  if (custom) {
    if (ui.upgradeFrom) controls.markChanged();
    customHosts(ui, controls, result => {
      ({ design, selection, inventory, match, back: goBack } = result);
      if (!design.contributions.length) design.contributions.push(newPart());
      features();
    });
  } else hosts();
}

export function authoringControls(ui, current, page, steps, cancel) {
  const { node, label, p, link, button, heading } = ui;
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
  // Keep the guard across Back and Next. Searches and disclosures never edit the model.
  let dirty = false;
  const release = protectChanges(() => dirty, 'Discard unsaved ' + (cancel.startsWith('#/hosts') ? 'host' : 'application') + ' changes?');
  function markSaved() { dirty = false; }
  function markChanged(event) {
    if (event?.target.type !== 'search') dirty = true;
  }
  function show(step, title, intro, content, back, action, next, busy = 'Checking your choices…') {
    error.textContent = '';
    const progress = node('p', { role: 'status', class: 'hint' });
    const controls = node('fieldset', { class: 'bundle-fields' }, content, progress, error,
      node('div', { class: 'bundle-actions' }, back ? button('Back', back) : link('Cancel', cancel, 'button'),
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
    form.addEventListener('input', markChanged, true);
    form.addEventListener('change', markChanged, true);
    page.replaceChildren(node('ol', { class: 'steps author-steps', 'aria-label': 'Application progress' },
      steps.map((text, i) => node('li', { class: i <= step ? 'reached' : '', 'aria-current': i === step ? 'step' : null },
        node('span', {}, i + 1), text))), heading(title, intro), form);
    page.querySelector('h1').tabIndex = -1;
    page.querySelector('h1').focus();
    window.scrollTo(0, 0);
  }

  return { stack, columns, actions, more, show, choice, field, check, hint, current, error, markChanged, markSaved, release };
}
