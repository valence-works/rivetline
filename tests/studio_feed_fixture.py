"""A small HTTPS NuGet v3 fixture for Studio lookups and authenticated downloads."""

import base64
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import ssl
from urllib.parse import urlsplit
from zipfile import ZipFile


PACKAGE = "Nuplane.ImageBuilder.Examples.Hello"
VERSION = "0.1.0-preview.2"
ROOT = "https://feed-fixture:8443"
EXPECTED = "Basic " + base64.b64encode(b"studio-fixture:fixture-read-token").decode()
ARCHIVE = Path("/fixture/folder/team") / f"{PACKAGE}.{VERSION}.nupkg"


class Fixture(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def reply(self, body, content_type="application/json"):
        if isinstance(body, dict):
            body = json.dumps(body).encode()
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(body)

    def do_GET(self):
        path = urlsplit(self.path).path
        prefix, _, resource = path.lstrip("/").partition("/")
        if prefix == "private" and self.headers.get("Authorization") != EXPECTED:
            self.send_response(401)
            self.send_header("WWW-Authenticate", 'Basic realm="Studio feed fixture"')
            self.send_header("Content-Length", "0")
            self.end_headers()
            return
        if prefix not in ("private", "public"):
            self.send_error(404)
            return
        if resource == "index.json":
            search_types = ("SearchQueryService", "SearchQueryService/3.0.0-beta", "SearchQueryService/3.0.0-rc", "SearchQueryService/3.5.0")
            self.reply({"version": "3.0.0", "resources": [
                *({"@id": f"{ROOT}/{prefix}/search", "@type": kind} for kind in search_types),
                {"@id": f"{ROOT}/{prefix}/flat/", "@type": "PackageBaseAddress/3.0.0"},
            ]})
        elif resource == "search":
            registration = f"{ROOT}/{prefix}/registration/{PACKAGE.lower()}"
            self.reply({"totalHits": 1, "data": [{
                "@id": f"{registration}/index.json", "@type": "Package",
                "id": PACKAGE, "version": VERSION, "description": "Hello demo",
                "totalDownloads": 1, "registration": f"{registration}/index.json",
                "versions": [{"version": VERSION, "downloads": 1, "@id": f"{registration}/{VERSION}.json"}],
            }]})
        elif resource == f"flat/{PACKAGE.lower()}/index.json":
            self.reply({"versions": [VERSION]})
        elif resource == f"flat/{PACKAGE.lower()}/{VERSION}/{PACKAGE.lower()}.{VERSION}.nupkg":
            self.reply(ARCHIVE.read_bytes(), "application/octet-stream")
        elif resource.startswith("flat/"):
            _, package, *rest = resource.split("/")
            graph = Path("/fixture/graph") / prefix
            names = {path.name.rsplit(".1.0.0.nupkg", 1)[0]: path for path in graph.glob("*.nupkg")}
            archive = names.get(package)
            if archive is None:
                self.send_error(404)
            elif rest == ["index.json"]:
                self.reply({"versions": ["1.0.0"]})
            elif rest == ["1.0.0", archive.name]:
                self.reply(archive.read_bytes(), "application/octet-stream")
            elif rest == ["1.0.0", package + ".nuspec"]:
                with ZipFile(archive) as nupkg:
                    self.reply(nupkg.read(next(name for name in nupkg.namelist() if name.endswith('.nuspec'))), "application/xml")
            else:
                self.send_error(404)
        else:
            self.send_error(404)

    do_HEAD = do_GET


if __name__ == "__main__":
    os.chdir("/fixture")
    server = ThreadingHTTPServer(("0.0.0.0", 8443), Fixture)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain("cert.pem", "key.pem")
    server.socket = tls.wrap_socket(server.socket, server_side=True)
    server.serve_forever()
