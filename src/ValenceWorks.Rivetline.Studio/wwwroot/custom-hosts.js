// The form collects names and choices. Studio resolves image and package identities on the worker.
export function customHosts(ui, controls, done) {
  const { state, node, panel, api, p, button, label, browsePackages } = ui;
  const { stack, columns, actions, more, show, choice, field, check, hint, current } = controls;
  const zero = '00000000-0000-0000-0000-000000000000';
  const slug = s => s.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '').slice(0, 50).replace(/-$/, '');
  const design = { name: '', id: '', version: '1.0.0', capability: '', description: '', contributions: [],
    readiness: false, otherCapabilities: [], otherPresets: [], enabled: {} };
  const host = () => ({ id: '', label: '', image: '', provided: [], packages: [], sourceId: zero,
    profileDirectory: 'app/profile', shellDirectory: 'app/profile', packageFolder: 'packages',
    options: { runtimeKind: '', shell: 'default', feedName: 'baked', desiredFile: 'profile-desired.json' } });
  const custom = { source: { repository: '', revision: '' }, manifest: 'package.json', hosts: [host()] };
  const model = { platform: state.settings.defaultPlatform || 'linux/amd64' };
  let primary = custom.hosts[0], inventory, selection;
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
    const repository = field(custom.source, 'repository', 'Repository URL', { type: 'url', maxlength: 512, pattern: 'https://.+', placeholder: 'https://github.com/team/orders' });
    const commit = field(custom.source, 'revision', 'Commit SHA', { maxlength: 64, pattern: '[a-f0-9]{40}([a-f0-9]{24})?', placeholder: 'Full Git commit hash' });
    repository.addEventListener('input', () => {
      const match = custom.source.repository.match(/^(https:\/\/[^?#]+?)\/(?:-\/)?commit\/([0-9a-f]{40}(?:[0-9a-f]{24})?)\/?$/);
      if (!match) return;
      repository.querySelector('input').value = custom.source.repository = match[1];
      commit.querySelector('input').value = custom.source.revision = match[2];
    });
    show(0, 'Design your application', 'Give this application a name and a version. Each host you add will produce a separate image.',
      stack(panel('Application', stack(names(design, 'name', 'Application name', 'Order management'),
        columns(field(design, 'version', 'Version', { pattern: '[0-9]+[.][0-9]+[.][0-9]+' }),
          choice(model, 'platform', 'Build platform', ['linux/amd64', 'linux/arm64'].map(v => [v, v]))))),
        panel('Source for the build receipt', stack(hint('Paste a GitHub commit link to fill in both fields, or enter the repository and commit separately. Studio records these without cloning the repository.'),
          repository, commit))),
      null, 'Define hosts', editHosts);
  }
  function editHosts() {
    const images = state.bases.filter(b => !b.archived && b.platforms.includes(model.platform));
    const refresh = () => pageHosts.replaceChildren(...custom.hosts.map(hostPanel));
    const pageHosts = stack();
    function hostPanel(h, index) {
      const o = h.options;
      const nameFields = names(h, 'label', 'Host name', index ? 'Web app' : 'Backend');
      const runtime = field(o, 'runtimeKind', 'Runtime kind', { placeholder: 'orders.api', maxlength: 128 });
      let previous = h.id;
      nameFields.addEventListener('input', () => {
        if (!o.runtimeKind || o.runtimeKind === previous) o.runtimeKind = runtime.querySelector('input').value = h.id;
        previous = h.id;
      });
      const base = node('input', { required: true, maxlength: 512, value: h.image, placeholder: 'registry.example.com/team/host@sha256:…',
        oninput: e => { h.image = e.target.value.trim(); saved.value = images.find(b => b.reference === h.image)?.id || ''; } });
      const saved = node('select', { onchange: () => { base.value = h.image = images.find(b => b.id === saved.value)?.reference || ''; } },
        new Option('Enter an image reference', ''), images.map(b => new Option(b.name, b.id)));
      saved.value = images.find(b => b.reference === h.image)?.id || '';
      const mode = node('input', { type: 'radio', name: 'primaryHost', checked: h === primary, onchange: () => { primary = h; } });
      const remove = button('Remove host', () => {
        custom.hosts.splice(index, 1);
        if (primary === h) primary = custom.hosts[0];
        refresh();
      });
      return panel('Host ' + (index + 1), stack(nameFields,
        columns(label('Base image', saved), runtime),
        hint('The runtime kind matches the compatibility metadata published with your packages.'),
        label('Pinned image reference', base, 'Use an image that reads CShells configuration and a baked Nuplane feed.'),
        more('Shell and package locations', hint('Defaults match the stock CShells host. Use paths relative to the image root.'),
          columns(field(o, 'shell', 'Shell name'), field(h, 'shellDirectory', 'Directory for shells.json')),
          columns(field(o, 'feedName', 'Baked feed name'), field(h, 'profileDirectory', 'Nuplane profile directory')),
          columns(field(h, 'packageFolder', 'Package folder in the profile'),
            choice(o, 'desiredFile', 'Desired package file', [['profile-desired.json', 'profile-desired.json'], ['desired.json', 'desired.json']]))),
        node('div', { class: 'bundle-title' }, node('label', { class: 'check' }, mode, 'Primary host'),
          custom.hosts.length > 1 ? remove : null)));
    }
    refresh();
    show(1, 'Which hosts make up ' + design.name + '?', 'Choose the base image and runtime for each host. The primary host is the default for new mappings.',
      stack(pageHosts, actions(button('Add host', () => {
        if (custom.hosts.length === 16) return;
        custom.hosts.push(host()); refresh(); pageHosts.lastChild.querySelector('input').focus();
      }), node('a', { href: '#/explore', target: '_blank', rel: 'noopener' }, 'Find an image in a registry ↗'))),
      identity, 'Choose inputs', () => {
        const hosts = custom.hosts;
        if (new Set(hosts.map(h => h.id)).size !== hosts.length || new Set(hosts.map(h => h.label.trim().toLowerCase())).size !== hosts.length)
          throw Error('Use a different name and ID for each host.');
        if (hosts.some(h => !/@sha256:[a-f0-9]{64}$/.test(h.image))) throw Error('Pin each base image with its full SHA-256 digest.');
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
      check('Offer an HTTP check after a build', !!custom.probe, yes => {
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
    function packages(h) {
      const browser = stack();
      const draw = () => {
        const source = sources.find(s => s.id === h.sourceId);
        if (!source) { browser.replaceChildren(); return; }
        const picks = new Map(h.packages.map(item => [item.id.toLowerCase(), item]));
        browser.replaceChildren(browsePackages(source, picks, () => {
          h.packages = [...picks.values()].map(({ id, version }) => ({ id, version }));
        }));
      };
      if (!sources.some(s => s.id === h.sourceId)) { h.sourceId = zero; h.packages = []; }
      draw();
      const provided = node('textarea', { rows: 2, placeholder: 'One CShells feature name per line', maxlength: 8000,
        oninput: e => { h.provided = e.target.value.split(/[,\s]+/).filter(Boolean); } }, h.provided.join('\n'));
      return panel(h.label, stack(choice(h, 'sourceId', 'Package source',
        [[zero, 'Use only features built into this image'], ...sources.map(s => [s.id, s.name])],
        () => { h.packages = []; draw(); }), browser,
        label('Features built into the image', provided, 'Optional. Enter features the base image already provides. Studio reads package features separately.')));
    }
    show(2, 'Find features for each host', 'Choose packages to inspect or list features supplied by a host. You’ll decide which ones to enable next.',
      stack(panel('Package discovery', stack(field(custom, 'manifest', 'Feature manifest file', { maxlength: 100 }),
        hint('The metadata file at the root of each NuGet package. Studio matches declarations to each runtime kind. Dependencies follow your trusted source rules.'),
        actions(node('a', { href: '#/sources', target: '_blank', rel: 'noopener' }, 'Manage package sources ↗'), refresh), error)),
        custom.hosts.map(packages), health, hint('Continuing saves new image pins and resolves the selected packages on this worker.')),
      editHosts, 'Discover features', async () => {
        if (custom.hosts.some(h => h.sourceId !== zero && !h.packages.length)) throw Error('Select at least one package from each chosen source.');
        if (custom.probe) custom.probe.port = Number(custom.probe.port);
        design.readiness = !!custom.probe;
        const result = await api('/application-bundles/discover', { reference: '', revision: '', platform: model.platform, sources: {}, targets: {}, custom });
        if (!current()) return;
        selection = result.selection;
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
        if (!matches.length) rows.append(hint('No matching features. Check the package manifest name and runtime kind, or list built-in features on the previous step.'));
      }
      function update() {
        count.textContent = h.enabled.length + ' of ' + h.features.length + ' features always on';
        const pins = new Map(h.packages.map(pin => [pin.id.toLowerCase(), pin]));
        const needed = ids => {
          const seen = new Set();
          function include(id) {
            const pin = pins.get(id.toLowerCase());
            if (!pin || seen.has(pin.id)) return;
            seen.add(pin.id);
            (pin.dependencies || []).forEach(include);
          }
          h.features.filter(f => ids.includes(f.id) && f.packageId).forEach(f => include(f.packageId));
          return seen;
        };
        h.requiredPins = needed;
        const stock = needed(h.enabled);
        h.packages.forEach(pin => { pin.optional = !stock.has(pin.id); });
        design.enabled[h.id] = h.enabled;
      }
      draw(); update();
      return panel(selection.targets[h.id], stack(count, filter, rows,
        h.packages.length ? more('Resolved packages · ' + h.packages.length, h.packages.map(pin => p(pin.id + ' ' + pin.version + ' · ' + pin.source))) : null));
    }
    show(3, 'What should always be enabled?', 'Checked features go into every preset. Leave features unchecked to map them to capabilities.',
      stack(inventory.map(hostCard)), inputs, 'Map capabilities', () => {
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
  identity();
}
