// Run against a disposable Studio with Playwright, a registered Foundation pair,
// and a connected source containing the pair's exact Scheduling package.
// node tests/test_studio_explore.cjs http://127.0.0.1:5419 "Foundation packages"
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin, sourceName) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  page.setDefaultTimeout(10000);
  const errors = [];
  page.on('pageerror', e => { errors.push(e.message); console.error(e.message); });
  const go = async tab => {
    await page.goto(origin + '/#/explore/' + tab.toLowerCase());
    await page.locator('.explore-tabs a[aria-current=page]').filter({ hasText: tab }).waitFor();
  };
  const button = name => page.getByRole('button', { name, exact: true });
  const click = name => button(name).click();
  const field = name => page.getByLabel(name);
  const follow = name => page.getByRole('link', { name, exact: true }).click();
  const api = async path => {
    const response = await page.request.get(origin + '/api/' + path);
    assert(response.ok());
    return response.json();
  };
  const pair = (await api('host-pairs')).find(p => p.registered && p.id === 'elsa-foundation');
  assert(pair, 'Register the Foundation pair before running this test');
  const source = (await api('package-sources')).find(s => !s.archived && s.name === sourceName);
  assert(source, 'Connect the package source before running this test');

  await go('Images');
  const registryCount = (await api('registries')).length;
  await click('Connect registry');
  await field('Provider').selectOption({ label: 'Azure Container Registry' });
  await page.locator('#dialog-submit').click();
  await page.getByLabel(/Login server/).waitFor();
  await page.locator('#close-dialog').click();
  assert.equal((await api('registries')).length, registryCount);

  await field('Docker Hub namespace').fill('elsaworkflows');
  await click('Browse repositories');
  await page.locator('.explore-options button').first().waitFor();
  await field('Repository path').fill('elsa-foundation-host');
  await field('Image tag').fill('4.0.0-preview.3397');
  await click('Look up');
  await page.getByText(pair.targets.server, { exact: true }).first().waitFor();
  for (const platform of ['linux/amd64', 'linux/arm64'])
    await page.locator('.explore-surface').first().getByText(platform, { exact: true }).waitFor();
  if (await button('Register base image').count()) {
    await click('Register base image');
    assert.equal(await field('Pinned OCI reference').inputValue(), pair.targets.server);
    await page.locator('#close-dialog').click();
  }
  await go('Capabilities');
  await field('Search capabilities').fill('Scheduling');
  await page.getByText('Run on a schedule', { exact: true }).first().waitFor();
  await field('Search capabilities').fill('no-such-feature-xyz');
  await page.getByText('No results.', { exact: false }).waitFor();

  const inspect = async () => {
    await go('Packages');
    if (await field('Package source').inputValue() !== source.id) {
      await field('Package source').selectOption(source.id);
      await page.waitForURL('**/packages?source=' + source.id);
      await page.locator('.explore-bar select').getByRole('option', { selected: true }).waitFor({ state: 'attached' });
    }
    await field('Include prerelease versions').check();
    await field('Search packages').fill('Elsa.*');
    await click('Elsa.Activities.Scheduling');
    await page.getByText('Kernel Activities Scheduling', { exact: true }).waitFor();
    await page.getByText(/Exact package match/).first().waitFor();
    assert.doesNotMatch(await page.locator('#view').innerText(), /^null$/m);
  };
  await inspect();
  await follow('Use capability');
  await field('Recipe name').waitFor();
  assert(await page.getByRole('checkbox', { name: /Run on a schedule/ }).isChecked());
  assert.equal(new URLSearchParams(page.url().split('?')[1]).get('pair'), pair.id);
  await inspect();
  await follow('Create recipe');
  await page.getByText('1 package selected', { exact: true }).waitFor();
  assert.equal(await field('Package source').inputValue(), source.id);
  await inspect();
  await follow('Open in contribution editor');
  await button('Resolve dependencies').waitFor();
  await page.setViewportSize({ width: 390, height: 844 });
  for (const tab of ['Images', 'Packages', 'Capabilities']) {
    await go(tab);
    await page.locator('.explore-surface:visible').first().waitFor();
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  }
  assert.deepEqual(errors, []);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try { await verify(await browser.newPage(), process.argv[2], process.argv[3]); }
  finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
