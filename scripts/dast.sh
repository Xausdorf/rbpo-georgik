#!/usr/bin/env bash
# An ephemeral lab. No published ports, external targets, active scan or crawler.
set -euo pipefail
out="$PWD/reports"
mkdir -p "$out"
tmp=$(mktemp -d)
chmod 700 "$tmp"
net="getfast-$(openssl rand -hex 6)"
db="$net-db"
api="$net-api"
zap="$net-zap"
pg=postgres:17-alpine@sha256:69bacad2d537e24ac7f3e54cf875c3f0c2e8a985a40db3f63d27ab777748cd67
py=python:3.12-alpine@sha256:bc21b0346f531d55bcf3759f1f03df668fa0f0ba6bb1f5fa50f395f9dd680ea7
scanner=ghcr.io/zaproxy/zaproxy:stable@sha256:d0fa70b1d435b883ed66ab97f8b50a5406dc75e9fbaeef80a8884293c8f9437c
image=$(cat "$out/image-id.txt")
cleanup() {
  docker rm -fv "$zap" "$api" "$db" >/dev/null 2>&1 || true
  docker network rm "$net" >/dev/null 2>&1 || true
  rm -rf "$tmp"
}
trap cleanup EXIT
for img in "$pg" "$py" "$scanner"; do
  docker pull "$img" >/dev/null
  docker image inspect "$img" --format '{{json .RepoDigests}}'
done > "$out/stand.txt"
docker network create --internal "$net" >/dev/null
export POSTGRES_PASSWORD=$(openssl rand -hex 24)
export Seed__CourierPassword="Aa1!$(openssl rand -hex 20)"
export Seed__DispatcherPassword="Aa1!$(openssl rand -hex 20)"
export Delivery__Key=$(openssl rand -hex 32)
export Jwt__SigningKey=$(openssl rand -hex 32)
export ConnectionStrings__DefaultConnection="Host=db;Database=getfast;Username=postgres;Password=$POSTGRES_PASSWORD"
docker run -d --name "$db" --network "$net" --network-alias db -e POSTGRES_PASSWORD \
  -e POSTGRES_DB=getfast "$pg" >/dev/null
for i in {1..60}; do
  if docker exec "$db" pg_isready -h 127.0.0.1 -U postgres -d getfast >/dev/null; then break; fi
  sleep 1
done
docker run -d --name "$api" --network "$net" --cap-drop=ALL --security-opt=no-new-privileges:true -e ASPNETCORE_ENVIRONMENT=Development \
  -e ConnectionStrings__DefaultConnection -e Jwt__SigningKey -e Delivery__Key \
  -e Seed__CourierEmail=courier@example.invalid -e Seed__CourierPassword \
  -e Seed__DispatcherEmail=dispatcher@example.invalid -e Seed__DispatcherPassword "$image" >/dev/null
# ZAP and the client share the API container's loopback interface.
docker run -d --name "$zap" --network "container:$api" "$scanner" zap.sh -daemon \
  -host 127.0.0.1 -port 8090 -config api.disablekey=true -config autoupdate.checkOnStart=false >/dev/null
docker run --rm --network "container:$api" -e Seed__CourierPassword -e Seed__DispatcherPassword \
  -v "$PWD/scripts/dast.py:/dast.py:ro" -v "$tmp:/private" "$py" python /dast.py > "$out/dast.json"
python3 scripts/image-context.py "$api" > "$out/image-context.json"
docker logs "$api" > "$tmp/log" 2>&1
docker exec "$db" pg_dump -U postgres --data-only -d getfast > "$tmp/data"
python3 - "$tmp" "$out" <<'PY'
from pathlib import Path
import json,re,sys
temp,out=map(Path,sys.argv[1:])
codes=json.loads((temp/'codes').read_text())
assert len(codes)==2 and len(set(codes))==2
def count(path):
    data=path.read_text()
    return sum(len(re.findall(r'(?<![0-9a-zA-Z])'+code+r'(?![0-9a-zA-Z])',data)) for code in codes)
sms=(temp/'log').read_text().count('SMS stub:')
checks={'issued_values':len(codes), 'sms_status_messages':sms,
        'log_hits':count(temp/'log'), 'db_dump_hits':count(temp/'data')}
(out/'code-check.json').write_text(json.dumps(checks,indent=2)+'\n')
assert sms>0 and checks['log_hits']==checks['db_dump_hits']==0
PY
