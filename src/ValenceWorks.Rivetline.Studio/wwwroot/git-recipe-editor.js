const emptyTarget = () => ({ name: '', platform: 'linux/amd64', baseImage: '', context: 'context' });
export const newGitRecipe = () => JSON.stringify({ schemaVersion: 1, targets: [emptyTarget()] }, null, 2) + '\n';

const record = value => value !== null && typeof value === 'object' && !Array.isArray(value);
const optionalText = value => value == null || typeof value === 'string';

// Refuse to reserialize ambiguous input. JSON.parse alone discards duplicate keys
// and rounds large integers, including in sections the visual editor doesn't own.
function readRecipe(text) {
  let keys = 0;
  const recipe = JSON.parse(text, (_, value) => {
    if (record(value)) keys += Object.keys(value).length;
    if (typeof value === 'number' && !Number.isSafeInteger(value)) throw new Error();
    return value;
  });
  const colons = text.replace(/"(?:[^"\\]|\\.)*"/g, '').match(/:/g);
  if (keys !== (colons?.length ?? 0) || recipe?.schemaVersion !== 1 ||
      !Array.isArray(recipe.targets) || !recipe.targets.length ||
      !recipe.targets.every(t => record(t) &&
        [t.name, t.platform, t.context, t.baseImage, t.baseLayout, t.nuGetConfig, t.packageFeed, t.packageInventory].every(optionalText) &&
        (t.allowPrerelease == null || typeof t.allowPrerelease === 'boolean') &&
        (t.packages == null || (record(t.packages) && Object.values(t.packages).every(optionalText))))) throw new Error();
  return recipe;
}

export function gitRecipeEditor(ui, initial, changed) {
  const { node, label, p, button } = ui;
  let content = initial;
  let selected = 0;
  let validate = () => true;
  const visual = button('Visual', () => showVisual(true));
  const json = button('JSON', showSource);
  const message = p('', 'hint');
  message.setAttribute('role', 'status');
  const body = node('div', {});
  const root = node('div', { class: 'stack git-designer' },
    node('div', { class: 'git-modes', role: 'group', 'aria-label': 'Edit recipe as' }, visual, json), message, body);
  const data = node('textarea', { rows: 22, wrap: 'off', spellcheck: 'false', required: true });
  const newline = initial.includes('\r\n') ? '\r\n' : '\n';
  data.oninput = () => {
    content = data.value.replaceAll('\n', newline);
    message.textContent = '';
    changed();
  };
  function mode(design) {
    visual.setAttribute('aria-pressed', String(design));
    json.setAttribute('aria-pressed', String(!design));
    message.className = 'hint';
    message.textContent = '';
  }
  function showSource() {
    if (body.contains(data)) return;
    mode(false);
    validate = () => true;
    data.value = content;
    body.replaceChildren(label('Recipe JSON', data));
  }

  function showVisual(requested) {
    if (visual.getAttribute('aria-pressed') === 'true') return;
    let recipe;
    try { recipe = readRecipe(content); }
    catch {
      showSource();
      message.textContent = 'Use JSON for this draft. Visual editing needs a version 1 recipe with targets, unique keys and supported field types.';
      if (requested) data.focus();
      return;
    }
    mode(true);
    const before = content;
    const original = JSON.stringify(recipe);
    const indent = before.match(/\n([ \t]+)"/)?.[1] ?? (before.includes('\n') ? '  ' : '');
    function write() {
      message.textContent = '';
      content = JSON.stringify(recipe) === original ? before :
        JSON.stringify(recipe, null, indent).replaceAll('\n', newline) + (before.endsWith('\n') ? newline : '');
      changed();
    }

    const targets = recipe.targets;
    validate = () => {
      const names = new Set();
      for (const [index, t] of targets.entries()) {
        let issue;
        if (!/^[a-z0-9][a-z0-9_-]{0,62}$/.test(t.name ?? '') || names.has(t.name))
          issue = 'Choose a unique lowercase target name using letters, numbers, underscores or hyphens.';
        else if (!/^linux\/[a-z0-9]+(?:\/[a-z0-9]+)?$/.test(t.platform ?? ''))
          issue = 'Enter a Linux platform such as linux/amd64.';
        else if (!t.baseImage?.trim() || !t.context?.trim())
          issue = 'Enter a base image and context folder.';
        else if (t.packageInventory != null && (!t.packageFeed?.trim() || !t.packageInventory.trim()))
          issue = 'Provide both an inventory and an offline feed folder.';
        else if (Object.keys(t.packages ?? {}).length && !(t.nuGetConfig?.trim() || t.packageFeed?.trim()))
          issue = 'Set the NuGet configuration file or offline feed for these packages.';
        else if (Object.values(t.packages ?? {}).some(pin => pin != null && (!pin.trim() || /[*[\](),]/.test(pin))))
          issue = 'Enter exact package versions or leave the version blank.';
        else if (!t.allowPrerelease && Object.values(t.packages ?? {}).some(pin => pin?.split('+')[0].includes('-')))
          issue = 'Allow prereleases to use a preview package version.';
        if (issue) {
          selected = index;
          render();
          const packages = details.querySelector('details');
          if (packages) packages.open = true;
          message.textContent = 'Target ' + (index + 1) + ' · ' + issue;
          message.className = 'form-error';
          message.scrollIntoView({ block: 'nearest' });
          return false;
        }
        names.add(t.name);
      }
      return true;
    };
    selected = Math.min(selected, targets.length - 1);
    const picker = node('select', { 'aria-label': 'Image target' });
    const details = node('div', { class: 'stack' });
    const summary = (t, index) => (t.name || 'Image ' + (index + 1)) + ' · ' + (t.platform || 'Choose platform');
    function refreshTargets() {
      picker.replaceChildren(...targets.map((t, i) => node('option', { value: i, selected: i === selected }, summary(t, i))));
    }
    picker.onchange = () => { selected = picker.selectedIndex; render(); };
    const add = button('Add target', () => {
      selected = targets.push(emptyTarget()) - 1;
      write();
      render();
      details.querySelector('input').focus();
    });
    body.replaceChildren(node('div', { class: 'git-targets' }, picker, add), details);

    function render() {
      refreshTargets();
      const t = targets[selected];
      function field(title, key, hint, placeholder) {
        const input = node('input', { value: t[key] ?? '', spellcheck: 'false', placeholder });
        input.oninput = () => {
          t[key] = input.value;
          if (key === 'name' || key === 'platform') picker.options[selected].textContent = summary(t, selected);
          write();
        };
        return label(title, input, hint);
      }
      const platform = field('Platform', 'platform', null, 'linux/amd64');
      platform.querySelector('input').setAttribute('list', 'git-platforms');
      const image = field('Base image', 'baseImage', 'Pin a digest to keep the base fixed across builds.', 'registry/namespace/image@sha256:…');
      if (!t.baseLayout) {
        const choices = node('datalist', { id: 'git-bases' });
        image.append(choices);
        image.querySelector('input').setAttribute('list', 'git-bases');
        const suggest = () => choices.replaceChildren(...(ui.state.bases ?? [])
          .filter(b => !b.archived && b.platforms?.includes(t.platform) && b.reference?.includes('@sha256:'))
          .map(b => node('option', { value: b.reference, label: b.name })));
        suggest();
        platform.querySelector('input').addEventListener('input', suggest);
      }
      const remove = button('Remove target', () => {
        if (!window.confirm('Remove ' + summary(t, selected) + ' and its settings from this draft?')) return;
        targets.splice(selected, 1);
        selected = Math.min(selected, targets.length - 1);
        write();
        render();
        picker.focus();
      }, 'text-action');
      details.replaceChildren(...[
        node('div', { class: 'fields' }, field('Target name', 'name', null, 'backend'), platform),
        node('datalist', { id: 'git-platforms' }, ['linux/amd64', 'linux/arm64'].map(value => node('option', { value }))),
        image,
        field('Context folder', 'context', 'Path relative to this recipe in Git.'),
        t.baseLayout != null ? field('Local OCI layout', 'baseLayout') : null,
        packages(t, field), targets.length > 1 ? node('div', {}, remove) : null,
        p('Use JSON for source, assembly and advanced settings. Review the diff before committing.', 'hint')].filter(Boolean));
    }

    function packages(t, field) {
      const area = node('details', { class: 'git-packages' });
      if (t.packageSources != null) {
        area.append(node('summary', {}, 'Curated packages'), p('Edit the curated archive sources in JSON. Direct NuGet packages cannot be combined with them.', 'hint'));
        return area;
      }
      if (t.packageInventory != null) {
        area.append(node('summary', {}, 'Baked package inventory'), node('div', { class: 'stack' },
          field('Inventory file', 'packageInventory'), field('Offline feed folder', 'packageFeed')));
        return area;
      }
      const title = node('summary', {});
      const rows = node('div', { class: 'stack' });
      const id = node('input', { placeholder: 'Package ID', 'aria-label': 'Package ID', spellcheck: 'false' });
      const prerelease = node('input', { type: 'checkbox', checked: !!t.allowPrerelease });
      prerelease.onchange = () => { t.allowPrerelease = prerelease.checked; write(); };
      const source = t.packageFeed != null ? 'packageFeed' : 'nuGetConfig';
      const sourceField = field(source === 'packageFeed' ? 'Offline feed folder' : 'NuGet configuration file', source,
        'Use a repository path. Keep feed credentials in CI.');
      const add = button('Add package', () => {
        const key = id.value.trim();
        const duplicate = Object.keys(t.packages ?? {}).some(k => k.toLowerCase() === key.toLowerCase());
        id.setCustomValidity(duplicate ? 'This package is already included.' :
          /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}$/.test(key) ? '' : 'Enter a package ID.');
        if (!id.reportValidity()) return;
        t.packages = { ...t.packages, [key]: null };
        id.value = '';
        write();
        updateRows();
        rows.lastElementChild.querySelector('input').focus();
      });
      id.oninput = () => id.setCustomValidity('');
      id.onkeydown = event => {
        if (event.key === 'Enter' && !event.isComposing) { event.preventDefault(); add.click(); }
      };
      area.append(title, node('div', { class: 'stack' }, sourceField,
        p('Enter exact versions or leave blank for the latest eligible version.', 'hint'),
        node('label', { class: 'check' }, prerelease, ' Include prereleases'),
        rows, node('div', { class: 'git-targets' }, id, add)));
      function updateRows() {
        const entries = Object.entries(t.packages ?? {});
        title.textContent = 'NuGet packages · ' + entries.length;
        rows.replaceChildren(...entries.map(([key, pin]) => {
          const version = node('input', { value: pin ?? '', placeholder: 'Latest', spellcheck: 'false' });
          version.oninput = () => { t.packages[key] = version.value || null; write(); };
          const remove = button('Remove', () => { delete t.packages[key]; write(); updateRows(); id.focus(); }, 'text-action');
          remove.setAttribute('aria-label', 'Remove ' + key);
          return node('div', { class: 'git-targets' }, label(key, version), remove);
        }));
      }
      updateRows();
      return area;
    }
    render();
  }

  showVisual(false);
  return { root, validate: () => validate(), get content() { return content; } };
}
