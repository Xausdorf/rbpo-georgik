#!/usr/bin/env bash
# Один набор ключей на новый том Compose. При повторном запуске сохраняем прежние значения.
set -euo pipefail
umask 077
set -C
command -v openssl >/dev/null
if [[ -e .env ]]; then
  if [[ ! -f .env || -L .env ]]; then echo "Проверьте тип файла .env." >&2; exit 1; fi
  if ! grep -Eq '^[[:space:]]*(export[[:space:]]+)?SEED_ADMIN_(EMAIL|PASSWORD)[[:space:]]*=' .env; then
    admin=$(openssl rand -hex 20)
    chmod 600 .env
    printf '\nSEED_ADMIN_EMAIL=admin@example.invalid\nSEED_ADMIN_PASSWORD=Aa1!%s\n' "$admin" >> .env
    echo "Добавлены реквизиты администратора. Остальные настройки сохранены."
  elif ! grep -Eq '^SEED_ADMIN_EMAIL=.+' .env || ! grep -Eq '^SEED_ADMIN_PASSWORD=.+' .env; then
    echo "Проверьте SEED_ADMIN_EMAIL и SEED_ADMIN_PASSWORD в .env. Файл оставлен без изменений." >&2
    exit 1
  else
    echo "Файл .env уже есть. Сохраняем его настройки."
  fi
  exit 0
fi
db=$(openssl rand -hex 24)
jwt=$(openssl rand -hex 48)
key=$(openssl rand -hex 48)
admin=$(openssl rand -hex 20)
courier=$(openssl rand -hex 20)
dispatcher=$(openssl rand -hex 20)
cat > .env <<VARS
POSTGRES_PASSWORD=$db
JWT_SIGNING_KEY=$jwt
DELIVERY_KEY=$key
SEED_ADMIN_EMAIL=admin@example.invalid
SEED_ADMIN_PASSWORD=Aa1!$admin
SEED_COURIER_EMAIL=courier@example.invalid
SEED_COURIER_PASSWORD=Aa1!$courier
SEED_DISPATCHER_EMAIL=dispatcher@example.invalid
SEED_DISPATCHER_PASSWORD=Aa1!$dispatcher
VARS
