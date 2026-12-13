"""Проверяем права контейнера и флаги SUID/SGID, не запуская файлы из образа."""
import json
import subprocess
import sys
import tarfile

name = sys.argv[1]
spec = json.loads(subprocess.check_output(["docker", "inspect", name]))[0]
result = {
    "image": spec["Image"],
    "user": spec["Config"]["User"],
    "cap_drop": spec["HostConfig"]["CapDrop"],
    "security_opt": spec["HostConfig"]["SecurityOpt"],
    "ports": spec["HostConfig"]["PortBindings"] or {},
    "privileged": spec["HostConfig"]["Privileged"],
    "setid_files": [],
}
with subprocess.Popen(["docker", "export", name], stdout=subprocess.PIPE) as export:
    with tarfile.open(fileobj=export.stdout, mode="r|") as files:
        for entry in files:
            if entry.isfile() and entry.mode & 0o6000:
                result["setid_files"].append({"file": entry.name, "mode": oct(entry.mode)})
    if export.wait():
        raise RuntimeError("Не удалось экспортировать контейнер.")
print(json.dumps(result, indent=2))
assert result["user"].split(":")[0] not in ("", "0", "root")
assert "ALL" in result["cap_drop"] and not result["privileged"] and not result["ports"]
assert any(v in ("no-new-privileges", "no-new-privileges:true") for v in result["security_opt"])
