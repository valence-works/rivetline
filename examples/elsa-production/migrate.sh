#!/usr/bin/env bash
# Applies the migrations of an image: ELSA_EF_CONNECTION="Host=…;Database=…;Username=…;Password=…" bash migrate.sh IMAGE
set -euo pipefail

# The engine needs a run of its own, because it can have a separate database.
docker run --rm --env ELSA_EF_CONNECTION --entrypoint sh "$1" -ec '
  apply="dotnet-elsa persistence apply --host /app --provider PostgreSql --restore"
  $apply --all
  $apply --modules Engine'
