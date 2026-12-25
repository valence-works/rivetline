import { copyValue } from './copy-value.js';

export function elapsed(build) {
  const end = build.output?.at(-1);
  if (!end || !['Verified', 'Failed', 'Interrupted'].includes(end.step)) return '';
  const seconds = Math.round((Date.parse(end.at) - Date.parse(build.createdAt)) / 1000);
  if (!Number.isFinite(seconds) || seconds < 0) return '';
  return (seconds >= 60 ? Math.floor(seconds / 60) + 'm ' : '') + seconds % 60 + 's including queue';
}

export function receiptDetails({ node, definitions }, receipt) {
  const tools = receipt.toolchain;
  const rows = [
    ['Rivetline', receipt.builderVersion], ['.NET SDK', tools?.dotNetSdkVersion],
    ['Buildx', tools?.buildxVersion], ['BuildKit', tools?.buildKitVersions?.join(', ')],
    ['Recipe SHA-256', receipt.recipeSha256], ['Lock SHA-256', receipt.lockSha256],
    ...receipt.targets.flatMap(t => [[t.name + ' · Base', t.baseImage], [t.name + ' · Base manifest', t.basePlatformDigest],
      [t.name + ' · Archive SHA-256', t.archiveSha256]])
  ].filter(([, value]) => value);
  return rows.length ? node('details', { class: 'build-comparison' }, node('summary', {}, 'Inputs and toolchain'),
    definitions(rows.map(([label, value]) => [label, node('code', {}, value)]))) : null;
}

const replay = 'rivetline build --recipe recipe.json --lock distribution.lock.json --locked --output replay';

// A rebuild can have a different image digest, so bind the approved plan to the new receipt.
// Connections do not affect the lock. Pin the plan digest here too, or another reviewed plan could pass.
const exportRequirements = planDigest => [
  'git init -q "$scratch/keelchart"',
  'git -C "$scratch/keelchart" fetch -q --depth 1 https://github.com/valence-works/keelchart 9762c503069393554ee25f221f7d868c2df89912',
  'git -C "$scratch/keelchart" checkout -q FETCH_HEAD',
  'dotnet build "$scratch/keelchart/src/Keelchart.Cli" -c Release -o "$scratch/planner"',
  'jq --arg plan ' + planDigest + ' \'{planDigest: $plan, targets: [.targets[] | {id: .name, platform, imageDigest: .imageManifestDigest}]}\' replay/build-receipt.json > "$scratch/evidence.json"',
  'dotnet "$scratch/planner/keelchart.dll" manifest composition/application.json "$scratch/evidence.json" > "$scratch/requirements.json"',
  'cp "$scratch/requirements.json" replay/application-requirements.json'
];

// Only substitute validated checksums. Recipe text, package IDs and source URLs never enter the shell.
export function pipelineFor(provider, receipt, requirementsDigest = null) {
  const hash = /^sha256:([a-f0-9]{64})$/.exec(receipt.lockSha256)?.[1];
  const platform = receipt.targets[0]?.platform;
  if (!hash || !['linux/amd64', 'linux/arm64'].includes(platform) ||
    !receipt.targets.every(t => t.platform === platform) ||
    (requirementsDigest && !/^sha256:[a-f0-9]{64}$/.test(requirementsDigest))) return null;
  const arm = platform === 'linux/arm64';
  const script = [
    'set -euo pipefail',
    'cd recipes/distribution',
    'echo "' + hash + '  distribution.lock.json" | sha256sum -c -',
    'scratch=$(mktemp -d)',
    'export BUILDX_BUILDER="rivetline-$$-$RANDOM"',
    'docker buildx create --name "$BUILDX_BUILDER" --driver docker-container --driver-opt image=moby/buildkit:v0.35.1@sha256:baf6138eb8c37644800c7c913fba051e840ebb9ba13eaf92d92ef9a1712d0b4c',
    'trap \'docker buildx rm "$BUILDX_BUILDER" >/dev/null || true; rm -rf "$scratch"\' EXIT',
    'echo \'<configuration><packageSources><clear/><add key="nuget" value="https://api.nuget.org/v3/index.json"/></packageSources></configuration>\' > "$scratch/NuGet.Config"',
    'dotnet tool install ValenceWorks.Rivetline.Cli --version 1.2.0 --tool-path "$scratch" --configfile "$scratch/NuGet.Config"',
    '"$scratch"/' + replay,
    'test -s replay/build-receipt.json',
    ...(requirementsDigest ? exportRequirements(requirementsDigest) : []),
    'cp distribution.lock.json replay/',
    'git rev-parse HEAD > replay/repository-commit.txt'
  ];
  if (provider === 'github') return [
    'name: Replay Rivetline build', 'on: [workflow_dispatch]', 'permissions:', '  contents: read',
    'jobs:', '  replay:', '    runs-on: ' + (arm ? 'ubuntu-24.04-arm' : 'ubuntu-24.04'),
    '    steps:', '      - uses: actions/checkout@11d5960a326750d5838078e36cf38b85af677262',
    '        with:', '          persist-credentials: false',
    '      - uses: actions/setup-dotnet@67a3573c9a986a3f9c594539f4ab511d57bb3ce9',
    '        with:', '          dotnet-version: 10.0.404',
    '      - name: Replay locked inputs', '        run: |', ...script.map(line => '          ' + line),
    '      - uses: actions/upload-artifact@ea165f8d65b6e75b540449e92b4886f43607fa02',
    '        with:', '          name: distribution', '          path: recipes/distribution/replay', '          if-no-files-found: error', ''
  ].join('\n');
  return ['trigger: none', 'pr: none', 'pool:', arm ? '  name: LinuxArm64' : '  vmImage: ubuntu-24.04',
    'steps:', '  - checkout: self', '    persistCredentials: false',
    '  - task: UseDotNet@2', '    inputs:', '      packageType: sdk', '      version: 10.0.404',
    '  - bash: |', ...script.map(line => '      ' + line), '    displayName: Replay locked inputs',
    '  - publish: recipes/distribution/replay', '    artifact: distribution', ''].join('\n');
}

function pipelineGuide(ui, receipt, requirementsDigest) {
  const { node, label, p, link } = ui;
  if (!pipelineFor('github', receipt, requirementsDigest)) return null;
  const select = node('select', {}, new Option('GitHub Actions', 'github'), new Option('Azure DevOps', 'azure'));
  const instructions = node('div', { class: 'stack', 'aria-live': 'polite' });
  function render() {
    const github = select.value === 'github';
    const file = github ? '.github/workflows/rivetline.yml' : 'azure-pipelines.yml';
    const yaml = pipelineFor(select.value, receipt, requirementsDigest);
    const download = link('Download pipeline YAML', 'data:text/plain;charset=utf-8,' + encodeURIComponent(yaml), 'button');
    download.download = file.split('/').at(-1);
    instructions.replaceChildren(node('ol', { class: 'replay-steps' },
      node('li', {}, 'Extract the entire CI bundle into ', node('code', {}, 'recipes/distribution/'),
        ' in a private repository. Check that you can store the included packages there.'),
      node('li', {}, 'Save the pipeline as ', node('code', {}, file), ' and commit it with the bundle. Keep file bytes unchanged.'),
      node('li', {}, github ? 'On the default branch, open Actions → Replay Rivetline build → Run workflow.'
        : 'Create a pipeline from the existing YAML file, then choose Run pipeline.')),
      ...(receipt.targets[0].platform === 'linux/arm64' ? [p(github ? 'Choose an ARM64 runner available to your repository.'
        : 'Replace LinuxArm64 with your own ARM64 agent pool with Docker and Buildx installed.', 'hint')] : []),
      download,
      p('The manual pipeline verifies this lock and saves the images, lock and receipt as a pipeline artifact. Download fresh YAML if you change the lock.', 'hint'),
      ...(requirementsDigest ? [p('It also writes application-requirements.json for the images it builds. Use that file with those images, not the one in the bundle. Download fresh YAML if you change a connection.', 'hint')] : []));
  }
  select.onchange = render;
  render();
  return node('details', { class: 'build-comparison replay-guide' }, node('summary', {}, 'Set up a build pipeline'),
    node('div', { class: 'stack' }, label('CI provider', select), instructions));
}

export function replayPanel(ui, build) {
  const { panel, p, node, link } = ui;
  const platforms = [...new Set(build.receipt.targets.map(t => t.platform))];
  return panel('Replay in CI',
    p('Extract the full CI bundle. From its root, run the locked build on ' + platforms.join(' and ') +
      ' with the Rivetline CLI, .NET 10 and Docker Buildx. Your runner may need access to the pinned base images.', 'hint'),
    copyValue(ui, replay, 'Copy replay command'),
    pipelineGuide(ui, build.receipt, build.requirementsDigest),
    node('details', { class: 'build-comparison' }, node('summary', {}, 'Publish the verified images from your own runner'),
      node('div', { class: 'stack' },
        p('To promote this exact build, place its downloaded OCI archives, lock and receipt together in a clean directory. Keep their original filenames.'),
        p('Sign in to your registry on the runner. The publishing script checks the files against the receipt and verifies each remote manifest digest.'),
        link('Open the publishing script on GitHub ↗', 'https://github.com/valence-works/rivetline/blob/main/examples/RecipePipeline/ci/publish.sh'),
        copyValue(ui, 'bash ci/publish.sh ./artifacts registry.example.org/team v1', 'Copy publishing example'),
        p('Save the script as ci/publish.sh. Replace the directory, registry, namespace and tag before running. A push can replace an existing tag.', 'hint'))));
}
