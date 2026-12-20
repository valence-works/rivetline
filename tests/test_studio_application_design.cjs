// Opt-in browser proof. Start a generic local worker with the planner and empty workspace.
// Input is a published base reference. No injected profile, archive, recipe or application data.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

(async () => {
  const [, , url, output] = process.argv;
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  const page = await browser.newPage({ viewport: { width: 1300, height: 920 } });
  page.setDefaultTimeout(12000);
  const errors = [];
  page.on('pageerror', e => { errors.push(e.message); console.error(e.message); });
  const button = name => page.getByRole('button', { name, exact: true });
  const shot = async name => {
    if (process.env.RIVETLINE_SCREENSHOTS)
      await page.screenshot({ path: process.env.RIVETLINE_SCREENSHOTS + '/' + name + '.png', fullPage: true });
  };
  const submit = async (label, route) => {
    const reply = page.waitForResponse(r => r.url().endsWith('/application-bundles/' + route), { timeout: 240000 });
    await button(label).click();
    const response = await reply;
    if (!response.ok()) throw Error(await response.text());
    console.log(route, response.status());
    return response.json();
  };
  try {
    await page.goto(url + '/#/applications');
    await page.getByRole('link', { name: 'Create application', exact: true }).click();
    const input = page.getByLabel('Pinned base image');
    await input.waitFor();
    assert.doesNotMatch(await page.locator('#view').innerText(), /elsa/i);
    await shot('design-empty');
    await input.fill('docker.io/elsaworkflows/elsa-foundation-host@sha256:ee76cc5d39274a05951f27869e5a05efef380b20e667e2bb604e822e99e575af');
    await submit('Find compatible hosts', 'hosts');
    await page.getByLabel('Build platform').selectOption('linux/arm64');
    await shot('design-hosts');
    const scan = await submit('Connect and discover', 'discover');
    assert.deepEqual(scan.hosts.map(h => h.packages.length), [157, 2]);
    await page.getByLabel('Capability name').fill('Scheduling');
    await page.getByLabel('What does it do?').fill('Start recurring workflows and schedule timers.');
    await page.getByLabel('Contribution name').first().fill('Recurring workflow starts');
    for (const id of ['StandaloneTriggersApi', 'StandaloneScheduleTriggerAuthoring', 'PreparedStandaloneScheduleTriggers'])
      await page.getByRole('checkbox', { name: new RegExp('^' + id) }).check();
    await page.getByText('Enable public settings', { exact: true }).click();
    await page.getByRole('checkbox', { name: /^PreparedStandaloneStarts/ }).check();
    await button('Add contribution').click();
    await page.getByLabel('Contribution name').last().fill('Timer activity');
    await page.getByRole('searchbox').last().fill('KernelActivitiesScheduling');
    await page.getByRole('checkbox', { name: /^KernelActivitiesScheduling/ }).last().check();
    await page.getByRole('checkbox', { name: /^Include lib.*Scheduling.dll/ }).last().check();
    await shot('design-mapping');
    await button('Define presets').click();
    for (const [field, value] of [['Baseline preset', 'Elsa Core'], ['Extended preset', 'Elsa Core + Scheduling'],
      ['Baseline template', 'Elsa Core'], ['Extended template', 'Elsa Core + Scheduling']])
      await page.getByLabel(field, { exact: true }).fill(value);
    await button('Review application').click();
    await shot('design-review');
    await page.setViewportSize({ width: 390, height: 844 });
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth), 390);
    await shot('design-mobile');
    await page.setViewportSize({ width: 1300, height: 920 });
    const checked = await submit('Check and export', 'create');
    const download = page.waitForEvent('download');
    await page.getByRole('link', { name: 'Download bundle' }).click();
    await (await download).saveAs(output);
    assert.deepEqual(checked.summary.templates, ['Elsa Core', 'Elsa Core + Scheduling']);
    console.log(checked.summary.sha256, checked.bytes);
    await shot('design-export');
    if (process.argv.includes('--install')) {
      await button('Review installation').click();
      await page.getByRole('checkbox', { name: /I trust/ }).check();
      await button('Install application').click();
      await page.getByText('Installed', { exact: true }).waitFor();
    }
    assert.deepEqual(errors, []);
  } catch (e) {
    await shot('design-error');
    console.error((await page.locator('#view').innerText()).slice(-800));
    throw e;
  } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
