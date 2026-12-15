#!/usr/bin/env bash
# Запускайте из корня репозитория на отдельной машине с Linux.
set -euo pipefail
out="$PWD/reports"
if [[ -d "$out" && -n $(ls -A "$out") ]]; then
  echo "Сначала перенесите старые отчёты из reports или откройте чистую копию проекта." >&2
  exit 1
fi
mkdir -p "$out"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
fail=0
run() {
  local name=$1 rc=0
  shift
  "$@" || rc=$?
  printf '%s %s\n' "$name" "$rc" | tee -a "$out/status.txt"
  if ((rc)); then fail=1; fi
}
: > "$out/status.txt"
git rev-parse HEAD > "$out/commit.txt"
git status --porcelain --untracked-files=normal > "$out/tree.txt"
dotnet --info | sed "s|$HOME/|~/|g" > "$out/sdk.txt"
dotnet restore GetFast.sln --locked-mode
run sast dotnet build src/GetFast.Api -c Release --no-restore -t:Rebuild \
  -p:EnableNETAnalyzers=true -p:AnalysisModeSecurity=All "-p:ErrorLog=$out/sast.sarif"
run tests dotnet test GetFast.sln -c Release --no-restore --results-directory "$tmp" --logger 'trx;LogFileName=tests.trx'
# В выводе тестов могут остаться параметры подключения и временные данные.
if [[ -f "$tmp/tests.trx" ]]; then
  python3 - "$tmp/tests.trx" "$out/tests.trx" <<'PY'
import sys, xml.etree.ElementTree as ET
t = ET.parse(sys.argv[1])
for node in t.iter():
    for child in list(node):
        if child.tag.endswith('}Output'):
            node.remove(child)
t.write(sys.argv[2], encoding="utf-8", xml_declaration=True)
PY
fi
audit() { dotnet list GetFast.sln package --vulnerable --include-transitive --no-restore --format json > "$out/sca.json"; }
run sca audit
dotnet list GetFast.sln package --include-transitive --no-restore --format json > "$out/dependencies.json"
leaks=ghcr.io/gitleaks/gitleaks:v8.30.1@sha256:c00b6bd0aeb3071cbcb79009cb16a60dd9e0a7c60e2be9ab65d25e6bc8abbb7f
trivy=aquasec/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36
run secrets docker run --rm -v "$PWD:/repo:ro" -v "$out:/reports" "$leaks" git /repo \
  --log-opts=HEAD --redact=100 --report-format=json --report-path=/reports/secrets.json --exit-code=0
run build docker build --iidfile "$tmp/image" -t getfast:candidate .
if [[ -s "$tmp/image" ]]; then
  docker image inspect getfast:candidate --format '{{.Id}}' > "$out/image-id.txt"
  run dast bash scripts/dast.sh
  docker save getfast:candidate -o "$tmp/app.tar"
  # Docker с хранилищем containerd выдаёт digest манифеста, Trivy может записать digest конфигурации.
  digest=$(cat "$out/image-id.txt")
  python3 - "$tmp/app.tar" "$digest" "$out" <<'PY'
import hashlib, json, pathlib, sys, tarfile
with tarfile.open(sys.argv[1]) as archive:
    try:
        blob = archive.extractfile("blobs/sha256/" + sys.argv[2].split(":")[1]).read()
    except KeyError:
        pass  # Классическое хранилище Docker без OCI blobs.
    else:
        if "config" in json.loads(blob) and "layers" in json.loads(blob):
            assert "sha256:" + hashlib.sha256(blob).hexdigest() == sys.argv[2]
            pathlib.Path(sys.argv[3], "manifest.oci.json").write_bytes(blob)
PY
  cache_args=()
  if [[ -n ${GETFAST_TRIVY_CACHE:-} ]]; then
    cache_args=(-v "$GETFAST_TRIVY_CACHE:/root/.cache/trivy")
  fi
  scan() {
    docker run --rm -v "$tmp:/input:ro" -v "$out:/reports" "${cache_args[@]}" \
      "$trivy" image --timeout 25m --input /input/app.tar --quiet "$@"
  }
  run sbom scan --format cyclonedx --output /reports/sbom.cdx.json
  run image scan --scanners vuln --format json --output /reports/image.json
fi
for img in "$leaks" "$trivy"; do docker image inspect "$img" --format '{{json .RepoDigests}}'; done > "$out/tools.txt"
exit "$fail"
