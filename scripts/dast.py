"""Пассивная проверка одноразового стенда. В отчёт попадают только обезличенные результаты."""
from datetime import datetime, timedelta, timezone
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
    if role == "owner" and ((path.endswith("/code") and status == 200) or
                            (path == "/shipments" and status == 201)):
        assert re.fullmatch(r"[0-9]{6}", result["code"])
        codes.append(result["code"])
    else:
        row["code_absent"] = not any(
            re.search(r"(?<![0-9A-Za-z])" + code + r"(?![0-9A-Za-z])", body) for code in codes)
        assert row["code_absent"] and '"codeMac"' not in body and '"code":' not in body
    return result


def checkpoint(stage):
    # Следующий запрос ждёт, пока хост проверит БД и журнал именно в этом состоянии.
    Path("/private/codes").write_text(json.dumps(codes))
    print("CHECK " + stage, flush=True)
    if input() != "ok":
        raise RuntimeError("Проверка кода не завершилась")


def alerts():
    for _ in range(60):
        if int(zap("pscan/view/recordsToScan/")["recordsToScan"]) == 0:
            time.sleep(1)
            if int(zap("pscan/view/recordsToScan/")["recordsToScan"]) == 0:
                break
        time.sleep(1)
    else:
        raise RuntimeError("ZAP не успел обработать очередь")
    return zap("alert/view/alertsSummary/?baseurl=" + TARGET)["alertsSummary"]


def run():
    for _ in range(120):
        try:
            report["zap"] = zap("core/view/version/")["version"]
            break
        except (OSError, http.client.HTTPException):
            time.sleep(1)
    else:
        raise RuntimeError("ZAP не запустился")
    request("anonymous", "/health", 200)
    request("anonymous", "/admin/users", 401)
    request("anonymous", "/dispatch/shipments", 401)
    request("anonymous", "/courier/tasks", 401)
    request("anonymous", "/shipments/my", 401)
    report["anonymous_alerts"] = alerts()
    for role, name in (("owner", "Sender"), ("other", "Sender"),
                       ("courier", "Courier"), ("dispatcher", "Dispatcher"), ("admin", "Admin")):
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
    checkpoint("created")
    request("anonymous", card, 401)
    request("owner", card, 200)
    request("other", card, 404)
    request("other", card + "/code", 404, {})
    request("owner", card + "/code", 200, {})
    assert codes[0] != codes[1]
    checkpoint("reissued")
    request("owner", card, 200)
    request("owner", card + "/events", 200)
    request("courier", task, 404)
    request("owner", assign, 403, {"courierId": courier})
    request("dispatcher", assign, 204, {"courierId": courier})
    request("courier", task, 200)
    request("courier", task + "/pickup", 204, {})
    request("courier", task, 404)
    request("dispatcher", assign, 204, {"courierId": courier})
    request("courier", task, 200)
    request("dispatcher", "/dispatch/shipments", 200)
    for _ in range(4):
        request("courier", task + "/deliver", 400, {"code": codes[0]})
    request("anonymous", track, 200)
    request("dispatcher", "/dispatch" + card + "/events", 200)
    checkpoint("four_errors")
    request("courier", task + "/deliver", 204, {"code": codes[1]})
    request("courier", task, 404)
    request("dispatcher", "/dispatch" + card + "/events", 200)
    public = request("anonymous", track, 200)
    assert set(public) == {"status", "expected", "attempts"} and public["status"] == "Delivered"
    report["public_fields"] = sorted(public)
    checkpoint("delivered")

    # Вторая посылка проходит перенос, блокировку и возврат.
    parcel = request("owner", "/shipments", 201, form)
    task = "/courier/tasks/" + parcel["id"]
    dispatch = "/dispatch/shipments/" + parcel["id"]
    track = "/track/" + parcel["tracking"]
    order = {"courierId": courier}
    request("dispatcher", dispatch + "/assign", 204, order)
    request("courier", task + "/pickup", 204, {})
    request("dispatcher", dispatch + "/assign", 204, order)
    request("courier", task + "/failed", 204, {"reason": "Absent"})
    day = datetime.now(timezone.utc).date() + timedelta(days=3)
    request("anonymous", track + "/reschedule", 204, {"lastFour": "1234", "expected": day.isoformat()})
    assert request("anonymous", track, 200)["expected"] == day.isoformat()
    checkpoint("rescheduled")
    request("dispatcher", dispatch + "/assign", 204, order)
    wrong = "654321" if codes[2] == "123456" else "123456"
    for _ in range(5):
        request("courier", task + "/deliver", 400, {"code": wrong})
    request("courier", task + "/deliver", 409, {"code": codes[2]})
    request("owner", "/shipments/" + parcel["id"] + "/code", 409, {})
    events = request("dispatcher", dispatch + "/events", 200)
    assert events[-1]["action"] == "Blocked"
    request("courier", "/courier/tasks", 200)
    request("dispatcher", "/dispatch/shipments", 200)
    request("anonymous", track, 200)
    checkpoint("blocked")
    request("courier", task + "/failed", 204, {"reason": "Blocked"})
    request("dispatcher", dispatch + "/return", 204, dict(order, reason="Blocked"))
    request("courier", task, 200)
    request("courier", task + "/return", 204, {})
    request("courier", task, 404)
    request("dispatcher", dispatch + "/events", 200)
    assert request("anonymous", track, 200)["status"] == "Returned"
    checkpoint("returned")

    # Приглашение получает только тестовый сотрудник через отдельный канал.
    for role in ("owner", "courier", "dispatcher"):
        request(role, "/admin/users", 403)
    request("admin", assign, 403, order)
    request("admin", "/shipments/" + sid + "/code", 403, {})
    request("admin", "/courier/tasks", 403)
    employee = {"email": "new@example.invalid"}
    invitation = request("admin", "/admin/couriers", 201, employee)
    assert set(invitation) == {"id", "role", "status", "expiresUtc"}
    print("INVITE " + invitation["id"], flush=True)
    employee["password"] = "Aa1!" + secrets.token_hex(18)
    activation = dict(userId=invitation["id"], token=input(), password=employee["password"])
    request("anonymous", "/auth/activate", 204, activation)
    request("anonymous", "/auth/activate", 400, activation)
    tokens["replacement"] = request("anonymous", "/auth/login", 200, employee)["accessToken"]
    complaint = request("dispatcher", "/dispatch/cases", 201, dict(
        subjectId=courier, shipmentId=sid, category="DeliveryDisputed", description="Check delivery"))
    case = "/admin/cases/" + complaint["id"]
    request("admin", case + "/events", 404)
    request("admin", case + "/take", 204, {})
    details = request("admin", case, 200)
    history = request("admin", case + "/events", 200)
    assert history[-1]["newStatus"] == "Delivered"
    assert all(not {"address", "phone", "recipient", "tracking"}.intersection(e) for e in history)
    user = "/admin/users/" + courier
    version = request("admin", user, 200)["accessVersion"]
    suspended = request("admin", user + "/suspend", 200, dict(
        expectedVersion=version, reason="Investigation", caseId=complaint["id"]))
    request("courier", "/courier/tasks", 401)
    assert courier not in [r["id"] for r in request("dispatcher", "/dispatch/couriers", 200)]
    request("admin", user + "/reinstate", 204, dict(
        expectedVersion=suspended["accessVersion"], reason="InvestigationClosed", caseId=complaint["id"]))
    request("courier", "/courier/tasks", 401)
    request("admin", case + "/resolve", 204, dict(
        expectedVersion=details["version"], decision="NoViolation", conclusion="Checked history"))
    audit = request("admin", "/admin/audit?caseId=" + complaint["id"], 200)
    assert {"CaseResolved", "Suspended", "Reinstated", "ShipmentHistoryViewed"} <= {e["action"] for e in audit}
    assert request("dispatcher", "/dispatch/cases/" + complaint["id"], 200)["status"] == "Resolved"
    request("admin", "/admin/users/" + invitation["id"] + "/revoke-sessions", 204, {"expectedVersion": 2})
    request("replacement", "/courier/tasks", 401)
    report["cumulative_alerts"] = alerts()
    # Убираем тела, заголовки и параметры пути. Оставляем номер правила и маршрут.
    items = zap("alert/view/alerts/?baseurl=" + TARGET + "&start=0&count=1000")["alerts"]
    report["alerts"] = []
    for item in items:
        route = item["url"].removeprefix(TARGET).split("?")[0]
        route = re.sub(r"[0-9a-f-]{36}", "{id}", route)
        route = re.sub(r"/track/[A-F0-9]{32}", "/track/{number}", route)
        report["alerts"].append(dict(rule=item["pluginId"], name=item["alert"], risk=item["risk"], path=route))
    report["proxied"] = int(zap("core/view/numberOfMessages/?baseurl=" + TARGET)["numberOfMessages"])
    assert report["proxied"] >= len(rows)
    report["complete"] = True


try:
    run()
finally:
    print(json.dumps(report, indent=2))
