// Called by test_studio_custom_application.py after it prepares the disposable feed.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

(async () => {
  const [, , url, output] = process.argv;
  assert.match(url, /^http:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1370, height: 950 } });
  page.setDefaultTimeout(12000);
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  const click = name => page.getByRole('button', { name, exact: true }).click();
  const input = name => page.getByLabel(name, { exact: true });
  const select = name => page.getByRole('combobox', { name, exact: true });
  const box = name => page.getByRole('checkbox', { name: new RegExp('^' + name) });
  const shot = async name => {
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + name + '.png', fullPage: true });
  };
  try {
    await page.goto(url + '/#/applications');
    await page.getByText('Design from scratch', { exact: true }).click();
    await input('Application name').fill('Orders');
    await select('Build platform').selectOption('linux/arm64');
    assert.equal(await input('Repository URL').count(), 0);
    assert.equal(await input('Commit SHA').count(), 0);
    await shot('01-application');
    await click('Define hosts');
    for (const name of ['API', 'Web']) {
      if (name === 'Web') await click('Add host');
      await input('Host name').last().fill(name);
      await select('Base image').last().selectOption({ label: 'Stock CShells Host' });
    }
    await page.getByText('Shell and package locations', { exact: true }).last().click();
    await input('Shell name').last().fill('Portal');
    await shot('02-hosts');
    await click('Choose inputs');
    await page.getByLabel('Features built into the image').first().fill('Logging\nAudit');
    for (const [i, id] of ['api', 'web'].entries()) {
      await select('Package source').nth(i).selectOption({ label: 'Demo packages' });
      await input('Include Orders.' + id).nth(i).check();
    }
    await box('Offer an HTTP check').check();
    await select('Host to check').selectOption('web');
    await shot('03-packages');
    await click('Discover features');
    await box('Logging').check({ timeout: 60000 });
    await shot('04-baseline');
    await click('Map capabilities');
    await input('Capability name').fill('Order processing');
    await input('Contribution name').fill('Accept orders');
    await box('OrdersApi').check();
    await click('Add contribution');
    await input('Contribution name').last().fill('View orders');
    await box('OrdersWeb').check();
    await click('Add capability');
    await input('Capability name').last().fill('Auditing');
    await input('Contribution name').last().fill('Audit log');
    await box('Audit').last().check();
    await click('Edit capability');
    assert.equal(await input('Contribution name').inputValue(), 'Accept orders');
    assert.ok(await box('OrdersApi').isChecked());
    await shot('05-mappings');
    await click('Define presets');
    await click('Add preset');
    await input('Preset name').fill('Orders with auditing');
    await box('Order processing').check();
    await box('Auditing').check();
    await shot('06-presets');
    await click('Review application');
    await page.getByText('Build record', { exact: true }).waitFor();
    const repository = select('Git repository (optional)');
    if (await repository.count()) assert.equal(await repository.inputValue(), '');
    if (process.env.RIVETLINE_TEST_GIT_LINK)
      await repository.selectOption(process.env.RIVETLINE_TEST_GIT_LINK);
    await shot('07-review');
    await page.setViewportSize({ width: 390, height: 844 });
    await shot('08-mobile');
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390);
    await page.setViewportSize({ width: 1370, height: 950 });
    await click('Check and export');
    await page.getByText('Your application is ready').waitFor({ timeout: 120000 });
    await shot('09-export');
    const download = page.waitForEvent('download');
    await page.getByText('Download bundle').click();
    await (await download).saveAs(output);
    await click('Review installation');
    await box('I trust').check();
    await click('Install application');
    await page.getByText('Installed', { exact: true }).waitFor();
    await page.reload();
    await page.getByText('Installed', { exact: true }).waitFor();
    await shot('10-installed');
    await page.goto(url + '/#/capabilities/mappings?new&from=extended');
    await page.getByText('Matches built-in Order processing on all targets.').waitFor();
    assert.ok(await box('OrdersWeb').isChecked());
    assert.equal(await box('OrdersWeb').count(), 1);
    await shot('11-host-mapping');
    assert.deepEqual(errors, []);
  } catch (e) {
    await shot('designer-error');
    console.error((await page.locator('#view').innerText()).slice(-800));
    throw e;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
