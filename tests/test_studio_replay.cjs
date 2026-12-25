// Run the generated GitHub Actions script against a verified build with logical connections.
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

(async () => {
  const origin = process.argv[2];
  assert.match(origin, /^http:\/\/127\.0\.0\.1:\d+$/);
  const { pipelineFor } = await import(path.resolve(__dirname, '../src/ValenceWorks.Rivetline.Studio/wwwroot/build-delivery.js'));
  const builds = await (await fetch(origin + '/api/builds')).json();
  const build = builds.find(b => b.status === 'Verified' && b.requirementsDigest);
  assert(build, 'Run test_studio_integrations.py --build first.');
  const work = fs.mkdtempSync(path.join(os.tmpdir(), 'rivetline-replay-'));
  try {
    const root = path.join(work, 'recipes/distribution');
    fs.mkdirSync(root, { recursive: true });
    const bundle = await fetch(origin + '/api/builds/' + build.id + '/downloads/bundle');
    assert(bundle.ok);
    fs.writeFileSync(path.join(work, 'bundle.zip'), Buffer.from(await bundle.arrayBuffer()));
    const run = (command, ...args) => execFileSync(command, args, { cwd: work, stdio: 'inherit' });
    run('unzip', '-q', 'bundle.zip', '-d', root);
    run('git', 'init', '-q');
    run('git', '-c', 'user.name=test', '-c', 'user.email=test@example.invalid', 'commit', '-q', '--allow-empty', '-m', 'Replay');

    const yaml = pipelineFor('github', build.receipt, true);
    const block = yaml.split('        run: |\n')[1].split('      - uses:')[0];
    fs.writeFileSync(path.join(work, 'replay.sh'), block.replace(/^ {10}/gm, ''));
    run('bash', 'replay.sh');

    const read = name => JSON.parse(fs.readFileSync(path.join(root, name)));
    const original = read('application-requirements.json');
    const exported = read('replay/application-requirements.json');
    const targets = read('replay/build-receipt.json').targets.map(t =>
      ({ id: t.name, platform: t.platform, imageDigest: t.imageManifestDigest }));
    assert.deepEqual(exported, { ...original, targets });
    console.log('Replayed image and requirements agree:', targets[0].imageDigest,
      targets[0].imageDigest === original.targets[0].imageDigest ? '(same digest as Studio)' : '(new digest)');
  } finally {
    fs.rmSync(work, { recursive: true, force: true });
  }
})().catch(error => { console.error(error); process.exitCode = 1; });
