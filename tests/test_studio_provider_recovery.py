"""Opt-in browser proof on a disposable local Studio with the Elsa 4 Package catalog installed."""
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import zipfile

from test_studio import api, package_fixture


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


if __name__ == '__main__':
    verify(sys.argv[1])
