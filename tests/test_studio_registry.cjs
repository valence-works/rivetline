// Opt-in. Use a disposable local Studio, with an authenticated TLS registry at
// test.registry:5000 on the worker network and an account named publisher.
// node tests/test_studio_registry.cjs http://127.0.0.1:5187 /path/to/test-password
const assert = require('node:assert/strict');
const fs = require('node:fs');
const { chromium } = require('playwright');

async function verify(page, origin, password) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const name = 'registry-' + Date.now();
  const go = route => page.goto(origin + '/#/' + route);
  const click = name => page.getByRole('button', { name, exact: true }).click();
  const field = name => page.getByLabel(name);
  const confirm = () => page.locator('#dialog-submit').click();
  const get = async path => {
    const result = await page.request.get(origin + '/api/' + path);
    assert(result.ok());
    const body = await result.text();
    assert(!body.includes(password));
    return JSON.parse(body);
  };
  const credentials = async value => {
    await field('Username or client ID').fill('publisher');
    await field('Access token or password').fill(value);
    await confirm();
    await page.locator('dialog').waitFor({ state: 'hidden' });
  };
  const card = page.locator('article').filter({ hasText: name });
  await go('registries');
  await click('Add registry');
  await field('Registry name').fill(name);
  await field('Registry host').fill('test.registry:5000');
  await field('Namespace').fill(name);
  await credentials('incorrect-test-password');
  await card.getByText('Credentials saved').waitFor();
  const registry = (await get('registries')).find(r => r.name === name);
  assert(registry.authenticated && !registry.credentials);

  await go('recipes/new?preset=hello');
  await field('Recipe name').fill(name);
  await click('Review recipe');
  await click('Save recipe');
  await click('Review build');
  await click('More build options');
  await click('Build & Push…');
  await field('Container registry').selectOption(registry.id);
  await field('Repository for ' + name).fill('example');
  await field('Tag').fill('test');
  const reference = 'test.registry:5000/' + name + '/example:test';
  await page.getByText(reference, { exact: true }).waitFor();
  await confirm();
  await page.waitForURL(/builds\//);
  const route = page.url().split('#/')[1];
  await page.getByText('Retry push', { exact: true }).waitFor({ timeout: 180000 });
  const failed = await get(route);
  assert.equal(failed.status, 'Verified');
  assert.equal(failed.push.status, 'Failed');
  assert.equal(failed.push.images[0].reference, reference);

  await go('registries');
  await card.getByText('Update credentials').click();
  await credentials(password);
  await go(route);
  await click('Retry push');
  assert.equal(await field('Container registry').inputValue(), registry.id);
  await confirm();
  await page.locator('.status.pushed').waitFor({ timeout: 120000 });
  const pushed = await get(route);
  assert.equal(pushed.id, failed.id);
  assert.deepEqual(pushed.receipt, failed.receipt);
  assert.equal(pushed.push.images[0].digest, pushed.receipt.targets[0].imageManifestDigest);
  assert.equal(pushed.push.images[0].reference, reference);

  // Inspect the destination just published, without publishing it again.
  await click('Push to registry');
  await click('Browse repositories for ' + name);
  await click(name + '/example');
  assert.equal(await field('Repository for ' + name).inputValue(), 'example');
  await click('Check existing tags');
  await page.getByText(/This tag already exists/).waitFor();
  await page.locator('dialog').getByText(reference.slice(0, -5) + '@' + pushed.push.images[0].digest).waitFor();
  await page.keyboard.press('Escape');
  assert.deepEqual((await get(route)).push, pushed.push);

  await go('recipes/' + pushed.edition.id);
  await click('Review build');
  await click('Build image');
  await page.waitForURL(/builds\//);
  await page.getByRole('button', { name: 'Push to registry' }).waitFor({ timeout: 180000 });
  const local = await get(page.url().split('#/')[1]);
  assert(local.status === 'Verified' && !local.push && local.id !== failed.id);

  await go('registries');
  await card.getByText('Remove', { exact: true }).click();
  await confirm();
  await card.waitFor({ state: 'detached' });
  assert(!(await get('registries')).some(r => r.id === registry.id));
  console.log('Registration, rejected push, credential update, verified retry, local build and removal passed.');
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage(), process.argv[2], fs.readFileSync(process.argv[3], 'utf8').trim());
  } finally {
    await browser.close();
  }
})();
