"""W9-aligned disposable SQLite experiment, not a second product session store."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from threading import Barrier, BrokenBarrierError
import unittest

SCHEMA = 1
RETENTION = {"ephemeral","recoverable","persistent"}
EXECUTION = {"attached","detached","checkpoint"}
FIELDS = {"workspace_id","retention","execution","tab_order","draft"}

def validate(record):
    if set(record)!=FIELDS or record["retention"] not in RETENTION or record["execution"] not in EXECUTION:
        raise ValueError("INVALID_WORKSPACE")
    if not isinstance(record["workspace_id"],str) or not record["workspace_id"]:
        raise ValueError("INVALID_ID")
    if type(record["tab_order"]) is not int or not 0 <= record["tab_order"] <= 1000:
        raise ValueError("INVALID_ORDER")
    if not isinstance(record["draft"],str) or len(record["draft"]) > 4096:
        raise ValueError("INVALID_DRAFT")
    return record

class Store:
    def __init__(self,path):
        self.db = sqlite3.connect(path,timeout=2,isolation_level=None)
        try:
            self.db.execute("PRAGMA journal_mode=WAL")
            self.db.execute("PRAGMA synchronous=FULL")
            version=self.db.execute("PRAGMA user_version").fetchone()[0]
            if version==0:
                self.db.execute("BEGIN IMMEDIATE")
                self.db.execute("CREATE TABLE workspace(id TEXT PRIMARY KEY, revision INTEGER NOT NULL, value TEXT NOT NULL)")
                self.db.execute("PRAGMA user_version=1")
                self.db.execute("COMMIT")
            elif version!=SCHEMA:
                raise ValueError("SCHEMA_UNSUPPORTED")
            if self.db.execute("PRAGMA integrity_check").fetchone()[0]!="ok":
                raise ValueError("CORRUPT_STORE")
        except BaseException:
            self.db.close()
            raise
    def save(self, record, expected, crash=None):
        validate(record)
        if record["retention"]=="ephemeral":
            # No silent conversion of previously durable state; owner must use separate explicit delete.
            if self.db.execute("SELECT 1 FROM workspace WHERE id=?",(record["workspace_id"],)).fetchone():
                raise ValueError("RETENTION_TRANSITION_REQUIRES_REVIEW")
            return "EPHEMERAL_NOT_WRITTEN"
        self.db.execute("BEGIN IMMEDIATE")
        try:
            current=self.db.execute("SELECT revision FROM workspace WHERE id=?",(record["workspace_id"],)).fetchone()
            if (current[0] if current else 0)!=expected:
                raise ValueError("VERSION_CONFLICT")
            self.db.execute("INSERT INTO workspace VALUES(?,?,?) ON CONFLICT(id) DO UPDATE SET revision=excluded.revision,value=excluded.value",
                            (record["workspace_id"],expected+1,json.dumps(record,sort_keys=True)))
            if crash=="before":
                os._exit(71)
            self.db.execute("COMMIT")
            if crash=="after":
                os._exit(72)
            return "COMMITTED"
        except Exception:
            self.db.execute("ROLLBACK")
            raise
    def restore(self):
        return [(rev,validate(json.loads(value))) for rev,value in
                self.db.execute("SELECT revision,value FROM workspace ORDER BY id")]
    def close(self):
        self.db.close()

def record(id="w",retention="recoverable",draft="synthetic draft",execution="attached"):
    return {"workspace_id":id,"retention":retention,"execution":execution,"tab_order":2,"draft":draft}

class Tests(unittest.TestCase):
    def test_crash_and_retention(self):
        with tempfile.TemporaryDirectory() as temp:
            path=str(Path(temp)/"workspace.sqlite")
            store=Store(path)
            self.assertEqual(store.save(record(),0),"COMMITTED")
            self.assertEqual(store.save(record("e","ephemeral",execution="detached"),0),"EPHEMERAL_NOT_WRITTEN")
            self.assertEqual(store.save(record("p","persistent",execution="checkpoint"),0),"COMMITTED")
            with self.assertRaisesRegex(ValueError,"RETENTION_TRANSITION"):
                store.save(record("w","ephemeral"),1)
            store.close()
            for phase,exit_code in [("before",71),("after",72)]:
                child=subprocess.run([sys.executable,__file__,"--crash",path,phase],timeout=10)
                self.assertEqual(child.returncode,exit_code)
                store=Store(path)
                try:
                    restored={r["workspace_id"]:(rev,r) for rev,r in store.restore()}
                    self.assertEqual(set(restored),{"w","p"})
                    self.assertEqual(restored["w"][0],1 if phase=="before" else 2)
                    self.assertEqual(restored["w"][1]["draft"],"synthetic draft" if phase=="before" else "recovered edit")
                    self.assertEqual(restored["p"][1]["execution"],"checkpoint")
                    if phase=="after":
                        with self.assertRaisesRegex(ValueError,"VERSION_CONFLICT"):
                            store.save(record(),1)
                    with self.assertRaisesRegex(ValueError,"INVALID_WORKSPACE"):
                        store.save({**record("bad"),"token":"synthetic"},0)
                finally:
                    store.close()
            db=sqlite3.connect(path); db.execute("PRAGMA user_version=999"); db.close()
            with self.assertRaisesRegex(ValueError,"SCHEMA_UNSUPPORTED"):
                Store(path)

    def test_concurrent_writers_commit_one_revision(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "workspace.sqlite"
            initial = record()
            expected = 1
            with closing(Store(path)) as store:
                self.assertEqual(store.save(initial, 0), "COMMITTED")
                self.assertEqual(store.restore(), [(expected, initial)])

            contenders = [record(draft="first synthetic edit"), record(draft="second synthetic edit")]
            begin = Barrier(2, timeout=5)

            def contend(candidate):
                met_at_begin = False

                def meet_at_begin(sql):
                    nonlocal met_at_begin
                    if sql == "BEGIN IMMEDIATE":
                        try:
                            begin.wait()
                            met_at_begin = True
                        except BrokenBarrierError:
                            pass  # The test checks the rendezvous result outside SQLite's callback.

                # Each worker owns its SQLite connection. Hold the save calls at
                # BEGIN after both workers have observed the seeded revision.
                with closing(Store(path)) as store:
                    self.assertEqual(store.restore(), [(expected, initial)])
                    store.db.set_trace_callback(meet_at_begin)
                    try:
                        result = store.save(candidate, expected)
                    except ValueError as exc:
                        if str(exc) != "VERSION_CONFLICT":
                            raise
                        result = str(exc)
                return met_at_begin, result

            with ThreadPoolExecutor(max_workers=2) as workers:
                pending = [workers.submit(contend, candidate) for candidate in contenders]
                results = [attempt.result(timeout=15) for attempt in pending]

            self.assertTrue(all(met_at_begin for met_at_begin, _ in results))
            outcomes = [result for _, result in results]
            self.assertCountEqual(outcomes, ["COMMITTED", "VERSION_CONFLICT"])
            winner = contenders[outcomes.index("COMMITTED")]
            with closing(Store(path)) as reopened:
                self.assertEqual(reopened.restore(), [(expected + 1, winner)])


if __name__=="__main__":
    if len(sys.argv)>1 and sys.argv[1]=="--crash":
        Store(sys.argv[2]).save(record(draft="recovered edit"),1,sys.argv[3])
    else:
        unittest.main()
