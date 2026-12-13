"""Passive checks for the disposable GetFast image. Never persist credentials or bodies."""
import http.client
import json
import os
from pathlib import Path
import re
import secrets
import time

TARGET = "http://127.0.0.1:8080"
rows, codes, tokens = [], [], {}
report = {"target": TARGET, "mode": "passive", "requests": rows, "complete": False}


def zap(path):
    conn = http.client.HTTPConnection("127.0.0.1", 8090, timeout=10)
    conn.request("GET", "/JSON/" + path)
    result = conn.getresponse()
    assert result.status == 200
    return json.loads(result.read())


def request(role, path, status, payload=None):
    method = "GET" if payload is None else "POST"
    headers = {"Host": "127.0.0.1:8080", "Content-Type": "application/json"}
    if role in tokens:
        headers["Authorization"] = "Bearer " + tokens[role]
    conn = http.client.HTTPConnection("127.0.0.1", 8090, timeout=20)
    conn.request(method, TARGET + path, json.dumps(payload) if payload is not None else None, headers)
    response = conn.getresponse()
    body = response.read().decode()
    pattern = re.sub(r"[0-9a-f-]{36}", "{id}", path)
    pattern = re.sub(r"/track/[A-F0-9]{32}", "/track/{number}", pattern)
    row = dict(actor=role, method=method, path=pattern, http=response.status, expected=status,
               nosniff=response.getheader("X-Content-Type-Options") == "nosniff",
               no_store="no-store" in (response.getheader("Cache-Control") or ""))
    rows.append(row)
    assert response.status == status, (role, method, pattern, response.status)
    assert row["no_store"] and row["nosniff"]
    result = json.loads(body) if body else {}
    if role == "owner" and (path.endswith("/code") or (path == "/shipments" and status == 201)):
        codes.append(result["code"])
    else:
        row["code_absent"] = all(('"' + code + '"') not in body for code in codes)
        assert row["code_absent"] and '"codeMac"' not in body
    return result


def alerts():
    for _ in range(60):
        if int(zap("pscan/view/recordsToScan/")["recordsToScan"]) == 0:
            time.sleep(1)
            if int(zap("pscan/view/recordsToScan/")["recordsToScan"]) == 0:
                break
        time.sleep(1)
    else:
        raise RuntimeError("Passive queue did not drain")
    return zap("alert/view/alertsSummary/?baseurl=" + TARGET)["alertsSummary"]


def run():
    for _ in range(120):
        try:
            report["zap"] = zap("core/view/version/")["version"]
            break
        except (OSError, http.client.HTTPException):
            time.sleep(1)
    else:
        raise RuntimeError("ZAP failed to start")
    request("anonymous", "/health", 200)
    request("anonymous", "/dispatch/shipments", 401)
    request("anonymous", "/courier/tasks", 401)
    request("anonymous", "/shipments/my", 401)
    report["anonymous_alerts"] = alerts()
    for role, name in (("owner", "Sender"), ("other", "Sender"),
                       ("courier", "Courier"), ("dispatcher", "Dispatcher")):
        password = ("Aa1!" + secrets.token_hex(18) if name == "Sender"
                    else os.environ["Seed__" + name + "Password"])
        credentials = dict(email=role + "@example.invalid", password=password)
        if name == "Sender":
            request("anonymous", "/auth/register", 201, credentials)
        tokens[role] = request("anonymous", "/auth/login", 200, credentials)["accessToken"]
    request("owner", "/shipments/my", 200)
    request("dispatcher", "/dispatch/shipments", 200)
    courier = request("dispatcher", "/dispatch/couriers", 200)[0]["id"]
    request("courier", "/courier/tasks", 200)
    form = dict(pickup="demo", recipient="demo", address="test", phone="00000001234",
                weight=2, zone=1, dimensions="2x2x2", declaredValue=100)
    item = request("owner", "/shipments", 201, form)
    sid = item["id"]
    card = "/shipments/" + sid
    task = "/courier/tasks/" + sid
    assign = "/dispatch" + card + "/assign"
    track = "/track/" + item["tracking"]
    request("anonymous", card, 401)
    request("owner", card, 200)
    request("other", card, 404)
    request("other", card + "/code", 404, {})
    request("owner", card + "/code", 200, {})
    request("courier", task, 404)
    request("owner", assign, 403, {"courierId": courier})
    request("dispatcher", assign, 204, {"courierId": courier})
    request("courier", task, 200)
    request("courier", task + "/pickup", 204, {})
    request("courier", task, 404)
    request("dispatcher", assign, 204, {"courierId": courier})
    request("courier", task, 200)
    request("dispatcher", "/dispatch/shipments", 200)
    request("courier", task + "/deliver", 400, {"code": codes[0]})
    request("courier", task + "/deliver", 204, {"code": codes[1]})
    request("courier", task, 404)
    request("dispatcher", "/dispatch" + card + "/events", 200)
    public = request("anonymous", track, 200)
    assert set(public) == {"status", "expected", "attempts"} and public["status"] == "Delivered"
    report["public_fields"] = sorted(public)
    report["cumulative_alerts"] = alerts()
    # Preserve rule IDs and paths, discard payloads, headers and evidence containing test credentials.
    items = zap("alert/view/alerts/?baseurl=" + TARGET + "&start=0&count=1000")["alerts"]
    report["alerts"] = []
    for item in items:
        route = item["url"].removeprefix(TARGET).split("?")[0]
        route = re.sub(r"[0-9a-f-]{36}", "{id}", route)
        route = re.sub(r"/track/[A-F0-9]{32}", "/track/{number}", route)
        report["alerts"].append(dict(rule=item["pluginId"], name=item["alert"], risk=item["risk"], path=route))
    report["proxied"] = int(zap("core/view/numberOfMessages/?baseurl=" + TARGET)["numberOfMessages"])
    assert report["proxied"] >= len(rows)
    Path("/private/codes").write_text(json.dumps(codes))
    report["complete"] = True


try:
    run()
finally:
    print(json.dumps(report, indent=2))
