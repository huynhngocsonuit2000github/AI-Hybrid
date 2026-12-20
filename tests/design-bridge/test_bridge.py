import base64
import copy
import hashlib
import importlib.util
import json
import struct
import tempfile
import unittest
import urllib.parse
import warnings
import zipfile
import zlib
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[2] / "src/FactoryCentral.Api/DesignBridge/design-artifact-bridge.py"
spec = importlib.util.spec_from_file_location("bridge", SCRIPT)
b = importlib.util.module_from_spec(spec)
spec.loader.exec_module(b)


def png(w, h, i):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data) & 0xffffffff)
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    color = bytes([i % 256, (i * 7) % 256, 127])
    pixels = (b"\0" + color * w) * h
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(pixels)) + chunk(b"IEND", b"")


def package_files():
    folder = "knowledge/design-artifacts/factory-bridge-smoke/synthetic-v1/"
    target = "knowledge/design-targets/factory-bridge-smoke-v1/"
    screens = [f"screen-{i}" for i in range(7)]
    states = [f"state-{i}" for i in range(16)]
    viewports = [{"width": i, "height": i+1} for i in (3, 4, 5)]
    themes = ["light", "dark"]
    spec = {"schemaVersion": "1.0", "reference": "reference.html", "screens": screens,
            "viewports": viewports, "themes": themes, "extraStates": states, "checks": ["layout"], "regions": ["main"]}
    files = {target+"spec.json": json.dumps(spec).encode(), target+"reference.html": b"<!doctype html><title>Original synthetic fixture</title>"}
    assets = []
    variants = [(s, s, v, t) for s in screens for v in viewports for t in themes]
    variants += [(screens[0], s, v, t) for s in states for v, t in [(viewports[-1], themes[0]), (viewports[0], themes[-1])]]
    for i, (s, state, v, t) in enumerate(variants):
        p = f"images/image-{i}.png"
        data = png(v["width"], v["height"], i)
        files[folder+p] = data
        assets.append({"path": p, "sha256": b.digest(data), "screen": s, "state": state, **v, "theme": t, "kind": "target"})
    m = {"schemaVersion": "1.0", "projectId": "factory-bridge-smoke", "designId": "synthetic-v1",
         "intent": {"goal": "Synthetic transport verification", "referencePatterns": ["original"], "exclusions": ["production"]},
         "visualTarget": {"specPath": target+"spec.json", "specSha256": b.digest(files[target+"spec.json"]),
                          "referencePath": target+"reference.html", "referenceSha256": b.digest(files[target+"reference.html"])}, "assets": assets}
    mp = folder+"manifest.json"
    files[mp] = json.dumps(m).encode()
    return files, mp


class FakeGitHub(b.GitHub):
    """In-memory Git data + REST responses; exercise actual bridge and CI checks."""
    def __init__(self):
        super().__init__("test-not-real", "test/knowledge", 10, [20])
        self.main = "a"*40
        self.refs = {"main": self.main}
        self.trees = {"b"*40: {}}
        self.commits = {self.main: {"sha": self.main, "tree": {"sha": "b"*40}, "parents": []}}
        self.blobs = {}
        self.prs = []
        self.merge_count = 0
        self.creates = 0
        self.ci_mode = "pass"
        self.tamper = False
        self.lost_merge_response = False
        self.wrong_actor = False
        self.extra_diff = False

    def get(self, path):
        return self.request("GET", self.root+path)

    def post(self, path, body):
        return self.request("POST", self.root+path, body)

    def put(self, path, body):
        return self.request("PUT", self.root+path, body)

    def entry_sha(self, obj):
        return hashlib.sha1(json.dumps(obj, sort_keys=True).encode()).hexdigest()

    def request(self, method, path, body=None):
        if path == "/user": return {"id": 21 if self.wrong_actor else 20}
        assert path.startswith(self.root), path
        path = path[len(self.root):]
        url = urllib.parse.urlsplit(path)
        p = urllib.parse.unquote(url.path)
        if method == "GET":
            if p == "": return {"id": 10, "full_name": self.repo, "default_branch": "main"}
            if p.startswith("/git/ref/heads/"):
                sha = self.refs.get(p[len("/git/ref/heads/"):])
                return {"object": {"sha": sha}} if sha else None
            if p.startswith("/git/commits/"): return copy.deepcopy(self.commits[p.split("/")[-1]])
            if p.startswith("/git/trees/"): return {"truncated": False, "tree": list(self.trees[p.split("/")[-1]].values())}
            if p.startswith("/git/blobs/"):
                sha = p.split("/")[-1]
                data = self.blobs[sha]
                if self.tamper: data += b"!"
                return {"sha": sha, "encoding": "base64", "content": base64.b64encode(data).decode()}
            if p.startswith("/compare/"): return {"status": "identical" if p.split("/")[-1].split("...")[0] == p.split("...")[-1] else "ahead"}
            if p == "/pulls": return copy.deepcopy(self.prs)
            if p == "/pulls/1": return copy.deepcopy(self.prs[0])
            if p == "/pulls/1/files":
                pr = self.prs[0]
                tree = self.trees[self.commits[pr["head"]["sha"]]["tree"]["sha"]]
                files = [{"filename": x, "status": "added", "sha": v["sha"]} for x, v in tree.items()]
                if self.extra_diff: files.append({"filename": "requirements/approved/unexpected.json", "status": "added", "sha": "f"*40})
                page = int(urllib.parse.parse_qs(url.query)["page"][0])
                return files[(page-1)*100:page*100]
            if p.startswith("/actions/workflows/"):
                wf = p.split("/")[3]
                wid = 101 if wf == "requirement-contracts.yml" else 102
                if not p.endswith("/runs"): return {"id": wid, "path": ".github/workflows/"+wf, "state": "active"}
                pr = self.prs[0]
                if self.ci_mode == "missing": return {"total_count": 0, "workflow_runs": []}
                run = {"id": wid+100, "workflow_id": wid, "head_sha": pr["head"]["sha"], "event": "pull_request",
                       "pull_requests": [{"number": 1, "base": {"sha": "f"*40 if self.ci_mode == "stale" else pr["base"]["sha"]}}],
                       "repository": {"id": 10}, "head_repository": {"id": 10}, "actor": {"id": 20}, "run_attempt": 1,
                       "status": "in_progress" if self.ci_mode == "pending" else "completed",
                       "conclusion": "failure" if self.ci_mode == "failed" else "success"}
                return {"total_count": 1, "workflow_runs": [run]}
            if p.startswith("/actions/runs/"):
                wf = "requirement-contracts.yml" if "/201/" in p else "visual-reference.yml"
                job, steps = b.REQUIRED[wf]
                if self.ci_mode == "skipped": steps = steps[:-1]
                return {"total_count": 1, "jobs": [{"name": job, "status": "completed", "conclusion": "success",
                         "steps": [{"name": step, "status": "completed", "conclusion": "success"} for step in steps]}]}
        if method == "POST":
            if p == "/git/blobs":
                data = base64.b64decode(body["content"], validate=True)
                sha = b.blob_sha(data)
                self.blobs[sha] = data
                return {"sha": sha}
            if p == "/git/trees":
                entries = copy.deepcopy(self.trees[body["base_tree"]])
                entries.update({x["path"]: x for x in body["tree"]})
                sha = self.entry_sha(entries)
                self.trees[sha] = entries
                return {"sha": sha}
            if p == "/git/commits":
                sha = self.entry_sha(body)
                self.commits[sha] = {"sha": sha, "tree": {"sha": body["tree"]}, "parents": [{"sha": x} for x in body["parents"]]}
                return {"sha": sha}
            if p == "/git/refs":
                branch = body["ref"][len("refs/heads/"):]
                assert branch not in self.refs
                self.refs[branch] = body["sha"]
                return {"ref": body["ref"]}
            if p == "/pulls":
                self.creates += 1
                head = self.refs[body["head"]]
                pr = {"number": 1, "state": "open", "draft": False, "merged": False, "user": {"id": 20},
                      "head": {"sha": head, "repo": {"id": 10}, "ref": body["head"]},
                      "base": {"sha": self.refs["main"], "repo": {"id": 10}, "ref": "main"},
                      "changed_files": len(self.trees[self.commits[head]["tree"]["sha"]])}
                self.prs.append(pr)
                return copy.deepcopy(pr)
        if method == "PUT" and p == "/pulls/1/merge":
            pr = self.prs[0]
            assert body["sha"] == pr["head"]["sha"] and body["merge_method"] == "squash" and not pr["merged"]
            sha = self.entry_sha({"merge": body, "base": self.refs["main"]})
            self.commits[sha] = {"sha": sha, "tree": self.commits[body["sha"]]["tree"],
                                 "parents": [{"sha": self.refs["main"]}]}
            self.refs["main"] = sha
            pr.update({"merged": True, "merged_by": {"id": 20}, "merge_commit_sha": sha, "state": "closed"})
            self.merge_count += 1
            if self.lost_merge_response: raise b.Blocked("Simulated lost response")
            return {"merged": True}
        raise AssertionError((method, path))


class BridgeTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.files, self.mp = package_files()

    def load(self, files=None, extra=None, wrong_zip=False, wrong_manifest=False):
        files = self.files if files is None else files
        p = Path(self.tmp.name) / "package.zip"
        with zipfile.ZipFile(p, "w", zipfile.ZIP_DEFLATED) as z:
            for name, data in files.items(): z.writestr(name, data)
            if extra:
                with warnings.catch_warnings():
                    warnings.simplefilter("ignore")
                    z.writestr(*extra)
        return b.load_package(p, "factory-bridge-smoke", "synthetic-v1",
                              "0"*64 if wrong_zip else b.digest(p.read_bytes()),
                              "0"*64 if wrong_manifest else b.digest(files[self.mp]))

    def test_full_74_png_77_file_roundtrip_and_replay(self):
        pkg = self.load()
        self.assertEqual((pkg["images"], len(pkg["files"])), (74, 77))
        api = FakeGitHub()
        receipt = b.publish(api, pkg, lambda _: None)
        self.assertEqual(receipt["state"], "DESIGN_PUBLISHED")
        self.assertEqual(receipt["verifiedFiles"], 77)
        self.assertEqual(receipt["ci"].keys(), b.REQUIRED.keys())
        self.assertEqual(b.publish(api, pkg, lambda _: None), receipt)
        self.assertEqual((api.creates, api.merge_count), (1, 1))
        self.assertEqual(api.blobs, {b.blob_sha(v): v for v in self.files.values()})

    def test_pending_failed_missing_stale_and_skipped_ci_never_merge(self):
        pkg = self.load()
        for mode in ["pending", "missing", "stale", "failed", "skipped"]:
            with self.subTest(mode=mode):
                api = FakeGitHub()
                api.ci_mode = mode
                typ = b.Pending if mode in ("pending", "missing", "stale") else b.Blocked
                with self.assertRaises(typ): b.publish(api, pkg, lambda _: None)
                self.assertEqual(api.merge_count, 0)
                api.ci_mode = "pass"
                self.assertEqual(b.publish(api, pkg, lambda _: None)["state"], "DESIGN_PUBLISHED")
                self.assertEqual((api.creates, api.merge_count), (1, 1))

    def test_wrong_actor_binary_tamper_or_extra_diff(self):
        pkg = self.load()
        for attr in ["wrong_actor", "tamper", "extra_diff"]:
            with self.subTest(attr=attr):
                api = FakeGitHub()
                setattr(api, attr, True)
                with self.assertRaises(b.Blocked): b.publish(api, pkg, lambda _: None)
                self.assertEqual(api.merge_count, 0)

    def test_lost_merge_response_recovery(self):
        pkg = self.load()
        api = FakeGitHub()
        api.lost_merge_response = True
        with self.assertRaises(b.Blocked): b.publish(api, pkg, lambda _: None)
        api.lost_merge_response = False
        self.assertEqual(b.publish(api, pkg, lambda _: None)["state"], "DESIGN_PUBLISHED")
        self.assertEqual((api.creates, api.merge_count), (1, 1))

    def test_hash_traversal_extra_duplicate_symlink(self):
        with self.assertRaises(b.Blocked): self.load(wrong_zip=True)
        with self.assertRaises(b.Blocked): self.load(wrong_manifest=True)
        for extra in [("../evil", b"bad"), (self.mp, b"duplicate"), ("requirements/approved/fake.json", b"x")]:
            with self.subTest(extra=extra[0]), self.assertRaises(b.Blocked): self.load(extra=extra)
        symlink = zipfile.ZipInfo("knowledge/design-artifacts/factory-bridge-smoke/synthetic-v1/images/symlink.png")
        symlink.create_system = 3
        symlink.external_attr = 0o120777 << 16
        with self.assertRaises(b.Blocked): self.load(extra=(symlink, b"../../secret"))

    def test_unlisted_missing_png_and_real_png_validation(self):
        f = self.files.copy()
        image = next(x for x in f if x.endswith(".png"))
        del f[image]
        with self.assertRaises(b.Blocked): self.load(f)
        f = self.files.copy()
        f[image] = b"not a PNG"
        m = json.loads(f[self.mp])
        m["assets"][0]["sha256"] = b.digest(f[image])
        f[self.mp] = json.dumps(m).encode()
        with self.assertRaises(b.Blocked): self.load(f)

    def test_immutable_existing_bundle_or_mismatched_target(self):
        pkg = self.load()
        for path in [self.mp, pkg["targetPaths"][0]]:
            with self.subTest(path=path):
                api = FakeGitHub()
                api.trees["b"*40][path] = {"path": path, "mode": "100644", "type": "blob", "sha": "f"*40}
                with self.assertRaises(b.Blocked): b.publish(api, pkg, lambda _: None)
                self.assertEqual(api.creates, 0)


if __name__ == "__main__":
    unittest.main(verbosity=2)
