#!/usr/bin/env bash
set -euo pipefail

fixture="$1"
mkdir -p "$fixture/folder/team"
dotnet restore examples/StudioHello --locked-mode
dotnet pack examples/StudioHello -c Release --no-restore -o "$fixture/folder/team"
python3 - "$fixture" <<'PY'
from pathlib import Path
import sys
from zipfile import ZipFile

root = Path(sys.argv[1]) / 'graph'

def package(feed, id, dependency=''):
    dest = root / feed
    dest.mkdir(parents=True, exist_ok=True)
    with ZipFile(dest / f'{id.lower()}.1.0.0.nupkg', 'w') as archive:
        archive.writestr(f'{id}.nuspec', f'''<?xml version="1.0"?>
            <package><metadata><id>{id}</id><version>1.0.0</version><authors>Fixture</authors>
            <description>Studio dependency resolution fixture for {feed}.</description>{dependency}</metadata></package>''')
        archive.writestr('lib/net10.0/_._', '')

def depends(id):
    return f'<dependencies><group targetFramework="net10.0"><dependency id="{id}" version="[1.0.0]" /></group></dependencies>'

package('private', 'Rivetline.Fixture.Private', depends('Rivetline.Public.Shared'))
package('public', 'Rivetline.Fixture.Private')  # Same identity, different bytes. Must never be selected.
package('public', 'Rivetline.Fixture.Unavailable')  # Available only on the wrong source.
package('public', 'Rivetline.Public.Shared', depends('Rivetline.Public.Leaf'))
package('public', 'Rivetline.Public.Leaf')
package('private', 'Rivetline.Fixture.RequiresPrivate', depends('Rivetline.Fixture.Unavailable'))
for index in range(1, 46):
    package('public', f'Rivetline.Browse.Item{index:02}')
PY
dotnet restore tests/StudioStartupFeature --locked-mode
dotnet pack tests/StudioStartupFeature -c Release --no-restore -o "$fixture/graph/private"
mv "$fixture/graph/private/Rivetline.Studio.StartupFeature.1.0.0.nupkg" \
   "$fixture/graph/private/rivetline.studio.startupfeature.1.0.0.nupkg"
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj '/CN=feed-fixture' \
    -addext 'subjectAltName=DNS:feed-fixture' -keyout "$fixture/key.pem" -out "$fixture/cert.pem"
if [[ -f /etc/ssl/certs/ca-certificates.crt ]]; then
    cat /etc/ssl/certs/ca-certificates.crt "$fixture/cert.pem" > "$fixture/ca-bundle.pem"
else
    cat /etc/ssl/cert.pem "$fixture/cert.pem" > "$fixture/ca-bundle.pem"
fi
