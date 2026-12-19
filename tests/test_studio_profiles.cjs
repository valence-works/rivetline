// Opt-in, read-only browser check. Supply a Studio with stage_sample_profile.py inputs
// followed by a Studio without a profile. No image is started or built.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

(async () => {
  const [, , mounted, empty] = process.argv;
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    const page = await browser.newPage();
    const text = value => page.getByText(value, { exact: true }).first();
    await page.goto(empty + '/#/presets');
    await text('No application profile').waitFor();
    await text('Open the recipe editor').click();
    await text('Hello sample').click();
    await page.getByRole('button', { name: 'Continue', exact: true }).click();
    await page.getByLabel('Recipe name').fill('Manual');
    await text('Review recipe').click();
    await text('Save recipe').waitFor();

    await page.goto(mounted + '/#/presets');
    await text('Report processor').waitFor();
    await text('Inspect').click();
    await text('Features (0)').waitFor();
    await page.keyboard.press('Escape');
    await text('Export reports').click();
    await text('CSV files').waitFor();
    await page.keyboard.press('Escape');
    await text('Create recipe').click();
    await page.getByLabel('Recipe name').fill('Reports trial');
    await page.locator('.pilot-choice input').first().check();
    await text('Review recipe').click();
    await page.getByText('1 feature enabled directly').waitFor();
    await page.locator('.host-list').getByText('Report processor', { exact: true }).waitFor();
    await page.locator('.host-list').getByText('linux/amd64', { exact: false }).waitFor();
    assert.doesNotMatch(await page.locator('main').innerText(), /elsa|scheduling|server|timer activity/i);
    for (const route of ['capabilities/mappings?new&from=export', 'capabilities/new?from=export']) {
      await page.goto(mounted + '/#/' + route);
      await page.getByRole('heading', { name: route.includes('mappings') ? 'Create host mapping' : 'Create capability' }).waitFor();
      await page.getByText('Matches built-in Export').waitFor();
    }
    console.log('Manual authoring and independent single-target profile passed.');
  } finally {
    await browser.close();
  }
})();
