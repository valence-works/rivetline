import { gitRecipeEditor, newGitRecipe } from './git-recipe-editor.js';
import { protectChanges } from './unsaved.js';
import { recipeChanges, changeList } from './comparison.js';

export async function repositoriesPage(ui, id, current, buildId) {
  const { node, p, button, panel, definitions, view, api, heading, link, label, navigate, task, notice, state } = ui;
  const endpoint = '/git-repositories';
  if (!state.settings.gitRecipes) {
    view.replaceChildren(heading('Git repositories', 'Enable Git sync to work with recipes on a remote branch.'),
      panel('Enable on your Studio worker', node('code', {}, 'RIVETLINE_GIT_SYNC=true docker compose up -d')));
    return;
  }
  view.replaceChildren(heading('Git repositories', 'Reading linked repositories…'));
  if (buildId && !/^[a-zA-Z0-9-]+$/.test(buildId)) throw new Error('Choose a valid build.');
  const suffix = buildId ? '?build=' + encodeURIComponent(buildId) : '';
  const [repositories, snapshot] = await Promise.all([
    api(endpoint), buildId ? api(endpoint + '/builds/' + encodeURIComponent(buildId)) : null
  ]);
  if (!current()) return;

  if (!id) {
    view.replaceChildren(heading(snapshot ? 'Save recipe to Git' : 'Git repositories',
      snapshot ? 'Choose a destination for the verified ' + snapshot.name + ' recipe. You can review it before committing.'
        : 'Open recipe files from a remote branch and commit changes back to it.',
      [button('Link repository', connect, 'primary')]),
      repositories.length ? panel('Linked branches', ...repositories.map(repository =>
        node('div', { class: 'list-row stack action-foot' },
          link(repository.remote, '#/repositories/' + repository.id + suffix),
          p(repository.branch + ' · ' + (repository.folder || 'Repository root'), 'hint'))))
        : panel('Link your first repository', p('Choose the branch and folder where your team keeps Rivetline recipes.')));
    return;
  }

  const repository = repositories.find(record => record.id === id);
  if (!repository) throw new Error('This Git repository is no longer linked.');
  const route = '#/repositories/' + id;
  const base = endpoint + '/' + id;
  const info = repository.branch + ' · ' + (repository.folder || 'Repository root');
  const name = decodeURIComponent(new URL(repository.remote).pathname.split('/').at(-1)).replace(/\.git$/, '');
  let hasDraft = () => false;
  const warning = 'Discard your uncommitted recipe changes?';
  const discard = () => !hasDraft() || window.confirm(warning);
  const header = snapshot ? heading('Save recipe to Git', repository.remote + ' · ' + info,
    [link('Change repository', '#/repositories' + suffix, 'button'), link('Back to build', '#/builds/' + buildId, 'button')])
    : heading(name, info, [button('Reload branch', () => discard() && navigate(route)), button('Unlink', () => discard() && unlink())]);
  const error = node('p', { class: 'form-error', role: 'alert' });
  view.replaceChildren(header, panel('Recipes', p('Reading the remote branch…'), error));
  let folder;
  try { folder = await api(base + '/recipes'); }
  catch (failure) {
    if (current()) {
      error.textContent = failure.message;
      view.replaceChildren(header, panel('Branch unavailable', error,
        p('Check access and reload. To replace an expired token, unlink the repository and connect it again.', 'hint'),
        snapshot ? link('Manage connection', route, 'button') : null));
    }
    return;
  }
  if (!current()) return;
  const release = protectChanges(() => hasDraft(), warning);
  let revision = folder.revision;
  let pageTurn = 0;
  let selectedPath;
  const edit = node('section', { class: 'stack', 'aria-label': 'Recipe editor' });
  const list = node('div', { class: 'stack git-files' });
  const filter = node('input', { type: 'search', placeholder: 'Filter recipe files' });
  const recipes = [...folder.recipes];

  if (snapshot) {
    const slug = snapshot.name.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'distribution';
    const prefix = repository.folder ? repository.folder + '/' : '';
    let path = prefix + 'distribution/recipe.json';
    for (let count = 1; recipes.includes(path); count++)
      path = prefix + slug + (count === 1 ? '' : '-' + count) + '/recipe.json';
    view.replaceChildren(header, edit);
    editor({ path, revision, content: snapshot.content }, true);
    return;
  }

  function showList() {
    const results = recipes.filter(path => path.toLowerCase().includes(filter.value.trim().toLowerCase()));
    list.replaceChildren(...(results.length
      ? results.map(path => {
        const item = button(path, () => open(path), 'text-action git-file');
        if (path === selectedPath) item.setAttribute('aria-current', 'true');
        return item;
      })
      : [p('No matching recipe files.', 'hint')]));
  }
  filter.oninput = showList;
  showList();
  view.replaceChildren(header, node('div', { class: 'detail-grid git-workspace' }, node('div', {},
    panel('Recipes', label('Filter recipes', filter), list, button('New recipe file', () => open(null), 'primary'), error)),
  edit));
  edit.append(panel('Open a recipe', p('Choose a recipe to edit its image targets visually or work directly in JSON.')));

  async function open(path, template) {
    if (template === undefined && !discard()) return;
    const turn = ++pageTurn;
    error.textContent = '';
    try {
      const file = path ? await readFile(path) : { revision, path: (repository.folder ? repository.folder + '/' : '') + 'distribution.recipe.json', content: template ?? newGitRecipe() };
      if (!current() || turn !== pageTurn) return;
      revision = file.revision;
      editor(file, !path);
    } catch (failure) {
      if (current() && turn === pageTurn) error.textContent = failure.message;
    }
  }

  function readFile(path) {
    return api(base + '/recipe?path=' + encodeURIComponent(path));
  }

  function editor(file, create) {
    selectedPath = create ? null : file.path;
    if (!snapshot) showList();
    const filename = node('input', { required: true, value: file.path, maxlength: 240 });
    const draftEditor = snapshot ? null : gitRecipeEditor(ui, file.content, update);
    const contents = () => snapshot ? snapshot.content : draftEditor.content;
    hasDraft = () => create ? (!snapshot && contents() !== newGitRecipe()) || filename.value !== file.path : file.content !== contents();
    const commit = button('Review and commit', review, 'primary');
    const changed = node('p', { class: 'hint', 'aria-live': 'polite' });
    const error = node('p', { class: 'form-error', role: 'alert' });
    const comparison = node('div', { class: 'stack' });
    let stale = false;
    let lastMessage;
    const compare = button(create ? 'Check latest branch' : 'Compare with latest', async () => {
      error.textContent = '';
      compare.disabled = true;
      try {
        const latest = create ? await api(base + '/recipes') : await readFile(file.path);
        if (!current() || !edit.contains(compare)) return;
        if (create) {
          recipes.splice(0, recipes.length, ...latest.recipes);
          if (!snapshot) showList();
        }
        stale = latest.revision !== file.revision;
        update();
        const apply = button('Use latest as editing base', () => {
          file = create ? { ...file, revision: latest.revision } : latest;
          revision = latest.revision;
          stale = false;
          comparison.replaceChildren();
          update();
        });
        comparison.replaceChildren(p('Remote revision ' + latest.revision.slice(0, 12), 'hint'));
        if (!create) {
          comparison.append(p('Merge any remote edits into your draft above. Using this revision keeps your draft unchanged.', 'hint'));
          try {
            const changes = recipeChanges(JSON.parse(file.content), JSON.parse(latest.content));
            comparison.append(changeList(ui, changes, 'No remote JSON values changed.'));
          } catch { /* Non-JSON files can still be inspected in full. */ }
          comparison.append(node('details', {}, node('summary', {}, 'Latest recipe contents'), node('pre', {}, latest.content)));
        } else {
          comparison.append(p('Keep your draft and check the new file path against this revision.', 'hint'));
        }
        comparison.append(apply);
      } catch (failure) {
        error.textContent = !create && failure.status === 404
          ? 'The file is missing from this branch. Use as template to keep your draft in a new file.'
          : failure.message;
      } finally {
        compare.disabled = false;
      }
    });
    function update() {
      const dirty = file.content !== contents() || create;
      const taken = create && recipes.includes(filename.value.trim());
      filename.setCustomValidity(taken ? 'This path already exists. Choose a new recipe path.' : '');
      commit.disabled = stale || taken || !dirty || !contents().trim();
      error.textContent = stale ? 'The branch changed. Your draft is intact. Review the latest revision below.'
        : taken ? filename.validationMessage : '';
      changed.textContent = 'Based on ' + file.revision.slice(0, 12) + (dirty ? ' · Uncommitted draft' : '');
    }
    filename.oninput = update;
    update();
    const reminder = 'Only the recipe will be committed. Supply the lock and companion files from the CI bundle separately.';
    const inputs = snapshot ? [...new Set(JSON.parse(snapshot.content).targets.flatMap(target =>
      [target.context, target.packageFeed, target.packageInventory, target.baseLayout, target.nuGetConfig]).filter(Boolean))] : [];
    edit.replaceChildren(panel(snapshot ? snapshot.name : create ? 'New recipe file' : file.path,
      snapshot ? node('div', { class: 'stack' }, p(reminder), definitions([
        ['Build', link(buildId.slice(0, 8), '#/builds/' + buildId)],
        ['Recipe SHA-256', node('code', {}, snapshot.recipeSha256)],
        ['Inputs relative to recipe', node('code', {}, inputs.join(', '))]
      ]), link('Download CI bundle', ui.apiRoot + '/builds/' + buildId + '/downloads/bundle'),
      node('details', {}, node('summary', {}, 'Verified recipe JSON'), node('pre', {}, snapshot.content))) : null,
      create ? label('Recipe path', filename, snapshot
        ? 'The sample CI pipeline uses recipes/distribution/recipe.json. Adjust its paths if you choose a different location.' : null) : null,
      draftEditor?.root, changed, error,
      node('div', { class: 'actions action-foot' }, commit, compare,
        create ? null : button('Use as template', () => open(null, contents()))), comparison));

    function review() {
      error.textContent = '';
      if (draftEditor && !draftEditor.validate()) return;
      const content = contents();
      let draft;
      try { draft = JSON.parse(content); }
      catch { error.textContent = 'Enter valid recipe JSON before committing.'; return; }
      if (create && !filename.reportValidity()) return;
      const path = filename.value.trim();
      const message = node('input', { value: lastMessage ?? ((create ? 'Add ' : 'Update ') + path.split('/').at(-1)),
        maxlength: 200, required: true });
      const preview = node('details', {}, node('summary', {}, 'Recipe contents'), node('pre', {}, content));
      let changes;
      if (!create) {
        let original;
        try { original = JSON.parse(file.content); }
        catch { changes = p('Cannot compare the original recipe. Check the full contents before committing.', 'hint'); }
        if (!changes) {
          const fields = recipeChanges(original, draft);
          changes = node('section', {}, node('h3', {}, 'Changed fields · ' + fields.length),
            changeList(ui, fields, 'No JSON values changed. Formatting or key order can still change the recipe hash.'));
        }
      }
      task('Commit recipe to Git', [
        definitions([['Repository', repository.remote], ['Branch', repository.branch], ['Recipe', path], ['Based on', file.revision.slice(0, 12)]]),
        p(snapshot ? reminder : 'This creates a commit on the selected branch. Refresh its lock before a strict replay if the recipe changed.', 'hint'),
        changes ?? null, preview, label('Commit message', message)
      ], 'Commit and push', async () => {
        let saved;
        lastMessage = message.value.trim();
        try {
          saved = await api(base + '/recipe', { revision: file.revision, path, content, message: lastMessage,
            create, sourceBuildId: snapshot ? buildId : undefined });
        } catch (failure) {
          if (failure.status !== 409) throw failure;
          stale = true;
          comparison.replaceChildren();
          update();
          compare.click();
          return;
        }
        if (snapshot) {
          release();
          if (current()) await navigate(route, 'Committed ' + saved.path + ' at ' + saved.revision.slice(0, 12) + '.');
          return;
        }
        revision = saved.revision;
        if (create) recipes.push(saved.path);
        if (current()) {
          editor(saved, false);
          notice('Committed ' + saved.revision.slice(0, 12) + ' to ' + repository.branch + '.');
        }
      });
    }
  }

  function unlink() {
    task('Unlink repository', [p('Remove the Studio connection to ' + repository.branch + '? The remote branch and files remain in Git.')],
      'Unlink', async () => {
        await api(base + '/unlink', {});
        release();
        await navigate('#/repositories', 'Repository unlinked.');
      });
  }

  function connect() {
    const remote = node('input', { type: 'url', required: true, maxlength: 512, placeholder: 'https://github.com/team/distributions.git' });
    const branch = node('input', { required: true, value: 'main', maxlength: 240 });
    const folder = node('input', { value: 'recipes', maxlength: 240 });
    const username = node('input', { autocomplete: 'off', maxlength: 200 });
    const token = node('input', { type: 'password', autocomplete: 'new-password', maxlength: 2048 });
    task('Link recipe repository', [
      state.settings.cloudConnections ? p('Use GitHub or Azure Repos. Only workspace owners can use this connection. Private access tokens are stored in Azure Key Vault for this workspace.', 'hint') : null,
      label('HTTPS clone URL', remote, 'Keep usernames and tokens out of the URL.'),
      node('div', { class: 'fields connection-fields' }, label('Branch', branch), label('Recipe folder', folder, 'Leave blank to search from the repository root.')),
      node('details', {}, node('summary', {}, 'Access token'),
        label('Git username', username), label('Access token', token, 'Use repository read access to browse and write access to commit.'))
    ], 'Link and browse', async () => {
      const linked = await api(endpoint, { remote: remote.value.trim(), branch: branch.value.trim(),
        folder: folder.value.trim(), username: username.value.trim(), token: token.value });
      token.value = '';
      await navigate('#/repositories/' + linked.id + suffix);
    });
  }
}
