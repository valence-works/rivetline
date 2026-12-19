// Run against a local Studio. Browser fixtures intercept all cloud requests.
// node tests/test_studio_workspaces.cjs http://127.0.0.1:5187
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function verify(page, origin) {
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  page.setDefaultTimeout(5000);
  let suggestedWorkspaceName = 'Sipke’s workspace';
  const workspaces = [];
  const submissions = [];
  await page.route(origin + '/cloud', route =>
    route.fulfill({ json: { signedIn: true, suggestedWorkspaceName } }));
  await page.route(origin + '/cloud/workspaces', route => {
    if (route.request().method() === 'GET') return route.fulfill({ json: workspaces });
    submissions.push(route.request().postDataJSON());
    return route.fulfill({ status: 400, json: { error: 'Try another name.' } });
  });

  await page.goto(origin);
  const name = page.getByRole('textbox', { name: /Workspace name/ });
  const create = page.getByRole('button', { name: 'Create workspace' });
  assert.equal(await name.inputValue(), suggestedWorkspaceName);
  assert.deepEqual(submissions, []);
  await create.click();
  await page.getByText('Try another name.').waitFor();
  assert.deepEqual(submissions, [{ name: suggestedWorkspaceName }]);
  await name.fill('Team workspace');
  await create.click();
  await page.getByText('Try another name.').waitFor();
  assert.equal(await name.inputValue(), 'Team workspace');
  assert.deepEqual(submissions[1], { name: 'Team workspace' });

  suggestedWorkspaceName = undefined;
  await page.reload();
  assert.equal(await name.inputValue(), 'My workspace');
  suggestedWorkspaceName = 'Sipke’s workspace';
  workspaces.push({ id: 'existing', name: 'Existing team', role: 'Member' });
  await page.goto(origin + '/?workspace=unavailable');
  await page.getByRole('link', { name: 'Existing team' }).waitFor();
  assert.equal(await name.inputValue(), '');
  assert.equal(submissions.length, 2);
}

(async () => {
  const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH });
  try {
    await verify(await browser.newPage(), process.argv[2]);
    console.log('Workspace suggestions, edits, failed submissions and returning users passed.');
  } finally {
    await browser.close();
  }
})();
