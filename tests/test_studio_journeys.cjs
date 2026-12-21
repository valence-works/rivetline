// Opt in with a disposable local workspace. Creates and edits recipes, without starting builds.
// node tests/test_studio_journeys.cjs http://127.0.0.1:5187
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  page.setDefaultTimeout(15000);
  const errors = [];
  page.on('pageerror', error => errors.push(error.message));
  const read = async path => (await page.request.get(origin + '/api/' + path)).json();
  const builds = (await read('builds')).map(build => build.id);
  const button = name => page.getByRole('button', { name, exact: true });
  const click = name => button(name).click();
  const name = page.getByLabel('Recipe name');
  const fits = async () => assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  const { application } = await read('settings');
  await page.goto(origin + '/#/recipes/new');
  const toggle = page.getByRole('switch', { name: 'Dark mode' });
  await toggle.click();
  await page.reload();
  assert.equal(await toggle.getAttribute('aria-checked'), 'true');
  await page.locator('#navigation summary').filter({ hasText: 'Connections' }).click();
  await page.getByRole('link', { name: 'Package sources' }).waitFor();

  for (const profile of application ? [null, application] : [null]) {
    const title = 'Guided ' + (profile?.name ?? 'Hello') + ' ' + Date.now();
    await page.goto(origin + '/#/recipes/new');
    await page.locator('.start-card').getByText(profile?.name ?? 'Hello sample', { exact: true }).first().click();
    await click('Continue');
    await click('Review recipe');
    assert(await name.evaluate(input => !input.validity.valid));
    await name.fill(title);
    if (profile) await page.locator('.pilot-choice input').first().check();
    await click('Back');
    await click('Continue');
    assert.equal(await name.inputValue(), title);
    await click('Review recipe');
    await button('Save recipe').waitFor();
    assert.equal(await button('Approve and build').count(), 0);
    await fits();
    await click('Back');
    assert.equal(await name.inputValue(), title);
    if (profile) assert(await page.locator('.pilot-choice input').first().isChecked());
    await click('Review recipe');
    await click('Save recipe');
    await click('Edit recipe');
    const id = page.url().split('/').at(-1);
    const saved = async () => (await read('editions')).find(recipe => recipe.id === id);
    const original = await saved();
    assert.equal(original.name, title);
    if (profile) assert(original.composition.includeReference);
    await name.fill('Discard me');
    page.once('dialog', dialog => dialog.accept());
    await click('Cancel');
    await click('Review build');
    await button(profile ? 'Approve and build' : 'Build image').waitFor();
    await fits();
    await click('Back');
    assert.deepEqual(await saved(), original);
    await click('Edit recipe');
    await name.fill(title + ' edited');
    await click('Save changes');
    await button('Edit recipe').waitFor();
    assert.equal((await saved()).name, title + ' edited');
    await fits();
    await toggle.click();
    await page.setViewportSize({ width: 360, height: 800 });
    await click('Menu');
    await page.keyboard.press('Escape');
    assert(!await page.locator('#navigation').isVisible());
  }
  assert.deepEqual((await read('builds')).map(build => build.id), builds);
  assert.deepEqual(errors, []);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage({ colorScheme: 'light' }), process.argv[2]);
    console.log('Recipe creation, review, editing, cancellation, navigation and themes passed.');
  } finally {
    await browser.close();
  }
})();
