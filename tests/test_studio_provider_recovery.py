"""Opt-in browser proof on a disposable local Studio with the Elsa 4 Package catalog installed."""
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import uuid
import zipfile

from test_studio import api, expect_error, package_fixture


def verify(origin):
    assert re.fullmatch(r'http://127\.0\.0\.1:\d+', origin)
    source = api(origin, '/package-sources', dict(name='Provider recovery'))
    for package, feature in [('Orders.Request', 'PlaceOrder'), ('Orders.Left', 'StoreOrder'),
                             ('Orders.Right', 'StoreOrder'), ('Orders.Editor', 'DesignOrder')]:
        data = io.BytesIO(package_fixture(package))
        dependencies = [dict(featureId='StoreOrder'), dict(featureId='OptionalMetrics', optional=True)]
        manifest = dict(schemaVersion='1.0', package=dict(id=package, version='1.0.0'), features=[
            dict(id=package + '.Feature', displayName=feature,
                 compatibility=dict(runtimeKinds=['elsa.studio' if feature == 'DesignOrder' else 'elsa.server']),
                 extensions=dict(cshellsFeatureName=feature), dependencies=dependencies if feature == 'PlaceOrder' else [])])
        with zipfile.ZipFile(data, 'a') as archive:
            archive.writestr('elsa-package.json', json.dumps(manifest))
        api(origin, '/package-sources/' + source['id'] + '/packages', data.getvalue())
    subprocess.run(['node', str(Path(__file__).with_suffix('.cjs')), origin], check=True)
    verify_manifest_rules(origin)


def verify_manifest_rules(origin):
    source = api(origin, '/package-sources', dict(name='Manifest rules ' + uuid.uuid4().hex[:8]))
    package = 'Orders.Rules'
    data = io.BytesIO(package_fixture(package))
    server = dict(runtimeKinds=['elsa.server'])

    def feature(name, **options):
        return dict(id=package + '.' + name, extensions=dict(cshellsFeatureName='Order' + name), **options)

    link = dict(featureId=package + '.Shared')
    manifest = dict(schemaVersion='1.0', package=dict(id=package, version='1.0.0'),
                    compatibility=dict(runtimeKinds=['elsa.studio']), features=[
                        feature('Designer'), feature('Shared', compatibility=server),
                        feature('Main', compatibility=server, dependencies=[link]),
                        feature('Legacy', compatibility=server, conflicts=[link]),
                        feature('Future', compatibility=server, dependencies=[
                            dict(link, packageId=package, versionRange='[2.0.0,3.0.0)')])])
    with zipfile.ZipFile(data, 'a') as archive:
        archive.writestr('elsa-package.json', json.dumps(manifest))
    uploaded = api(origin, '/package-sources/' + source['id'] + '/packages', data.getvalue())
    inspection = dict(sourceId=source['id'], package=uploaded)
    assert 'OrderDesigner' not in {f['id'] for f in api(origin, '/discovery/inspect', inspection)['features']}
    all_hosts = api(origin, '/discovery/inspect', dict(inspection, allRuntimes=True))
    assert all_hosts['features'][0]['runtimeKinds'] == ['elsa.studio']
    review = api(origin, '/dependency-reviews', dict(sourceId=source['id'], platform='linux/amd64', packages=[uploaded]))
    inventory = api(origin, '/discovery?reviewId=' + review['id'])
    assert {'version', 'conflict'} <= {issue['kind'] for issue in inventory['issues']}
    route = '/capabilities/from-features'

    def selection(*names):
        return dict(id='orders-rules', title='Orders', version='1.0.0', existing=[],
                    drafts=[dict(id='orders.' + name.lower(), feature='Order' + name, title=name) for name in names],
                    reviewId=review['id'], graphSha256=inventory['graphSha256'])

    result = api(origin, route + '/preview', selection('Main'))
    assert any(f['id'] == 'OrderShared' for t in result['plan']['targets'] for f in t['closure'])
    for suffix in ['/preview', '']:
        expect_error(origin, route + suffix, selection('Main', 'Legacy'), 'Conflicts with OrderShared')
        expect_error(origin, route + suffix, selection('Future'), '[2.0.0,3.0.0)')
    print('Host compatibility, qualified references, conflicts and version checks passed through preview and save.')


if __name__ == '__main__':
    verify(sys.argv[1])
