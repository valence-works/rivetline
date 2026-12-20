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
        folder.revision = posts.length === 1 ? 'latest' : 'third';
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
    console.log('Passed Git build export, path collision, commit preview and draft recovery after branch changes.');
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
