import { catalogCheck, requiredPins } from './feature-dependencies.js';
// Only unchanged package versions can retain manually declared feature names.
export function replaceHostPackages(h, picks) {
  h.reviewId = null;
  h.baseDependencies = [];
  // A different version may declare different features.
  h.packageFeatures = (h.packageFeatures || []).filter(f => {
    const id = f.packageId.toLowerCase();
    return picks.has(id) && picks.get(id).version === h.packages.find(pkg => pkg.id.toLowerCase() === id)?.version;
  });
  h.packages = [...picks.values()].map(({ id, version }) => ({ id, version }));
}

// The form collects names and choices. Studio resolves image and package identities on the worker.
export function customHosts(ui, controls, done, editor) {
  const { state, node, panel, api, p, button, label, browsePackages } = ui;
  const { stack, columns, actions, more, show, choice, field, check, hint, current } = controls;
  const zero = '00000000-0000-0000-0000-000000000000';
  const slug = s => s.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 50).replace(/-$/, '');
  const design = { name: '', id: '', version: '1.0.0', capability: '', description: '', contributions: [],
    readiness: false, otherCapabilities: [], otherPresets: [], enabled: {} };
  const host = () => ({ id: '', label: '', image: '', provided: [], packages: [], sourceId: zero,
    profileDirectory: 'app/profile', shellDirectory: 'app/profile', packageFolder: 'packages',
    options: { runtimeKind: '', shell: 'default', feedName: 'baked', desiredFile: 'profile-desired.json' } });
  const custom = { manifest: 'package.json', hosts: [host()] };
  const model = { platform: state.settings.defaultPlatform || 'linux/amd64' };
  const saved = editor?.initial || ui.hosts?.find(item => item.id === ui.requestedHost);
  if (!saved && editor?.base) {
    custom.hosts[0].image = editor.base.reference;
    model.platform = editor.base.platforms[0];
  }
  if (saved) {
    model.platform = saved.platform;
    custom.manifest = saved.manifest;
    custom.hosts = [structuredClone(saved.host)];
    custom.probe = structuredClone(saved.probe);
  }
  if (ui.design) {
    Object.assign(design, ui.design);
    Object.assign(custom, ui.design.selection.custom);
    model.platform = ui.design.selection.platform;
    design.version = design.version.replace(/\d+$/, patch => String(Number(patch) + 1));
  }
  let primary = custom.hosts.find(h => h.id === custom.primary) || custom.hosts[0], inventory, selection, manifestHints;
  // Dependency decisions apply only to the same image and architecture.
  const baseKey = h => model.platform + '@' + h.image;
  const reviewedBase = new WeakMap(custom.hosts.map(h => [h, baseKey(h)]));
  function names(obj, key, title, placeholder) {
    const name = field(obj, key, title, { placeholder });
    const id = field(obj, 'id', title.replace('name', 'ID'), { maxlength: 50, pattern: '[a-z0-9]+(-[a-z0-9]+)*' });
    let last = slug(obj[key]);
    name.querySelector('input').addEventListener('input', () => {
      if (!obj.id || obj.id === last) obj.id = id.querySelector('input').value = slug(obj[key]);
      last = slug(obj[key]);
    });
    return columns(name, id);
  }
  function identity() {
    show(0, ui.upgradeFrom ? 'Review package updates' : 'Design your application',
      ui.upgradeFrom ? 'Choose a new version of ' + design.id + '. Recheck base dependencies on changed hosts and enter any manual feature names for updated packages again.'
        : 'Give this application a name and a version. Each host you add will produce a separate image.',
      panel('Application', stack(ui.upgradeFrom
        ? field(design, 'name', 'Application name') : names(design, 'name', 'Application name', 'Order management'),
        ui.upgradeFrom ? node('div', { class: 'catalog-rows', tabindex: 0 }, ui.upgradeChanges.map(change => p(change, 'hint'))) : null,
        columns(field(design, 'version', 'Version', { pattern: '[0-9]+[.][0-9]+[.][0-9]+' }),
          choice(model, 'platform', 'Build platform', state.settings.platforms.map(v => [v, v]))))),
      null, 'Define hosts', editHosts);
  }
  function editHosts() {
    const images = () => {
      const current = state.bases.filter(b => !b.archived && b.platforms.includes(model.platform));
      if (!state.settings.applicationLibrary) return current;
      const approved = state.settings.approvedImages || [];
      return [
        ...current.filter(b => b.builtIn || approved.includes(b.reference) || state.settings.workspaceImages?.includes(b.reference)),
        ...approved.filter(pin => !state.bases.some(b => b.reference === pin)).map(reference => ({
          id: reference, reference, name: reference.split('@')[0] + ' · ' + reference.slice(-10)
        }))
      ];
    };
    const refresh = () => pageHosts.replaceChildren(...custom.hosts.map(hostPanel));
    const pageHosts = stack();
    function hostPanel(h, index) {
      const o = h.options;
      const platform = editor ? choice(model, 'platform', 'Build platform', state.settings.platforms.map(p => [p, p]), refresh) : null;
      const nameFields = names(h, 'label', 'Host name', index ? 'Web app' : 'Backend');
      const runtime = field(o, 'runtimeKind', 'Runtime kind', { placeholder: 'orders.api', maxlength: 128 });
      let previous = h.id;
      nameFields.addEventListener('input', () => {
        if (!o.runtimeKind || o.runtimeKind === previous) o.runtimeKind = runtime.querySelector('input').value = h.id;
        previous = h.id;
      });
      const base = node('input', { required: true, maxlength: 512, value: h.image, placeholder: 'registry.example.com/team/host@sha256:…',
        oninput: e => { h.image = e.target.value.trim(); saved.value = images().find(b => b.reference === h.image)?.id || ''; } });
      const saved = node('select', { onchange: () => { base.value = h.image = images().find(b => b.id === saved.value)?.reference || ''; } },
        new Option(state.settings.applicationLibrary ? 'Choose a base image' : 'Enter an image reference', ''), images().map(b => new Option(b.name, b.id)));
      saved.value = images().find(b => b.reference === h.image)?.id || '';
      if (state.settings.applicationLibrary) {
        base.readOnly = true;
        saved.required = true;
      }
      const mode = node('input', { type: 'radio', name: 'primaryHost', checked: h === primary, onchange: () => { primary = h; } });
      const remove = button('Remove host', () => {
        controls.markChanged();
        custom.hosts.splice(index, 1);
        if (primary === h) primary = custom.hosts[0];
        refresh();
      });
      return panel(editor ? 'Host and base image' : 'Host ' + (index + 1), stack(nameFields,
        platform,
        columns(label('Base image', saved), runtime),
        hint('The runtime kind matches the compatibility metadata published with your packages.'),
        label('Pinned image reference', base, 'Use an image that reads CShells configuration and a baked Nuplane feed.'),
        more('Shell and package locations', hint('Defaults match the stock CShells host. Use paths relative to the image root.'),
          columns(field(o, 'shell', 'Shell name'), field(h, 'shellDirectory', 'Directory for shells.json')),
          columns(field(o, 'feedName', 'Baked feed name'), field(h, 'profileDirectory', 'Nuplane profile directory')),
          columns(field(h, 'packageFolder', 'Package folder in the profile'),
            choice(o, 'desiredFile', 'Desired package file', [['profile-desired.json', 'profile-desired.json'], ['desired.json', 'desired.json']]))),
        editor ? null : node('div', { class: 'bundle-title' }, node('label', { class: 'check' }, mode, 'Primary host'),
          custom.hosts.length > 1 ? remove : null)));
    }
    refresh();
    const available = (ui.hosts || []).filter(item => item.platform === model.platform);
    const picker = node('select', {}, new Option('Choose a saved host', ''), available.map(item => new Option(item.name, item.id)));
    const warning = p('', 'form-error');
    warning.setAttribute('role', 'alert');
    const addSaved = button('Use definition', () => {
      const item = available.find(item => item.id === picker.value);
      if (!item) return;
      const first = custom.hosts.length === 1 && !primary.label && !primary.image && !primary.id;
      if (!first && custom.hosts.length >= 16) { warning.textContent = 'An application supports up to 16 hosts.'; return; }
      if (!first && custom.manifest !== item.manifest) { warning.textContent = 'All hosts must use the same feature manifest file. Change the definition or use a separate application.'; return; }
      const selected = structuredClone(item.host);
      reviewedBase.set(selected, baseKey(selected));
      if (first) {
        primary = selected;
        custom.hosts = [primary];
        custom.manifest = item.manifest;
      } else custom.hosts.push(selected);
      if (item.probe && !custom.probe) custom.probe = structuredClone(item.probe);
      refresh();
      warning.textContent = '';
      picker.value = '';
      addSaved.disabled = true;
      pageHosts.lastChild.querySelector('input').focus();
    });
    addSaved.disabled = true;
    picker.addEventListener('change', () => { addSaved.disabled = !picker.value; warning.textContent = ''; });
    const library = !editor && available.length ? panel('Reuse a host', stack(
      columns(label('Host definition', picker), actions(addSaved)), warning,
      hint('These definitions match ' + model.platform + '. Changes here affect only this application.'))) : null;
    show(editor ? 0 : 1, editor ? editor.title : 'Which hosts make up ' + design.name + '?',
      editor ? 'Choose an image that runs Nuplane and CShells. You can reuse this setup across applications.' :
        'Choose the base image and runtime for each host. The primary host is the default for new mappings.',
      stack(library, pageHosts, actions(editor ? null : button('Add host', () => {
        if (custom.hosts.length === 16) return;
        controls.markChanged();
        custom.hosts.push(host()); refresh(); pageHosts.lastChild.querySelector('input').focus();
      }), node('a', { href: state.settings.applicationLibrary ? '#/bases' : '#/explore', target: '_blank', rel: 'noopener' }, state.settings.applicationLibrary ? 'Manage base images ↗' : 'Find an image in a registry ↗'),
        editor ? null : node('a', { href: '#/hosts', target: '_blank', rel: 'noopener' }, 'Manage host definitions ↗'))),
      editor ? null : identity, 'Choose inputs', () => {
        const hosts = custom.hosts;
        if (new Set(hosts.map(h => h.id)).size !== hosts.length || new Set(hosts.map(h => h.label.trim().toLowerCase())).size !== hosts.length)
          throw Error('Use a different name and ID for each host.');
        if (hosts.some(h => !/@sha256:[a-f0-9]{64}$/.test(h.image))) throw Error('Pin each base image with its full SHA-256 digest.');
        for (const h of hosts) {
          if (reviewedBase.get(h) !== baseKey(h)) h.baseDependencies = [];
          reviewedBase.set(h, baseKey(h));
        }
        custom.primary = primary.id;
        inputs();
      });
  }
  function inputs() {
    const probe = custom.probe ?? { target: custom.primary, port: 8080, path: '/health/ready' };
    if (!custom.hosts.some(h => h.id === probe.target)) probe.target = custom.primary;
    const probeFields = node('fieldset', { class: 'bundle-fields' },
      choice(probe, 'target', 'Host to check', custom.hosts.map(h => [h.id, h.label])),
      columns(field(probe, 'port', 'HTTP port', { type: 'number', min: 1, max: 65535 }), field(probe, 'path', 'Health path')));
    probeFields.hidden = probeFields.disabled = !custom.probe;
    const health = panel('Optional readiness check', stack(
      state.settings.applicationLibrary ? hint('Saved for use on a local worker. Cloud builds do not run your images.') : null,
      check(state.settings.applicationLibrary ? 'Include a readiness check in the bundle' : 'Offer an HTTP check after a build', !!custom.probe, yes => {
        probeFields.hidden = probeFields.disabled = !yes;
        custom.probe = yes ? probe : null;
      }), probeFields));
    const sources = state.sources.filter(s => !s.archived && !s.builtIn);
    const refresh = button('Refresh sources', async () => {
      try {
        refresh.disabled = true;
        state.sources = await api('/package-sources');
        if (current()) inputs();
      } catch (e) { refresh.disabled = false; error.textContent = e.message; }
    });
    const error = p('', 'form-error');
    function suppliedDependencies(h) {
      const inventory = stack();
      const image = () => state.bases.find(b => !b.archived && b.reference === h.image && b.platforms.includes(model.platform));
      const selected = () => h.baseDependencies || [];
      const describe = () => selected().map(p => p.id + ' ' + p.version).join(', ');
      const reset = button('Bake all dependencies', () => { h.baseDependencies = []; inventory.replaceChildren(); });
      if (selected().length) inventory.append(hint('Supplied by this base image · ' + describe()), reset);
      const review = button('Review dependencies', async () => {
        review.disabled = true;
        const progress = p('Resolving packages…', 'hint');
        inventory.prepend(progress);
        try {
          let base = image();
          if (!base) {
            base = await api('/bases', { name: h.label.slice(0, 40) + ' ' + h.image.slice(-10) + ' ' + model.platform.slice(6),
              reference: h.image, platforms: [model.platform] });
            state.bases.push(base);
          }
          if (!inventory.isConnected) return;
          const result = await api('/dependency-reviews', { baseId: base.id, platform: model.platform, sourceId: h.sourceId, packages: h.packages });
          if (!current() || !inventory.isConnected) return;
          const transitive = result.packages.filter(p => !p.direct);
          const matches = (pkg, pin) => pkg.id.toLowerCase() === pin.id.toLowerCase() && pkg.version === pin.version;
          const stale = selected().filter(pin => !transitive.some(pkg => matches(pkg, pin)));
          const rows = transitive.map(pkg => check(node('span', {}, pkg.id + ' ' + pkg.version, hint(pkg.sourceName)),
            selected().some(pin => matches(pkg, pin)), yes => {
              h.baseDependencies = selected().filter(pin => !matches(pkg, pin));
              if (yes) h.baseDependencies.push({ id: pkg.id, version: pkg.version });
            }));
          inventory.replaceChildren(hint(transitive.length ? 'Select only versions your image already provides. Studio omits their dependencies unless another package needs them.' :
            'These packages have no transitive dependencies.'), ...rows);
          if (stale.length) inventory.prepend(p('The dependency graph has changed. Clear the previous choices and review again.', 'form-error'), reset);
        } catch (e) { progress.className = 'form-error'; progress.textContent = e.message; }
        finally { if (progress.className === 'hint') progress.remove(); review.disabled = false; }
      });
      const section = more('Dependencies supplied by the base image',
        hint('Studio includes transitive dependencies by default. Review them if the base already supplies libraries such as CShells. Changing the image, platform or package selection clears your choices.'),
        image() ? null : hint('Reviewing dependencies also registers this pinned image in Base images.'), actions(review), inventory);
      section.open = !!selected().length;
      return section;
    }
    function packages(h) {
      const browser = stack();
      const draw = () => {
        const source = sources.find(s => s.id === h.sourceId);
        if (!source) { browser.replaceChildren(); return; }
        const picks = new Map(h.packages.map(item => [item.id.toLowerCase(), item]));
        const aliases = stack();
        function drawNames() {
          aliases.replaceChildren();
          if (!h.packages.length) return;
          const fields = h.packages.map(pkg => {
            const names = () => h.packageFeatures?.find(f => f.packageId.toLowerCase() === pkg.id.toLowerCase());
            const input = node('textarea', { rows: 2, maxlength: 8000, placeholder: 'One feature name per line',
              oninput: () => {
                const features = input.value.split(/[,\s]+/).filter(Boolean);
                const previous = names();
                h.packageFeatures = (h.packageFeatures || []).filter(f => f !== previous);
                if (features.length) h.packageFeatures.push({ packageId: pkg.id, features });
              } }, names()?.features.join('\n') || '');
            return label('CShells features in ' + pkg.id, input);
          });
          const manual = more('Packages without a feature manifest',
            hint('Leave blank for discovery. For a package without a manifest, enter its exact CShells feature names. Studio checks the package but cannot verify these names until you run the image.'), ...fields);
          manual.open = !!h.packageFeatures?.length;
          aliases.append(manual, suppliedDependencies(h));
        }
        drawNames();
        browser.replaceChildren(browsePackages(source, picks, () => {
          replaceHostPackages(h, picks);
          drawNames();
        }), aliases);
      };
      const unavailable = h.sourceId !== zero && !sources.some(s => s.id === h.sourceId);
      draw();
      const provided = node('textarea', { rows: 2, placeholder: 'One CShells feature name per line', maxlength: 8000,
        oninput: e => { h.provided = e.target.value.split(/[,\s]+/).filter(Boolean); } }, h.provided.join('\n'));
      return panel(h.label, stack(choice(h, 'sourceId', 'Package source',
        [[zero, 'Use only features built into this image'], ...(unavailable ? [[h.sourceId, 'Unavailable source · restore or replace']] : []), ...sources.map(s => [s.id, s.name])],
        () => { h.packages = []; h.packageFeatures = []; h.baseDependencies = []; draw(); }), browser,
        label('Features built into the image', provided, 'Optional. Enter features the base image already provides. Studio reads package features separately.')));
    }
    show(editor ? 1 : 2, editor ? 'What does this host provide?' : 'Find features for each host',
      editor ? 'Choose packages, list features included in the image, or leave these choices for the application designer.' :
        'Choose packages to inspect or list features supplied by a host. You’ll decide which ones to enable next.',
      stack(custom.hosts.map(packages),
        panel('Package discovery', stack(
          hint('Connect feeds and set trusted sources for dependencies. After adding a feed, refresh this list.'),
          actions(node('a', { href: '#/sources', target: '_blank', rel: 'noopener' }, 'Manage package sources ↗'), refresh), error,
          more('Feature discovery settings', field(custom, 'manifest', 'Feature manifest file', { maxlength: 100 }),
            hint('Studio looks for this file inside each package. Change the name only if your packages use a different file. You can enter CShells names for packages without a manifest.')))),
        health, editor ? null : hint('Continuing saves new image pins and resolves the selected packages on this worker.')),
      editHosts, editor ? 'Review definition' : 'Discover features', async () => {
        if (custom.hosts.some(h => h.sourceId !== zero && !sources.some(s => s.id === h.sourceId)))
          throw Error('A package source is unavailable. Restore it and refresh sources, or choose another.');
        if (custom.hosts.some(h => h.sourceId !== zero && !h.packages.length)) throw Error('Select at least one package from each chosen source.');
        if (custom.probe) custom.probe.port = Number(custom.probe.port);
        if (editor) {
          const item = { name: model.name ?? saved?.name ?? primary.label.trim(), platform: model.platform, manifest: custom.manifest,
            host: primary, probe: custom.probe, revision: saved?.revision };
          return editor.review(item, () => { model.name = item.name; inputs(); });
        }
        design.readiness = !!custom.probe;
        const result = await api('/application-bundles/discover', { reference: '', revision: '', platform: model.platform, sources: {}, targets: {}, custom });
        if (!current()) return;
        selection = result.selection;
        manifestHints = result.manifestHints ?? [];
        inventory = result.hosts;
        for (const h of inventory) {
          h.features.push(...h.provided.map(id => ({ id, requires: [], publicBooleanSettings: [], packageId: null })));
          h.enabled = (design.enabled[h.id] || []).filter(id => h.features.some(f => f.id === id));
        }
        baseline();
      }, 'Resolving dependencies and inspecting packages…');
  }
  function baseline() {

    function hostCard(h) {
      const rows = stack(), count = hint('');
      const filter = node('input', { type: 'search', placeholder: 'Search features or packages', oninput: draw,
        onkeydown: e => { if (e.key === 'Enter') e.preventDefault(); } });
      rows.classList.add('author-results');
      function draw() {
        const q = filter.value.trim().toLowerCase();
        const matches = h.features.filter(f => [f.id, f.packageId, f.displayName].join(' ').toLowerCase().includes(q));
        rows.replaceChildren(...matches.map(f => check(node('span', {}, f.id, hint(f.packageId || 'Built into the image')),
          h.enabled.includes(f.id), on => { if (on) h.enabled.push(f.id); else h.enabled.splice(h.enabled.indexOf(f.id), 1); update(); })));
        if (!matches.length) rows.append(hint('No matching features. Check the package manifest name and runtime kind, or enter the CShells names for packages without a manifest on the previous step.'));
      }
      function update() {
        count.textContent = h.enabled.length + ' of ' + h.features.length + ' features always on';
        const stock = requiredPins(h, h.enabled);
        h.packages.forEach(pin => { pin.optional = !stock.has(pin.id); });
        design.enabled[h.id] = h.enabled;
      }
      draw(); update();
      return panel(selection.targets[h.id], stack(count, catalogCheck(ui, h.issues), filter, rows,
        ...(custom.hosts.find(host => host.id === h.id).baseDependencies || []).map(pin => hint('Provided by the base · ' + pin.id + ' ' + pin.version)),
        h.packages.length ? more('Packages available to bake · ' + h.packages.length, h.packages.map(pin => p(pin.id + ' ' + pin.version + ' · ' + pin.source))) : null));
    }
    show(3, 'What should always be enabled?', 'Checked features go into every preset. Leave features unchecked to map them to capabilities.',
      stack(manifestHints.length ? panel('Other manifest files found', stack(
        hint('Studio checked ' + custom.manifest + '. Choose another file to return to inputs, then discover features again for all hosts.'),
        actions(...manifestHints.map(file => button('Use ' + file, () => {
          controls.markChanged();
          custom.manifest = file;
          inputs();
        }))))) : null, inventory.map(hostCard)), inputs, 'Map capabilities', () => {
        if (!inventory.some(h => h.features.some(f => !h.enabled.includes(f.id))))
          throw Error('Leave at least one feature available for your first capability. You can also go back and add a package or a built-in feature.');
        design.enabled = Object.fromEntries(inventory.map(h => [h.id, h.enabled]));
        for (const part of design.contributions) {
          const target = inventory.find(h => h.id === part.target);
          if (!target) part.target = custom.primary;
          part.features = part.features.filter(id => target?.features.some(f => f.id === id) && !target.enabled.includes(id));
          part.settings = part.settings.filter(s => target?.enabled.includes(s.feature) &&
            target.features.some(f => f.id === s.feature && f.publicBooleanSettings.includes(s.name)));
        }
        done({ design, selection, inventory, match: { hosts: custom.hosts, primary: custom.primary, guidance: {} }, back: baseline });
      });
  }
  if (editor) editHosts(); else identity();
}
