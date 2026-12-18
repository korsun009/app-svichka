"""Svichka companion. The desktop and every API client have separate device-scoped credentials."""
import argparse
from contextlib import contextmanager, closing
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import secrets
import signal
import sqlite3
import threading
import time
import uuid

VERSION = "4.2.1"
ROOT = Path(__file__).parent
ACTIONS = {action["id"]: action for action in json.loads((ROOT / "catalog.json").read_text())
           if action["group"] not in ("studio","pi","studioConfig")}
GROUPS = {action["group"] for action in ACTIONS.values()}
MAX_BODY = 2 * 1024 * 1024
ID = re.compile(r"[0-9a-f]{32}")
KEY = re.compile(r"(svd|svc)_([0-9a-f]{32})_([A-Za-z0-9_-]{43})")


class Problem(Exception):
    def __init__(self, status, message):
        super().__init__(message)
        self.status = status


def require(condition, status=400, message="invalid_request"):
    if not condition:
        raise Problem(status, message)


def groups(raw):
    require(isinstance(raw, list) and 0 < len(raw) <= len(GROUPS) and
            all(isinstance(item, str) and item in GROUPS for item in raw))
    return sorted(set(raw))


def validate_args(action, payload):
    fields = action["args"]
    require(isinstance(payload, dict) and payload.keys() <= fields.keys())
    for name, kind in fields.items():
        if kind.endswith("?") and name not in payload:
            continue
        value = payload.get(name)
        if kind == "threshold":
            require(name in payload and (value is None or type(value) is int and 0 <= value <= 99))
            continue
        if kind == "ids":
            require(isinstance(value,list) and len(value) <= 100)
            for item in value:
                validate_args({"args":{"id":"id"}},{"id":item})
            require(len({item.casefold() for item in value}) == len(value))
            continue
        if kind == "seconds":
            require(type(value) is int and 1 <= value <= 600)
            continue
        if kind == "boolean":
            require(type(value) is bool)
            continue
        require(isinstance(value, str) and value.strip() and
                all(ord(ch) >= 32 and ord(ch) != 127 for ch in value))
        if kind == "id":
            require(len(value) <= 200 and value not in (".", "..") and
                    not any(ch in value for ch in '<>:"/\\|?*'))
        elif kind in ("text", "icon?", "zone"):
            require(len(value) <= {"zone":128, "text":80, "icon?":32}[kind])
        elif kind == "language":
            require(value in ("ru", "en", "zh"))
        elif kind == "theme":
            require(value in ("system", "dark", "light"))
        else:
            raise Problem(400, "unknown_argument_type")


def encode(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


class Store:
    def __init__(self, filename):
        self.filename = str(filename)
        with self.db() as db:
            db.executescript("""
                create table if not exists devices(
                    id text primary key, label text not null, instance text, access text, groups_json text,
                    digest text, state text, last_seen integer);
                create table if not exists credentials(
                    id text primary key, kind text not null, device text not null references devices on delete cascade,
                    secret_hash blob not null, access text not null, groups_json text not null);
                create table if not exists jobs(
                    id text primary key, device text not null references devices on delete cascade,
                    client text not null, dedup text not null, action text not null, args text not null,
                    outcome text not null, at integer not null, unique(device,client,dedup));
                create index if not exists jobs_pending on jobs(device,outcome,at);
            """)
            db.execute("begin immediate")
            if not any(row["name"] == "ttl" for row in db.execute("pragma table_info(jobs)")):
                db.execute("alter table jobs add column ttl integer")

    @contextmanager
    def db(self):
        with closing(sqlite3.connect(self.filename, timeout=10)) as db:
            db.row_factory = sqlite3.Row
            db.execute("pragma foreign_keys=on")
            with db:
                yield db

    def issue(self, kind, device=None, label=None, access="read", allowed=None):
        require(kind in ("svd","svc"))
        id_ = uuid.uuid4().hex
        token = f"{kind}_{id_}_{secrets.token_urlsafe(32)}"
        with self.db() as db:
            if kind == "svd":
                require(isinstance(label,str) and 0 < len(label.strip()) <= 80)
                device = id_
                db.execute("insert into devices(id,label) values(?,?)",(device,label.strip()))
                allowed = sorted(GROUPS)
            else:
                require(db.execute("select 1 from devices where id=?",(device,)).fetchone(),404,"unknown_device")
            require(access in ("read","control"))
            db.execute("insert into credentials values(?,?,?,?,?,?)",
                       (id_,kind,device,hashlib.sha256(token.encode()).digest(),access,encode(groups(allowed))))
        return id_, token

    def revoke(self, id_):
        with self.db() as db:
            db.execute("begin immediate")
            db.execute("delete from devices where id=?",(id_,))
            db.execute("delete from credentials where id=?",(id_,))
            db.execute("update jobs set outcome='revoked' where client=? and outcome='pending'",(id_,))

    @staticmethod
    def authorize(db, token, kind):
        match = KEY.fullmatch(token)
        require(match and match[1] == kind,401,"unauthorized")
        key = db.execute("select * from credentials where id=? and kind=?",(match[2],kind)).fetchone()
        require(key and hmac.compare_digest(key["secret_hash"],hashlib.sha256(token.encode()).digest()),401,"unauthorized")
        device = db.execute("select * from devices where id=?",(key["device"],)).fetchone()
        return key, device

    def handle(self, method, path, token, body):
        if method == "GET" and path == "/ready":
            with self.db() as db:
                db.execute("select count(*) from devices").fetchone()
            return 200, {"version":VERSION}
        with self.db() as db:
            db.execute("begin immediate" if method == "POST" else "begin")
            if path in ("/v1/device", "/v1/device/sync"):
                _, device = self.authorize(db,token,"svd")
                if method == "GET" and path == "/v1/device":
                    return 200, {"protocol":1,"id":device["id"]}
                require(method == "POST" and path.endswith("/sync"),405,"method")
                return 200, self.sync(db,device,body)

            key, device = self.authorize(db,token,"svc")
            allowed = set(json.loads(key["groups_json"])) & set(json.loads(device["groups_json"] or "[]"))
            writable = key["access"] == device["access"] == "control"
            if method == "GET" and path == "/v1/devices":
                return 200, [{"id":device["id"], "name":device["label"], "lastSeen":device["last_seen"]}]
            prefix = f"/v1/devices/{device['id']}/"
            require(path.startswith(prefix),404,"not_found")
            resource = path[len(prefix):]
            if method == "GET" and resource == "catalog":
                return 200, [a for a in ACTIONS.values() if a["group"] in allowed and (writable or not a["write"])]
            if method == "GET" and resource == "state":
                snapshot = json.loads(device["state"] or "{}")
                return 200, {"lastSeen":device["last_seen"],"state":{k:v for k,v in snapshot.items() if ACTIONS[k]["group"] in allowed}}
            if method == "POST" and resource == "jobs":
                return self.enqueue(db,key,device,body,allowed,writable)
            if method == "GET" and resource.startswith("jobs/"):
                job = db.execute("""select id,action,at,case when outcome='pending' and
                                 at + ttl * 1000000000 <= ? then 'expired' else outcome end as outcome
                                 from jobs where id=? and device=? and client=?""",
                                 (time.time_ns(),resource[5:],device["id"],key["id"])).fetchone()
                require(job and ACTIONS[job["action"]]["group"] in allowed,404,"not_found")
                return 200, dict(job)
            raise Problem(404,"not_found")

    @staticmethod
    def expire(db,device):
        # A job already dispatched may have run, even if its acknowledgement was lost.
        db.execute("""update jobs set outcome='expired' where device=? and outcome='pending'
                   and ttl is not null and at + ttl * 1000000000 <= ?""",(device["id"],time.time_ns()))

    @staticmethod
    def enqueue(db,key,device,body,allowed,writable):
        require(isinstance(body,dict) and set(body) - {"ttlSeconds"} == {"action","args","requestId"})
        action_id = body["action"]
        ttl = body.get("ttlSeconds")
        if "ttlSeconds" in body:
            require(action_id == "profiles.switch" and type(ttl) is int and 1 <= ttl <= 60)
        action = ACTIONS.get(action_id) if isinstance(action_id,str) else None
        require(action and action["write"] and action["group"] in allowed and writable,403,"forbidden")
        validate_args(action,body["args"])
        dedup = body["requestId"]
        require(isinstance(dedup,str) and re.fullmatch(r"[a-zA-Z0-9_.-]{1,120}",dedup))
        args = encode(body["args"])
        Store.expire(db,device)
        prior = db.execute("select * from jobs where device=? and client=? and dedup=?",
                           (device["id"],key["id"],dedup)).fetchone()
        if prior:
            require(prior["action"] == action_id and prior["args"] == args and prior["ttl"] == ttl,409,"idempotency_conflict")
            return 200, {"id":prior["id"],"outcome":prior["outcome"]}
        count = db.execute("select count(*) from jobs where device=? and outcome in ('pending','dispatched')",(device["id"],)).fetchone()[0]
        require(count < 256,429,"queue_full")
        id_ = uuid.uuid4().hex
        db.execute("insert into jobs(id,device,client,dedup,action,args,outcome,at,ttl) values(?,?,?,?,?,?,'pending',?,?)",
                   (id_,device["id"],key["id"],dedup,action_id,args,time.time_ns(),ttl))
        return 202, {"id":id_,"outcome":"pending"}

    @staticmethod
    def sync(db,device,body):
        require(isinstance(body,dict) and body.get("protocol") == 1)
        instance = body.get("instance")
        require(isinstance(instance,str) and ID.fullmatch(instance))
        require(device["instance"] in (None,instance),409,"enrollment_in_use")
        allowed = groups(body.get("groups"))
        mode = body.get("access")
        require(mode in ("read","control"))
        digest = body.get("digest")
        require(isinstance(digest,str) and re.fullmatch(r"[0-9a-f]{64}",digest))
        state = body.get("state")
        if state is None and (digest != device["digest"] or encode(allowed) != device["groups_json"] or mode != device["access"]):
            return {"protocol":1,"needState":True}
        if state is not None:
            require(isinstance(state,dict) and set(state) == {a["id"] for a in ACTIONS.values()
                                                             if a["group"] in allowed and not a["write"]})
        db.execute("""update devices set instance=?, access=?, groups_json=?, last_seen=?, digest=?,
                   state=coalesce(?,state) where id=?""",
                   (instance,mode,encode(allowed),int(time.time()),digest,encode(state) if state is not None else None,device["id"]))
        ack = body.get("ack")
        if ack is not None:
            require(isinstance(ack,dict) and isinstance(ack.get("id"),str) and
                    ack.get("outcome") in ("done","failed","forbidden","uncertain","revoked"))
            db.execute("update jobs set outcome=? where id=? and device=? and outcome='dispatched'",
                       (ack["outcome"],ack["id"],device["id"]))
        Store.expire(db,device)
        jobs = db.execute("select * from jobs where device=? and outcome in ('pending','dispatched') order by (outcome='dispatched') desc,at,id",(device["id"],))
        for job in jobs:
            if job["outcome"] == "pending":
                key = db.execute("select * from credentials where id=? and device=? and kind='svc'",
                                 (job["client"],device["id"])).fetchone()
                action = ACTIONS.get(job["action"])
                if not (key and action and mode == key["access"] == "control" and action["group"] in allowed
                        and action["group"] in json.loads(key["groups_json"])):
                    db.execute("update jobs set outcome='revoked' where id=?",(job["id"],))
                    continue
                # Delivery is the authorization boundary. A revoked client cannot undo an operation already admitted.
                db.execute("update jobs set outcome='dispatched' where id=?",(job["id"],))
            return {"protocol":1,"needState":False,"job":{"id":job["id"],"action":job["action"],"args":json.loads(job["args"])}}
        return {"protocol":1,"needState":False,"job":None}


class Handler(BaseHTTPRequestHandler):
    server_version = "Svichka"
    sys_version = ""

    def log_message(self, *_):
        pass  # URLs, bearer credentials and request bodies are never written to logs.

    def request_json(self):
        status, result = 500, {"error":"request_failed"}
        try:
            self.connection.settimeout(10)
            size = int(self.headers.get("Content-Length","0"))
            require(0 <= size <= MAX_BODY,413,"body_too_large")
            require(not self.headers.get("Transfer-Encoding"))
            body = json.loads(self.rfile.read(size)) if size else None
            auth = self.headers.get("Authorization","")
            token = auth[7:] if auth.startswith("Bearer ") else ""
            status,result = self.server.store.handle(self.command,self.path,token,body)
        except Problem as ex:
            status,result = ex.status,{"error":str(ex)}
        except (ValueError,TypeError,KeyError,RecursionError,TimeoutError):
            status,result = 400,{"error":"invalid_request"}
        except sqlite3.Error:
            status,result = 503,{"error":"database_unavailable"}
        data = encode(result).encode()
        self.send_response(status)
        self.send_header("Content-Type","application/json; charset=utf-8")
        self.send_header("Content-Length",str(len(data)))
        self.send_header("Cache-Control","no-store")
        self.send_header("X-Svichka-Protocol","1")
        self.end_headers()
        self.wfile.write(data)

    do_GET = request_json
    do_POST = request_json


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--db",default=os.getenv("SVICHKA_DB","/data/svichka.sqlite"))
    commands = parser.add_subparsers(dest="command", required=True)
    serve = commands.add_parser("serve")
    serve.add_argument("--listen",default="0.0.0.0")
    serve.add_argument("--port",default=8080,type=int)
    commands.add_parser("device").add_argument("name")
    client = commands.add_parser("client")
    client.add_argument("device")
    client.add_argument("access",choices=["read","control"])
    client.add_argument("groups",nargs="+",choices=sorted(GROUPS))
    commands.add_parser("revoke").add_argument("id")
    args = parser.parse_args()
    store = Store(args.db)
    if args.command == "serve":
        with ThreadingHTTPServer((args.listen,args.port),Handler) as server:
            server.store = store
            signal.signal(signal.SIGTERM,lambda *_: threading.Thread(target=server.shutdown,daemon=True).start())
            server.serve_forever()
    elif args.command == "revoke":
        store.revoke(args.id)
    else:
        issued = store.issue("svd",label=args.name) if args.command == "device" else store.issue(
            "svc",args.device,access=args.access,allowed=args.groups)
        print(encode({"id":issued[0],"key":issued[1]}))  # One-time interactive credential handoff.


if __name__ == "__main__":
    main()
