// Browser contract against Studio assets. Git updates are in-memory fixtures.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  const repository = { id: 'demo', branch: 'main', folder: 'recipes', remote: 'https://example.org/team/demo.git' };
  const path = 'recipes/hello/recipe.json';
  const file = 'recipes/another.recipe.json';
  const target = { name: 'hello', platform: 'linux/amd64', context: 'context', packageInventory: 'inventory.json', packageFeed: 'feed' };
  const content = JSON.stringify({ targets: [target] }, null, 2).replaceAll('\n', '\r\n') + '\r\n';
  const snapshot = { name: 'Hello', content, recipeSha256: 'sha256:' + 'a'.repeat(64) };
  const build = { id: 'build', edition: { name: 'Hello', id: 'hello' }, status: 'Verified', createdAt: '2026-01-03T00:00:00Z',
    receipt: { targets: [{ ...target, packages: [] }], recipeSha256: snapshot.recipeSha256 } };
  const folder = { revision: 'original', recipes: ['recipes/distribution/recipe.json', path] };
  const remote = { path: file, content, revision: 'second' };
  const failures = [], posts = [];
  page.on('pageerror', e => failures.push(e.message));
  page.setDefaultTimeout(15000);
  await page.route(origin + '/cloud', route => route.fulfill({ status: 404 }));
  await page.route(origin + '/api/**', route => {
    const key = new URL(route.request().url()).pathname.slice(5);
    const routes = {
      settings: { templates: {}, gitRecipes: true }, bases: [], editions: [], builds: [], 'package-sources': [],
      'builds/build': build, 'git-repositories': [repository], 'git-repositories/builds/build': snapshot,
      'git-repositories/demo/recipes': folder, 'git-repositories/demo/recipe': remote
    };
    if (key === 'git-repositories/demo/recipe' && route.request().method() === 'POST') {
      posts.push(route.request().postDataJSON());
      if (posts.length !== 2) {
        folder.revision = posts.length === 1 ? 'latest' : 'remote-' + posts.length;
        remote.revision = folder.revision;
        if (posts.length === 3) remote.content = content.replace('amd64', 'arm64');
        return route.fulfill({ status: 409, json: { error: 'Branch changed.' } });
      }
      folder.recipes.push(file);
      folder.revision = remote.revision = 'second';
      return route.fulfill({ json: remote });
    }
    if (!Object.hasOwn(routes, key) || route.request().method() !== 'GET') {
      failures.push(route.request().method() + ' ' + key);
      return route.fulfill({ status: 404 });
    }
    return route.fulfill({ json: routes[key] });
  });
  const button = name => page.getByRole('button', { name, exact: true });
  const review = button('Review and commit');
  const submit = button('Commit and push');
  const apply = button('Use latest as editing base');
  const dialog = page.getByRole('dialog');
  await page.goto(origin + '/#/builds/build');
  await page.getByRole('link', { name: 'Save recipe to Git' }).click();
  await page.getByRole('link', { name: repository.remote }).click();
  const filename = page.getByLabel('Recipe path');
  assert.equal(await filename.inputValue(), 'recipes/hello-2/recipe.json');
  assert.equal(await page.getByRole('link', { name: 'Download CI bundle' }).getAttribute('href'),
    '/api/builds/build/downloads/bundle');
  await filename.fill(path);
  assert(await review.isDisabled());
  assert.match(await page.locator('#view').innerText(), /context, feed, inventory.json/);
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await filename.fill(file);
  await review.click();
  assert.match(await dialog.innerText(), /Only the recipe/);
  assert.equal(posts.length, 0);
  await page.getByLabel('Commit message').fill('Save verified input');
  await submit.click();
  await apply.waitFor();
  assert(await review.isDisabled());
  assert.equal(await filename.inputValue(), file);
  await apply.click();
  await review.click();
  assert.equal(await page.getByLabel('Commit message').inputValue(), 'Save verified input');
  await submit.click();
  await button(file).click();
  assert.deepEqual(posts, ['original', 'latest'].map(revision =>
    ({ revision, path: file, content, message: 'Save verified input', create: true, sourceBuildId: build.id })));

  const editor = page.getByLabel('Recipe JSON');
  const draft = content.replace('feed', 'archives').replaceAll('\r\n', '\n');
  await editor.fill(draft);
  const leaving = page.waitForEvent('dialog');
  await page.evaluate(() => { location.hash = '#/recipes'; });
  const warning = await leaving;
  assert.match(warning.message(), /uncommitted recipe changes/);
  await warning.dismiss();
  assert.equal(await editor.inputValue(), draft);
  await review.click();
  await submit.click();
  await apply.waitFor();
  assert(await review.isDisabled());
  assert.equal(await editor.inputValue(), draft);
  assert.match(await page.getByLabel('Recipe editor').locator('.change-list').innerText(), /arm64/);
  await apply.click();
  await review.click();
  assert.match(await dialog.innerText(), /Changed fields · 2/);
  assert.equal(posts.length, 3);
  // Switch between JSON and the visual editor without flattening advanced settings.
  const source = { repository: 'https://example.org/team/demo', revision: '1'.repeat(40) };
  const advanced = { environment: { Mode: 'demo: "hello"' }, entrypoint: ['dotnet', 'Server.dll'] };
  const baseImage = 'docker.io/library/alpine@sha256:' + 'b'.repeat(64);
  const model = { schemaVersion: 1, source, targets: [
    { name: 'backend', platform: 'linux/amd64', context: 'server', baseImage, assembly: advanced,
      nuGetConfig: 'NuGet.Config', packages: { 'Example.Core': '1.0.0' } },
    { ...target, baseImage }
  ] };
  const original = JSON.stringify(model, null, 2).replaceAll('\n', '\r\n') + '\r\n';
  remote.content = original;
  await page.keyboard.press('Escape');
  await page.reload();
  await button(file).click();
  const picker = page.getByLabel('Image target');
  await picker.waitFor();
  assert(await review.isDisabled());
  await button('JSON').click();
  await button('Visual').click();
  assert(await review.isDisabled());
  await page.getByText('NuGet packages · 1', { exact: true }).click();
  await page.getByLabel('Package ID', { exact: true }).fill('Example.Api');
  await button('Add package').click();
  await page.getByLabel('Example.Api', { exact: true }).fill('2.0.0');
  await page.getByLabel('Package ID', { exact: true }).fill('example.api');
  await button('Add package').click();
  assert.equal(await page.getByLabel('Package ID', { exact: true }).evaluate(input => input.validity.valid), false);
  await page.getByLabel('Package ID', { exact: true }).fill('');
  await page.getByLabel('Example.Core', { exact: true }).fill('');
  await page.getByLabel(/Include prereleases/).check();
  await picker.selectOption('1');
  await page.getByText('Baked package inventory', { exact: true }).click();
  await page.getByLabel('Offline feed folder').fill('offline');
  await page.getByLabel('Target name', { exact: true }).fill('backend');
  await review.click();
  await page.getByText(/unique lowercase target name/).waitFor();
  assert.equal(await dialog.isVisible(), false);
  await page.getByLabel('Target name', { exact: true }).fill('studio');
  await button('JSON').click();
  const expected = structuredClone(model);
  Object.assign(expected.targets[0], { packages: { 'Example.Core': null, 'Example.Api': '2.0.0' }, allowPrerelease: true });
  Object.assign(expected.targets[1], { name: 'studio', packageFeed: 'offline' });
  assert.deepEqual(JSON.parse(await editor.inputValue()), expected);
  await editor.fill('{');
  await button('Visual').click();
  assert.equal(await editor.inputValue(), '{');
  await editor.fill('{"schemaVersion":1,"targets":[{"name":"a","name":"b"}]}');
  await button('Visual').click();
  assert(await editor.isVisible());
  expected.targets[1].context = 'frontend';
  await editor.fill(JSON.stringify(expected, null, 2) + '\n');
  await button('Visual').click();
  assert.equal(await page.getByLabel('Context folder').inputValue(), 'frontend');
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await review.click();
  assert.match(await dialog.innerText(), /Example.Api/);
  assert.equal(posts.length, 3);
  await submit.click();
  await apply.waitFor();
  assert.deepEqual(JSON.parse(posts[3].content), expected);
  assert(posts[3].content.endsWith('\r\n'));
  assert.equal(await page.getByLabel('Context folder').inputValue(), 'frontend');
  assert(await review.isDisabled());
  await apply.click();
  page.once('dialog', d => d.accept());
  await button('New recipe file').click();
  await page.getByLabel('Target name', { exact: true }).fill('backend');
  await page.getByLabel('Base image').fill(baseImage);
  await button('Add target').click();
  await page.getByLabel('Target name', { exact: true }).fill('web');
  await page.getByLabel('Base image').fill(baseImage);
  await review.click();
  await dialog.getByText('Recipe contents').click();
  assert.deepEqual(JSON.parse(await dialog.locator('pre').innerText()).targets.map(t => t.name), ['backend', 'web']);
  assert.equal(posts.length, 4);
  assert.deepEqual(failures, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    for (const width of [1250, 390]) {
      const page = await browser.newPage({ viewport: { width, height: 850 }, colorScheme: width === 390 ? 'dark' : 'light' });
      await verify(page, origin);
      await page.close();
    }
    console.log('Passed visual and JSON Git editing, build export, path collision, commit preview and draft recovery after branch changes.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
