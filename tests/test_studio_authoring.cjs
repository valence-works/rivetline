// Run against an empty, disposable local Studio with Elsa Core staged. Imports the starter and saves one preset.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  page.setDefaultTimeout(10000);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const read = async route => (await page.request.get(origin + '/api/' + route)).json();
  const recipes = await read('editions');
  const label = name => page.getByLabel(name);
  const go = name => page.getByRole('link', { name, exact: true }).click();
  const capture = async name => {
    if (process.env.SCREENSHOTS)
      await page.screenshot({ path: process.env.SCREENSHOTS + '/' + name + '.png', fullPage: true });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), name);
  };

  for (const route of ['contributions', 'capabilities', 'presets', 'editions'])
    assert.equal((await read(route)).length, 0, 'Use an empty Studio workspace');
  await page.goto(origin + '/#/backups');
  const backup = require('node:path').resolve(__dirname, '../examples/elsa-core/elsa-core-starter.zip');
  async function restore() {
    await label('Workspace backup ZIP').setInputFiles(backup);
    await page.getByRole('button', { name: 'Import backup' }).click();
    await page.getByText('Import complete', { exact: true }).waitFor();
  }
  await restore();
  assert.equal((await read('contributions')).length, 9);
  assert.equal((await read('capabilities')).length, 9);
  assert.equal((await read('presets')).length, 3);
  await go('Open presets');
  await go('Create preset');
  const filter = label('Filter capabilities');
  const choice = title => page.locator('.pilot-choice').filter({ hasText: title }).locator('input');
  await choice('User tasks on the server').check();
  await filter.fill('templates');
  assert.ok(await choice('User tasks on the server').isHidden());
  await choice('Reuse workflow templates').check();
  const preview = page.locator('.pilot aside');
  await preview.getByText('User tasks on the server · Reuse workflow templates').waitFor();
  assert.doesNotMatch(await preview.innerText(), /\bnull\b/);
  await capture('create-preset');
  await page.setViewportSize({ width: 390, height: 844 });
  await capture('create-preset-mobile');
  await filter.clear();
  assert.ok(await choice('User tasks on the server').isChecked());
  await preview.getByRole('button', { name: 'Save preset' }).click();
  const name = 'Test templates and tasks ' + Date.now();
  await label('Preset name').fill(name);
  await page.locator('#dialog-submit').click();
  await page.locator('article').filter({ hasText: name }).waitFor();
  const preset = (await read('presets')).find(p => p.definition.name === name);
  assert.deepEqual(preset.composition.capabilities.map(c => c.id).sort(), ['elsa-starter.templates', 'elsa-starter.user-tasks']);
  assert.deepEqual(await read('editions'), recipes);

  await page.setViewportSize({ width: 1360, height: 940 });
  await page.goto(origin + '/#/contributions/new');
  await page.getByText('Import declaration', { exact: true }).click();
  const download = page.waitForEvent('download');
  await go('Download example JSON');
  const sample = await download;
  const file = label('Contribution JSON file');
  const setJson = buffer => file.setInputFiles({ name: 'sample.json', mimeType: 'application/json', buffer });
  await setJson(Buffer.from('{'));
  await page.getByText(/Invalid JSON/).waitFor();
  const content = require('node:fs').readFileSync(await sample.path());
  await setJson(Buffer.from(JSON.stringify({ ...JSON.parse(content), requires: ['missing@1.0.0'] })));
  await page.getByText(/Add the required contributions first/).waitFor();
  await setJson(content);
  assert.equal(await label('Contribution name').inputValue(), 'Send order reminders');
  await page.getByText('Save the declaration now', { exact: false }).waitFor();
  await capture('import-declaration');
  await page.reload();
  await page.getByRole('button', { name: 'Choose a host feature' }).click();
  assert.ok(await label('Map to Elsa Core Server').isChecked());
  await label('Filter by feature or package').fill('WorkflowsRuntimeKernelUserTasksApi');
  await page.getByText('WorkflowsRuntimeKernelUserTasksApi', { exact: true }).click();
  await page.getByText('Keelchart validated the Server plan.', { exact: true }).waitFor();
  assert.ok(await label('Contribution name').inputValue());
  assert.ok(await label('Identifier').inputValue());
  await capture('create-contribution');
  await page.goto(origin + '/#/backups');
  await restore();
  await page.getByText('This backup added no new items.').waitFor();
  assert.equal((await read('presets')).length, 4);
  assert.deepEqual(errors, []);
}

(async () => {
  const origin = process.argv[2];
  assert.match(origin || '', /^http:\/\/127\.0\.0\.1:\d+$/, 'Supply a disposable Studio origin');
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage({ viewport: { width: 1360, height: 940 } }), origin);
    console.log('Preset creation, declaration import and feature suggestions passed.');
  } finally {
    await browser.close();
  }
})();
