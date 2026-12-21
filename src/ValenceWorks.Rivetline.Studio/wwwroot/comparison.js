// Display immutable receipt fields. Looking at the current recipe would lose edits made since a build.
function byKey(items, key) {
  return new Map(items.map(item => [key(item), item]));
}

function keysOf(before, after) {
  return [...new Set([...before.keys(), ...after.keys()])].sort();
}

// Compare the saved intent before the resulting hashes. Do not display arbitrary shell configuration or feed URLs.
function settingChanges(prior, current) {
  const a = prior.edition, b = current.edition;
  const changes = [];
  function check(name, from, to) {
    if (from !== to) changes.push({ name, from, to });
  }
  const enabled = value => value ? 'Enabled' : 'Disabled';
  const shell = edition => edition.shellsJson ? 'Custom settings' : 'Hello preset';
  const pins = items => (items ?? []).map(item => item.id + ' ' + item.version).sort().join(', ') || 'None';
  check('Recipe name', a.name, b.name);
  if (!a.composition && !b.composition) {
    const named = a.imageName || b.imageName;
    const images = ({ edition, receipt }) => byKey([edition, ...(edition.additionalImages ?? [])],
      image => image === edition ? edition.imageName ?? (named ? receipt.targets[0]?.name : '') : image.name);
    const before = images(prior), after = images(current);
    for (const name of keysOf(before, after)) {
      const a = before.get(name), b = after.get(name);
      // The receipt comparison already reports added and removed targets.
      if (!a || !b) continue;
      const imageChange = (label, from, to) => check(name ? name + ' · ' + label : label, from, to);
      imageChange('Shell configuration', shell(a), shell(b));
      if (a.shellsJson && b.shellsJson && a.shellsJson !== b.shellsJson)
        imageChange('Custom shell settings', 'Previous configuration', 'Configuration changed');
      if (!a.shellsJson && !b.shellsJson && typeof a.helloEnabled === 'boolean' && typeof b.helloEnabled === 'boolean')
        imageChange('Hello endpoint', enabled(a.helloEnabled), enabled(b.helloEnabled));
      imageChange('Resolve dependencies', enabled(a.dependencyReviewId), enabled(b.dependencyReviewId));
      imageChange('Startup packages', pins(a.startup?.packages), pins(b.startup?.packages));
      const feeds = edition => edition.startup?.feeds.map(feed => feed.name).join(', ') || 'None';
      imageChange('Startup feeds', feeds(a), feeds(b));
    }
  } else {
    const preset = c => c?.localPreset ?? c?.preset ?? 'Manual';
    check('Preset', preset(a.composition), preset(b.composition));
    check('Host pair', a.composition?.hostPair, b.composition?.hostPair);
    check('Capabilities', pins(a.composition?.capabilities), pins(b.composition?.capabilities));
    check('Reference capability', enabled(a.composition?.includeReference), enabled(b.composition?.includeReference));
    const flags = c => new Map(Object.entries(c?.features ?? {}));
    const left = flags(a.composition), right = flags(b.composition);
    for (const id of keysOf(left, right))
      check('Feature · ' + id, left.has(id) ? enabled(left.get(id)) : undefined, right.has(id) ? enabled(right.get(id)) : undefined);
  }
  return changes;
}

export function receiptChanges(before, after) {
  const changes = [];
  function check(name, from, to) {
    if (from !== to) changes.push({ name, from, to });
  }
  for (const [name, field] of [['Recipe SHA-256', 'recipeSha256'], ['Lock SHA-256', 'lockSha256'], ['Rivetline', 'builderVersion']])
    check(name, before[field], after[field]);
  check('Source repository', before.source?.repository, after.source?.repository);
  check('Source revision', before.source?.revision, after.source?.revision);
  for (const [name, field] of [['.NET SDK', 'dotNetSdkVersion'], ['Buildx', 'buildxVersion'], ['Builder', 'builder']])
    check(name, before.toolchain?.[field], after.toolchain?.[field]);
  check('BuildKit', before.toolchain?.buildKitVersions?.join(', '), after.toolchain?.buildKitVersions?.join(', '));

  const targets = receipt => byKey(receipt.targets, t => t.name);
  const oldTargets = targets(before), newTargets = targets(after);
  for (const name of keysOf(oldTargets, newTargets)) {
    const a = oldTargets.get(name), b = newTargets.get(name);
    if (!a || !b) {
      check(name + ' · Target', a?.platform, b?.platform);
      continue;
    }
    for (const [label, field] of [['Platform', 'platform'], ['Base image', 'baseImage'], ['Base manifest', 'basePlatformDigest'],
      ['Image manifest', 'imageManifestDigest'], ['Image configuration', 'configDigest'], ['Archive SHA-256', 'archiveSha256']])
      check(name + ' · ' + label, a[field], b[field]);
    const packages = target => byKey(target.packages, item => item.id.toLowerCase());
    const oldPins = packages(a), newPins = packages(b);
    for (const id of keysOf(oldPins, newPins)) {
      const left = oldPins.get(id), right = newPins.get(id);
      const label = name + ' · ' + (right ?? left).id;
      check(label, left?.version, right?.version);
      if (left && right && left.version === right.version)
        check(label + ' ' + left.version + ' · SHA-512', left.sha512, right.sha512);
    }
  }
  return changes;
}

// A field-by-field preview ignores formatting and object key ordering. Arrays retain their order.
export function recipeChanges(before, after) {
  const changes = [];
  function visit(path, left, right, depth) {
    if (left === right) return;
    if (depth < 32 && left && right && typeof left === 'object' && typeof right === 'object' &&
        Array.isArray(left) === Array.isArray(right)) {
      for (const key of new Set([...Object.keys(left), ...Object.keys(right)])) {
        const name = Array.isArray(left) ? path + '[' + key + ']' : [path, key].filter(Boolean).join(' › ');
        visit(name, Object.hasOwn(left, key) ? left[key] : undefined, Object.hasOwn(right, key) ? right[key] : undefined, depth + 1);
      }
    } else {
      changes.push({ name: path || 'Recipe', from: JSON.stringify(left), to: JSON.stringify(right) });
    }
  }
  visit('', before, after, 0);
  return changes;
}

export function changeList({ node, p }, changes, empty) {
  if (!changes.length) return p(empty, 'hint');
  const list = node('ul', { class: 'change-list' });
  const value = (label, text) => node('div', {}, node('span', { class: 'hint' }, label), node('code', {}, text));
  let shown = 0;
  const more = node('button', { type: 'button', class: 'text-action', onclick: append }, 'Show more changes');
  function append() {
    for (const { name, from, to } of changes.slice(shown, shown + 20)) {
      list.append(node('li', {}, node('strong', {}, name),
        from === undefined ? null : value(to === undefined ? 'Removed' : 'Before', from),
        to === undefined ? null : value(from === undefined ? 'Added' : 'After', to)));
      shown++;
    }
    more.hidden = shown === changes.length;
  }
  append();
  return node('div', {}, list, more);
}

export function compareBuilds(ui, build, compareWith) {
  const { node, api, p, button } = ui;
  if (build.archived || build.status !== 'Verified' || !build.receipt) return null;
  const content = node('div', { class: 'stack', 'aria-live': 'polite' });
  const details = node('details', { class: 'build-comparison' }, node('summary', {}, 'Compare builds'), content);
  async function load() {
    content.replaceChildren(p('Reading earlier receipts…', 'hint'));
    try {
      const history = await api('/editions/' + build.edition.id + '/builds');
      if (!details.isConnected) return;
      const previous = history.filter(b => b.edition.id === build.edition.id && b.id !== build.id && !b.archived &&
        b.status === 'Verified' && b.receipt && Date.parse(b.createdAt) <= Date.parse(build.createdAt))
        .sort((a, b) => Date.parse(b.createdAt) - Date.parse(a.createdAt));
      if (!previous.length) {
        content.replaceChildren(p('No earlier verified builds of this recipe are available.', 'hint'));
        return;
      }
      if (compareWith && !previous.some(other => other.id === compareWith)) {
        content.replaceChildren(p('The selected build is unavailable. It may have moved to Trash.', 'hint'),
          ui.link('Choose another build', '#/builds'));
        return;
      }
      showComparison(ui, build, previous, content, compareWith);
    } catch (error) {
      content.replaceChildren(p(error.message, 'form-error'), button('Retry comparison', load));
    }
  }
  details.ontoggle = () => { if (details.open && !content.childElementCount) load(); };
  if (compareWith) details.open = true;
  return details;
}

function showComparison(ui, build, previous, content, compareWith) {
  const { node, link, p, label, formatTime } = ui;
  const pick = node('select', {}, previous.map(b => new Option(formatTime(b.createdAt) + ' · ' + b.id.slice(0, 8), b.id)));
  const result = node('div', { class: 'comparison', 'aria-live': 'polite' });
  function compare() {
    const prior = previous[pick.selectedIndex];
    const changes = [...settingChanges(prior, build), ...receiptChanges(prior.receipt, build.receipt)];
    const left = prior.receipt, right = build.receipt;
    const comparable = left.lockSha256 && right.lockSha256;
    const sameLock = comparable && left.lockSha256 === right.lockSha256;
    const previousTargets = byKey(left.targets, target => target.name);
    const sameImages = previousTargets.size === right.targets.length && right.targets.every(target =>
      target.imageManifestDigest && previousTargets.get(target.name)?.imageManifestDigest === target.imageManifestDigest);
    const differentArchive = sameImages && right.targets.some(target =>
      previousTargets.get(target.name).archiveSha256 !== target.archiveSha256);
    result.replaceChildren(...[node('div', { class: 'actions' },
      p(!comparable ? 'Lock comparison unavailable' : sameLock ? 'Same lock' : 'Different locks',
        sameLock ? 'status verified' : 'status'),
      p(changes.length + (changes.length === 1 ? ' change' : ' changes'), 'hint'),
      link('Open earlier build', '#/builds/' + prior.id)),
      differentArchive ? p('The image manifests match, but the OCI archive checksums differ.', 'hint') : null,
      changeList(ui, changes, 'The compared receipt fields match.'),
      sameLock && !sameImages ? p('The same lock can produce different images. Promote a verified image by digest.', 'hint') : null].filter(Boolean));
  }
  if (compareWith) pick.value = compareWith;
  pick.onchange = compare;
  compare();
  content.replaceChildren(label('Compare this build with', pick), result);
}
