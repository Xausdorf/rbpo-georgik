"""Проверка SR-07 на хосте. Клиент внутри стенда не получает доступ к Docker."""
import hashlib
import io
import json
import tarfile
from pathlib import Path
import re
import subprocess
import sys

# Этап, число выданных значений и число посылок, у которых в БД остаётся HMAC.
STAGES = (("created", 1, 1), ("reissued", 2, 1), ("four_errors", 2, 1),
          ("delivered", 2, 0), ("rescheduled", 3, 1), ("blocked", 3, 1), ("returned", 3, 0))


def matches(text, codes):
    return sum(len(re.findall(r"(?<![0-9A-Za-z])" + code + r"(?![0-9A-Za-z])", text))
               for code in set(codes))


def inspect_stage(api, db, stage, codes):
    def docker(*args):
        return subprocess.check_output(["docker", *args], text=True, timeout=40, stderr=subprocess.STDOUT)

    macs = docker("exec", db, "psql", "-U", "postgres", "-d", "getfast", "-Atc",
                  'SELECT count(*) FROM "Shipments" WHERE octet_length("CodeMac") = 32')
    data = docker("exec", db, "pg_dump", "-U", "postgres", "--data-only", "-d", "getfast")
    logs = docker("logs", api)
    if 'COPY public."Shipments"' not in data or "SMS stub:" not in logs:
        raise RuntimeError("Дамп или журнал не содержит контрольных записей")
    return dict(stage=stage, issued_values=len(codes), stored_macs=int(macs),
                db_dump_hits=matches(data, codes), log_hits=matches(logs, codes),
                sms_status_messages=logs.count("SMS stub:"))


def run(api, db, private, out, image):
    cmd = ["docker", "run", "--rm", "-i", "--network", "container:" + api,
           "-e", "Seed__AdminPassword", "-e", "Seed__CourierPassword", "-e", "Seed__DispatcherPassword",
           "-v", str(Path("scripts/dast.py").resolve()) + ":/dast.py:ro",
           "-v", private + ":/private", image, "python", "/dast.py"]
    stages = []
    summary = {"complete": False, "checks": stages}
    report = Path(out, "code-check.json")
    report.write_text(json.dumps(summary, indent=2) + "\n")
    with subprocess.Popen(cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as client:
        for stage, count, macs in STAGES:
            if client.stdout.readline().strip() != "CHECK " + stage:
                raise RuntimeError("Клиент не дошёл до этапа " + stage)
            codes = json.loads(Path(private, "codes").read_text())
            if len(codes) != count or not all(re.fullmatch(r"[0-9]{6}", code) for code in codes):
                raise RuntimeError("Нет ожидаемых контрольных значений")
            check = inspect_stage(api, db, stage, codes)
            stages.append(check)
            report.write_text(json.dumps(summary, indent=2) + "\n")
            if check["stored_macs"] != macs or check["db_dump_hits"] or check["log_hits"]:
                raise RuntimeError("Проверка SR-07 не прошла на этапе " + stage)
            print("ok", file=client.stdin, flush=True)
        invite = re.fullmatch(r"INVITE ([0-9a-f-]{36})", client.stdout.readline().strip())
        if not invite:
            raise RuntimeError("Клиент не дошёл до проверки приглашения")
        archive = subprocess.check_output(["docker", "cp", api + ":/tmp/getfast-" + invite[1] + ".invite", "-"])
        with tarfile.open(fileobj=io.BytesIO(archive)) as files:
            member, = files.getmembers()
            token = files.extractfile(member).read()
            if member.mode & 0o077 or not re.fullmatch(rb"[A-F0-9]{64}", token):
                raise RuntimeError("Неверные права или формат приглашения")
        dump = subprocess.check_output(["docker", "exec", db, "pg_dump", "-U", "postgres", "--data-only", "-d", "getfast"])
        if token in dump or hashlib.sha256(token).hexdigest().upper().encode() not in dump:
            raise RuntimeError("База должна содержать только хеш приглашения")
        print(token.decode(), file=client.stdin, flush=True)
        result = json.load(client.stdout)
        if token in subprocess.check_output(["docker", "logs", api], stderr=subprocess.STDOUT):
            raise RuntimeError("Секрет приглашения попал в журнал")
        result["invite"] = dict(private_file=True, hash_in_db=True, plaintext_in_dump=False, plaintext_in_log=False)
        if client.wait() != 0 or not result["complete"]:
            raise RuntimeError("DAST не завершился")
        Path(out, "dast.json").write_text(json.dumps(result, indent=2) + "\n")
    summary.update(complete=True, issued_values=count, log_hits=0, db_dump_hits=0,
                   sms_status_messages=stages[-1]["sms_status_messages"])
    report.write_text(json.dumps(summary, indent=2) + "\n")


if __name__ == "__main__":
    run(*sys.argv[1:])
