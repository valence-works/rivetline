// Read only application metadata locally. Stream the reviewed inputs when the user asks for an export.
export async function folderSource(files) {
  const relative = file => file.webkitRelativePath.split('/').slice(1).join('/');
  const root = files.some(file => relative(file) === 'application.json');
  const index = new Map(files.map(file => [(root ? 'profile/' : '') + relative(file), file]));
  async function read(path) {
    const file = index.get(path);
    if (!file || file.size > 4 * 1024 * 1024) throw new Error('Choose a prepared application folder with ' + path + '.');
    return file.text();
  }
  const profile = JSON.parse(await read('profile/application.json'));
  if (!profile?.preset || !profile.targets || !profile.baseline || !profile.reference || !profile.capability)
    throw new Error('Choose a complete application profile with hosts, a baseline and a capability.');
  const declarations = ['catalog', 'inventory', 'mappings', 'preset', 'recipe', profile.baseline, profile.reference];
  const selected = new Map();
  async function variant(prefix) {
    const recipe = JSON.parse(await read(prefix + 'recipe.json'));
    if (!Array.isArray(recipe?.targets) || !recipe.targets.length || recipe.targets.some(target =>
      !target || !Object.hasOwn(profile.targets, target.name) || target.context !== target.name ||
      !target.packageFeed?.startsWith('archives/' + target.name + '/') ||
      (target.baseLayout && target.baseLayout !== 'bases/' + target.name)))
      throw new Error('Check that the host inputs match this application profile.');
    const trees = recipe.targets.flatMap(t => [t.context, t.packageFeed, t.baseLayout].filter(Boolean).map(p => p + '/'));
    const required = [...declarations.map(key => key + '.json'), prefix === 'profile/' ? 'application.json' : 'name'];
    for (const path of required)
      if (!index.has(prefix + path)) throw new Error('The folder is missing ' + prefix + path + '.');
    for (const [path, file] of index) {
      if (!path.startsWith(prefix)) continue;
      const name = path.slice(prefix.length);
      if (name.split('/').some(s => s.startsWith('.') || s.toLowerCase() === 'cli')) continue;
      if (required.includes(name) || trees.some(tree => name.startsWith(tree))) selected.set(path, file);
    }
    return recipe.targets[0].platform;
  }
  profile.platform = await variant('profile/');
  const pairs = [];
  async function addPair(files) {
    const id = files[0].webkitRelativePath.split('/')[0];
    if (!/^[a-z0-9]+(-[a-z0-9]+)*$/.test(id) || id.length > 64)
      throw new Error('Use a folder named for the host pair, with lowercase letters, digits and hyphens.');
    if (pairs.some(item => item.id === id)) throw new Error('This host pair is already listed.');
    const prefix = 'pairs/' + id + '/';
    for (const file of files) index.set(prefix + relative(file), file);
    try {
      const pair = { id, name: (await read(prefix + 'name')).trim(), platform: await variant(prefix) };
      pairs.push(pair);
      return pair;
    } catch (failure) {
      for (const key of index.keys()) if (key.startsWith(prefix)) index.delete(key);
      throw failure;
    }
  }
  for (const path of index.keys()) {
    const match = /^pairs\/([a-z0-9._-]+)\/recipe\.json$/.exec(path);
    if (!match) continue;
    const prefix = 'pairs/' + match[1] + '/';
    pairs.push({ id: match[1], name: (await read(prefix + 'name')).trim(), platform: await variant(prefix) });
  }
  return {
    id: profile.preset.replace(/[^a-z0-9]+/g, '-'), name: profile.name, profile, pairs, selected, addPair,
    presets: [], recipes: [], templates: [], capabilities: [], contributions: [], mappings: []
  };
}

export function prepareRequest(draft, source) {
  if (!source.selected) return draft;
  const form = new FormData();
  form.append('draft', JSON.stringify(draft));
  let bytes = 0;
  for (const [path, file] of source.selected) {
    if (path.startsWith('pairs/') && !draft.pairs.includes(path.split('/')[1])) continue;
    bytes += file.size;
    if (bytes > 2 * 1024 ** 3) throw new Error('Choose fewer hosts. The selected files exceed 2 GiB.');
    form.append(encodeURIComponent(path), file, file.name);
  }
  return form;
}
