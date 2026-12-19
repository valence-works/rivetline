// Opt-in browser proof. Run against an Elsa publisher, or pass a prepared folder on a generic worker.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

(async () => {
  const [, , url, output, folder, pair] = process.argv;
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1300, height: 920 } });
  page.setDefaultTimeout(10000);
  const api = async path => (await page.request.get(url + '/api/' + path)).json();
  const button = name => page.getByRole('button', { name, exact: true });
  const screenshot = async name => {
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + (folder ? 'folder-' : 'current-') + name + '.png', fullPage: true });
  };
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  try {
    const before = await api('application-bundles');
    await page.goto(url + '/#/applications');
    await page.getByRole('link', { name: 'Create bundle', exact: true }).click();
    if (folder) {
      assert.doesNotMatch(await page.locator('#view').innerText(), /elsa/i);
      await page.getByLabel('Application folder', { exact: true }).setInputFiles(folder);
    }
    await page.getByLabel('Application name').fill('Elsa 4');
    const version = page.getByLabel('Version', { exact: false }).first();
    await version.fill('bad');
    await button('Continue').click();
    assert.ok(await version.evaluate(input => !input.validity.valid));
    await version.fill('1.1.0');
    await screenshot('application');
    await button('Continue').click();
    await page.getByText('Choose what to include').waitFor();
    if (pair) {
      await page.getByText('Add another host pair').click();
      await page.getByLabel('Host pair folder').setInputFiles(pair);
      await page.getByRole('checkbox', { name: /Elsa Foundation/ }).waitFor();
    }
    if (await page.getByText('Additional library items').count()) {
      await page.getByText('Additional library items').click();
      const timer = page.getByRole('checkbox', { name: /Timer only/ });
      if (await timer.count()) await timer.check();
    }
    const readiness = page.getByLabel('Include the runtime readiness check');
    if (await readiness.count()) {
      assert.equal(await readiness.isChecked(), false);
      if (!folder) await readiness.check();
    }
    await button('Add preset').click();
    if (folder) {
      await page.getByLabel('Preset name').fill('Elsa Core + Scheduling');
      await page.getByLabel('Include Scheduling').check();
    } else {
      await page.getByLabel('Start from').selectOption({ label: 'Clean Foundation · saved recipe' });
    }
    await screenshot('preset');
    await page.getByRole('dialog').getByRole('button', { name: 'Add preset' }).click();
    await page.getByRole('dialog').waitFor({ state: 'hidden' });
    await screenshot('contents');
    await button('Continue').click();
    await page.getByText('Set up recipe templates').waitFor();
    const names = page.getByLabel('Template name', { exact: true });
    assert.equal(await names.count(), folder ? 3 : 4);
    const first = await names.first().inputValue();
    await button('Move up').first().click();
    assert.notEqual(await names.first().inputValue(), first);
    await button('Move down').first().click();
    assert.equal(await names.first().inputValue(), first);
    await names.last().fill(folder ? 'Foundation hosts' : 'Clean Foundation starter');
    await page.getByRole('radio').last().check();
    await button('Back').click();
    await button('Continue').click();
    assert.ok(await page.getByRole('radio').last().isChecked());
    await page.locator('#theme-switch').click();
    await page.setViewportSize({ width: 390, height: 844 });
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390);
    await screenshot('templates-mobile');
    await page.setViewportSize({ width: 1300, height: 920 });
    await screenshot('templates');
    const response = page.waitForResponse(r => r.url().endsWith('/application-bundles/prepare'), { timeout: 150000 });
    await button('Prepare bundle').click();
    const result = await response;
    const data = await result.json();
    assert.ok(result.ok(), JSON.stringify(data).slice(0, 340));
    await page.getByText('Your bundle is ready').waitFor();
    await screenshot('export');
    assert.equal(data.summary.variants.length, 2);
    if (!folder) {
      const draft = result.request().postDataJSON();
      const reject = async body => {
        const response = await page.request.post(url + '/api/application-bundles/prepare', {
          headers: { 'X-Rivetline-Studio': '1' }, data: body
        });
        assert.equal(response.status(), 400);
        return (await response.json()).error;
      };
      assert.match(await reject({ ...draft, revision: 'stale' }), /source changed/);
      assert.match(await reject({ ...draft, pairs: [] }), /host pair/);
      assert.match(await reject({ ...draft, presets: [], templates: [{ preset: 'other' }] }), /included preset/);
      assert.equal(data.summary.templates.at(-1), 'Clean Foundation starter');
    }
    const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('link', { name: 'Download bundle' }).click()]);
    await download.saveAs(output);
    assert.equal(fs.statSync(output).size, data.bytes);
    const digest = require('node:crypto').createHash('sha256');
    for await (const chunk of fs.createReadStream(output)) digest.update(chunk);
    assert.equal('sha256:' + digest.digest('hex'), data.summary.sha256);
    assert.deepEqual(await api('application-bundles'), before);
    assert.deepEqual(errors, []);
    console.log(data.name, data.bytes, data.files, data.summary.sha256, data.summary.templates);
  } catch (error) {
    console.error(errors, (await page.locator('#view').innerText()).slice(-950));
    await screenshot('failure');
    throw error;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
