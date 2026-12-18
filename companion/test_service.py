import hashlib
from http.client import HTTPConnection
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import tempfile
import threading
import unittest
from unittest.mock import patch

from service import ACTIONS, Handler, Problem, Store, VERSION


class CompanionTests(unittest.TestCase):
    def test_expired_peer_switch_never_runs_on_next_login(self):
        state = {"profiles.list":[]}
        self.sync(groups=["profiles"], state=state)
        _,client = self.store.issue("svc",self.device,access="control",allowed=["profiles"])
        payload = {"action":"profiles.switch","args":{"name":"office"},"requestId":"switch","ttlSeconds":60}
        with patch("service.time.time_ns",return_value=1):
            _,job = self.request("POST","jobs",payload,client)
        self.assertIsNone(self.sync(groups=["profiles"],state=state)["job"])
        self.assertEqual(self.request("GET","jobs/"+job["id"],key=client)[1]["outcome"],"expired")
        self.rejected(400,self.request,"POST","jobs",{**payload,"ttlSeconds":True},client)
        self.rejected(400,self.request,"POST","jobs",{**payload,"ttlSeconds":999},client)
        self.rejected(400,self.request,"POST","jobs",{**payload,"args":{"name":"foo","peerIds":[]}},client)

    def test_desktop_only_groups_are_excluded(self):
        for group in ("studio","pi","studioConfig"):
            self.rejected(400,self.store.issue,"svc",self.device,allowed=[group])
            self.assertFalse(any(action["group"] == group for action in ACTIONS.values()))

    def test_scoped_automation_and_explicit_null_threshold(self):
        state = {"automation.read":{}}
        self.sync(groups=["automation"], state=state)
        _,client = self.store.issue("svc",self.device,access="control",allowed=["automation"])
        args = {"enabled":False,"fiveHour":None,"weekly":0,"monthly":99,"returnOnReset":False,
                "greetOnReset":False,"order":[]}
        payload = {"action":"automation.configure","args":args,"requestId":"configure"}
        self.assertEqual(self.request("POST","jobs",payload,client)[0],202)
        self.assertEqual(self.sync(groups=["automation"],state=state)["job"]["args"],args)
        for invalid in ({"weekly":True},{"monthly":100},{"order":["a","A"]},{"order":["../other"]}):
            self.rejected(400,self.request,"POST","jobs",{**payload,"args":{**args,**invalid}},client)
        self.rejected(400,self.request,"POST","jobs",{**payload,"ttlSeconds":60},client)
        self.rejected(403,self.request,"POST","jobs",payload,self.client)

    def test_peer_queue_expiry_preserves_dispatched_outcome(self):
        state = {"profiles.list":[]}
        self.sync(groups=["profiles"],state=state)
        _,client = self.store.issue("svc",self.device,access="control",allowed=["profiles"])
        payload = {"action":"profiles.switch","args":{"name":"office"},"requestId":"switch","ttlSeconds":60}
        with patch("service.time.time_ns",return_value=1):
            _,job = self.request("POST","jobs",payload,client)
            self.assertEqual(self.sync(groups=["profiles"],state=state)["job"]["id"],job["id"])
        self.sync(groups=["profiles"],state=state,ack={"id":job["id"],"outcome":"done"})
        self.assertEqual(self.request("GET","jobs/"+job["id"],key=client)[1]["outcome"],"done")

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.store = Store(Path(directory.name) / "devices.db")
        self.device, self.token = self.store.issue("svd",label="Office")
        self.client_id,self.client = self.store.issue("svc",self.device,access="control",allowed=["settings"])
        self.instance = "0"*32
        self.snapshot = {"settings.read":{"theme":"system"}}
        self.sync()

    def sync(self,**changes):
        body = {"protocol":1,"instance":self.instance,"digest":hashlib.sha256(b"snapshot").hexdigest(),
                "state":self.snapshot,"groups":["settings"],"access":"control","ack":None}
        return self.store.handle("POST","/v1/device/sync",self.token,{**body,**changes})[1]

    def request(self, method, route, body=None, key=None):
        return self.store.handle(method,f"/v1/devices/{self.device}/{route}",key or self.client,body)

    def rejected(self, code, function, *args, **kwargs):
        with self.assertRaises(Problem) as failure:
            function(*args,**kwargs)
        self.assertEqual(failure.exception.status,code)

    def queue(self, action="settings.theme",args=None):
        return self.request("POST","jobs",{"action":action,"args":{"theme":"dark"} if args is None else args,"requestId":"theme-1"})

    def test_queue_survives_restart_retries_and_acks(self):
        status,queued = self.queue()
        self.assertEqual(status,202)
        self.store = Store(self.store.filename)
        self.assertEqual(self.queue(),(200,queued))
        self.rejected(409,self.queue,args={"theme":"light"})
        job = self.sync()["job"]
        self.assertEqual(job["id"],queued["id"])
        self.assertEqual(self.sync()["job"],job)
        self.assertIsNone(self.sync(ack={"id":job["id"],"outcome":"done"})["job"])
        self.assertEqual(self.request("GET","jobs/"+job["id"])[1]["outcome"],"done")

    def test_different_devices_clients_and_revocation(self):
        other,token = self.store.issue("svd",label="Home")
        _,client = self.store.issue("svc",other,access="control",allowed=["settings"])
        self.rejected(404,self.request,"GET","state",key=client)
        self.rejected(401,self.request,"GET","state",key=token)
        self.rejected(401,self.store.handle,"POST","/v1/device/sync",self.client,{})
        self.assertEqual(self.store.handle("GET","/v1/devices",client,None)[1][0]["id"],other)
        job = self.queue()[1]["id"]
        _,second = self.store.issue("svc",self.device,access="control",allowed=["settings"])
        self.rejected(404,self.request,"GET","jobs/"+job,key=second)
        self.store.revoke(self.client_id)
        self.assertIsNone(self.sync()["job"])
        self.rejected(401,self.request,"GET","state")
        self.store.revoke(self.device)
        self.rejected(401,self.sync)
        self.rejected(401,self.request,"GET","state",key=second)

    def test_revocation_after_dispatch_retains_the_real_outcome(self):
        job = self.queue()[1]["id"]
        self.assertEqual(self.sync()["job"]["id"],job)
        self.assertEqual(self.request("GET","jobs/"+job)[1]["outcome"],"dispatched")
        self.store.revoke(self.client_id)
        self.assertEqual(self.sync()["job"]["id"],job)
        self.assertIsNone(self.sync(ack={"id":job,"outcome":"done"})["job"])
        with self.store.db() as db:
            self.assertEqual(db.execute("select outcome from jobs where id=?",(job,)).fetchone()[0],"done")

    def test_scope_and_strict_argument_validation(self):
        self.rejected(403,self.queue,"runtime.open",{})
        self.rejected(403,self.queue,"exportProfiles",{})
        self.rejected(400,self.queue,args={"theme":"dark","path":"anything"})
        self.rejected(400,self.queue,args={"theme":"arbitrary"})
        _,readonly = self.store.issue("svc",self.device,allowed=["settings","runtime"])
        self.assertTrue(all(not a["write"] and a["group"] == "settings" for a in self.request("GET","catalog",key=readonly)[1]))
        self.rejected(403,self.request,"POST","jobs",{"action":"settings.theme","args":{"theme":"dark"},"requestId":"one"},key=readonly)
        self.queue()
        self.assertIsNone(self.sync(access="read")["job"])

    def test_filtered_complete_reconciliation(self):
        self.rejected(409,self.sync,instance="f"*32)
        self.rejected(400,self.sync,state={"settings.read":{},"unrelated":{}})
        self.assertFalse(self.sync(state=None)["needState"])
        self.assertTrue(self.sync(state=None,digest="f"*64)["needState"])
        snapshot = {"runtime.status":{"state":"running"}}
        self.sync(groups=["runtime"],digest="f"*64,state=snapshot)
        self.assertEqual(self.request("GET","state")[1]["state"],{})
        self.rejected(403,self.queue)

    def test_http_protocol_and_release_version(self):
        self.assertEqual(VERSION,json.loads((Path(__file__).parents[1]/"desktop/package.json").read_text())["version"])
        with ThreadingHTTPServer(("127.0.0.1",0),Handler) as server:
            server.store = self.store
            reader = threading.Thread(target=server.serve_forever)
            reader.start()
            try:
                connection = HTTPConnection("127.0.0.1",server.server_port,timeout=2)
                connection.request("GET","/v1/device",headers={"Authorization":"Bearer "+self.token})
                reply = connection.getresponse()
                self.assertEqual(reply.status,200)
                self.assertEqual(reply.getheader("X-Svichka-Protocol"),"1")
                self.assertEqual(json.load(reply)["id"],self.device)
                connection.close()
            finally:
                server.shutdown()
                reader.join()
