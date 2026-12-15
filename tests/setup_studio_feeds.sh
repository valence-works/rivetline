#!/usr/bin/env bash
set -euo pipefail

fixture="$1"
mkdir -p "$fixture/folder/team"
dotnet restore examples/StudioHello --locked-mode
dotnet pack examples/StudioHello -c Release --no-restore -o "$fixture/folder/team"
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj '/CN=feed-fixture' \
    -addext 'subjectAltName=DNS:feed-fixture' -keyout "$fixture/key.pem" -out "$fixture/cert.pem"
if [[ -f /etc/ssl/certs/ca-certificates.crt ]]; then
    cat /etc/ssl/certs/ca-certificates.crt "$fixture/cert.pem" > "$fixture/ca-bundle.pem"
else
    cat /etc/ssl/cert.pem "$fixture/cert.pem" > "$fixture/ca-bundle.pem"
fi
