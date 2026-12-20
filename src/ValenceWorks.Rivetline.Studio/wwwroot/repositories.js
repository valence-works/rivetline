import { recipeChanges, changeList } from './comparison.js';

export async function repositoriesPage(ui, id, current) {
  const { node, p, button, panel, definitions, view, api, heading, link, label, navigate, task, notice, state } = ui;
  const endpoint = '/git-repositories';
  if (!state.settings.gitRecipes) {
    view.replaceChildren(heading('Git repositories', 'Enable Git sync to work with recipes on a remote branch.'),
      panel('Enable on your Studio worker', node('code', {}, 'RIVETLINE_GIT_SYNC=true docker compose up -d')));
    return;
  }
  view.replaceChildren(heading('Git repositories', 'Reading linked repositories…'));
  const repositories = await api(endpoint);
  if (!current()) return;

  if (!id) {
    view.replaceChildren(heading('Git repositories', 'Open recipe files from a remote branch and commit changes back to it.',
      [button('Link repository', connect, 'primary')]),
      repositories.length ? panel('Linked branches', ...repositories.map(repository =>
        node('div', { class: 'list-row stack action-foot' },
          link(repository.remote, '#/repositories/' + repository.id),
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
  const header = heading(name, info, [button('Reload branch', () => navigate(route)), button('Unlink', unlink)]);
  const error = node('p', { class: 'form-error', role: 'alert' });
  view.replaceChildren(header, panel('Recipes', p('Reading the remote branch…'), error));
  const folder = await api(base + '/recipes');
  if (!current()) return;
  let revision = folder.revision;
  let pageTurn = 0;
  const edit = node('section', { class: 'stack', 'aria-label': 'Recipe editor' });
  const list = node('div', { class: 'stack' });
  const filter = node('input', { type: 'search', placeholder: 'Filter recipe files' });
  const recipes = [...folder.recipes];

  function showList() {
    const results = recipes.filter(path => path.toLowerCase().includes(filter.value.trim().toLowerCase()));
    list.replaceChildren(...(results.length
      ? results.map(path => button(path, () => open(path), 'text-action git-file'))
      : [p('No matching recipe files.', 'hint')]));
  }
  filter.oninput = showList;
  showList();
  view.replaceChildren(header, node('div', { class: 'detail-grid git-workspace' }, node('div', {},
    panel('Recipes', label('Filter recipes', filter), list, button('New recipe file', () => open(null), 'primary'), error)),
  edit));
  edit.append(panel('Open a recipe', p('Select a file to edit the same JSON your CI pipeline reads.')));

  async function open(path, template = '') {
    const turn = ++pageTurn;
    error.textContent = '';
    try {
      const file = path ? await readFile(path) : { revision, path: (repository.folder ? repository.folder + '/' : '') + 'distribution.recipe.json', content: template };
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
    const filename = node('input', { required: true, value: file.path, maxlength: 240 });
    const data = node('textarea', { rows: 22, wrap: 'off', spellcheck: 'false', required: true });
    data.value = file.content;
    const commit = button('Review and commit', review, 'primary');
    const changed = node('p', { class: 'hint', 'aria-live': 'polite' });
    const error = node('p', { class: 'form-error', role: 'alert' });
    const comparison = node('div', { class: 'stack' });
    const compare = button('Compare with latest', async () => {
      error.textContent = '';
      compare.disabled = true;
      try {
        const latest = await readFile(file.path);
        comparison.replaceChildren(
          p('Remote revision ' + latest.revision.slice(0, 12), 'hint'),
          node('pre', {}, latest.content),
          button('Use latest as editing base', () => {
            file = latest;
            revision = latest.revision;
            comparison.replaceChildren();
            update();
          }));
      } catch (failure) {
        error.textContent = failure.message;
      } finally {
        compare.disabled = false;
      }
    });
    function update() {
      const dirty = file.content !== data.value || create;
      commit.disabled = !dirty || !data.value.trim();
      changed.textContent = 'Based on ' + file.revision.slice(0, 12) + (dirty ? ' · Uncommitted draft' : '');
    }
    data.oninput = update;
    update();
    edit.replaceChildren(panel(create ? 'New recipe file' : file.path,
      create ? label('Recipe path', filename) : null,
      label('Recipe JSON', data), changed, error,
      node('div', { class: 'actions action-foot' }, commit, create ? null : compare,
        create ? null : button('Use as template', () => open(null, data.value))), comparison));

    function review() {
      error.textContent = '';
      let draft;
      try { draft = JSON.parse(data.value); }
      catch { error.textContent = 'Enter valid recipe JSON before committing.'; return; }
      if (create && !filename.reportValidity()) return;
      const path = filename.value.trim();
      const content = data.value;
      const message = node('input', { value: (create ? 'Add ' : 'Update ') + path.split('/').at(-1),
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
        definitions([['Branch', repository.branch], ['Recipe', path], ['Based on', file.revision.slice(0, 12)]]),
        p('This creates a commit on the selected branch. Refresh its lock before a strict replay if the recipe changed.', 'hint'),
        changes ?? null, preview, label('Commit message', message)
      ], 'Commit and push', async () => {
        const saved = await api(base + '/recipe', { ...file, path, content, message: message.value.trim(), create });
        revision = saved.revision;
        if (create) recipes.push(saved.path);
        showList();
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
        await navigate('#/repositories', 'Repository unlinked.');
      });
  }

  function connect() {
    const remote = node('input', { type: 'url', required: true, maxlength: 512, placeholder: 'https://github.com/team/distributions.git' });
    const branch = node('input', { required: true, value: 'main', maxlength: 240 });
    const folder = node('input', { value: 'recipes', maxlength: 240 });
    const username = node('input', { autocomplete: 'off', maxlength: 200 });
    const token = node('input', { type: 'password', autocomplete: 'new-password', maxlength: 2048 });
    task('Link recipe repository', [label('HTTPS clone URL', remote),
      node('div', { class: 'fields' }, label('Branch', branch), label('Recipe folder', folder, 'Leave blank to search from the repository root.')),
      node('details', {}, node('summary', {}, 'Access token'),
        label('Git username', username), label('Access token', token, 'Use repository read access to browse and write access to commit.'))
    ], 'Link and browse', async () => {
      const linked = await api(endpoint, { remote: remote.value.trim(), branch: branch.value.trim(),
        folder: folder.value.trim(), username: username.value.trim(), token: token.value });
      await navigate('#/repositories/' + linked.id);
    });
  }
}
