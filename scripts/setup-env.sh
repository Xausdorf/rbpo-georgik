#!/usr/bin/env bash
# One local set per fresh Compose volume. Never replace keys on a running database.
set -euo pipefail
umask 077
set -C
if [[ -e .env ]]; then echo "Существующий .env оставлен без изменений."; exit 0; fi
command -v openssl >/dev/null
db=$(openssl rand -hex 24)
jwt=$(openssl rand -hex 48)
key=$(openssl rand -hex 48)
courier=$(openssl rand -hex 20)
dispatcher=$(openssl rand -hex 20)
cat > .env <<VARS
POSTGRES_PASSWORD=$db
JWT_SIGNING_KEY=$jwt
DELIVERY_KEY=$key
SEED_COURIER_EMAIL=courier@example.invalid
SEED_COURIER_PASSWORD=Aa1!$courier
SEED_DISPATCHER_EMAIL=dispatcher@example.invalid
SEED_DISPATCHER_PASSWORD=Aa1!$dispatcher
VARS
