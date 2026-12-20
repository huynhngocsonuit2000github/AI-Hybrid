#!/usr/bin/env python3
"""Factory Central design-only ZIP transport. No requirement approval or execution.
Run from a reviewed knowledge checkout. Uses Python stdlib + trusted Node validator.
"""
import argparse
import base64
import hashlib
import io
import json
import os
import re
import stat
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from pathlib import Path

MIB = 1024 * 1024
ROOT = "knowledge/design-artifacts/"
TARGET = "knowledge/design-targets/"
SLUG = r"[a-z0-9][a-z0-9-]{0,79}"
HEX = r"[a-f0-9]{64}"
SHA = r"[a-f0-9]{40}"
MANIFEST = re.compile(rf"{ROOT}({SLUG})/({SLUG})/manifest\.json")
IMAGE = re.compile(rf"{ROOT}({SLUG})/({SLUG})/images/[a-z0-9][a-z0-9-]{{0,119}}\.png")
SPEC = re.compile(rf"{TARGET}([a-z0-9-]+)/spec\.json")
REFERENCE = re.compile(rf"{TARGET}([a-z0-9-]+)/[a-z0-9-]+\.(?:html|png)")
REQUIRED = {
    "requirement-contracts.yml": ("validate", [
        "Run node tests/design-artifacts.cjs", "Run node scripts/design-artifacts.cjs",
        "Run node tests/visual-qa.cjs", "Run node scripts/validate-approved-inbox.cjs"]),
    "visual-reference.yml": ("reference", [
        "Run node tests/visual-qa.cjs", "Render original reference matrix"])
}


class Blocked(Exception):
    pass


class Pending(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Blocked(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def blob_sha(data):
    return hashlib.sha1(f"blob {len(data)}\0".encode() + data).hexdigest()


def exact_json(data):
    def unique(pairs):
        d = {}
        for k, v in pairs:
            require(k not in d, "Duplicate JSON key")
            d[k] = v
        return d
    return json.loads(data.decode("utf-8"), object_pairs_hook=unique)


def encoded(s):
    return urllib.parse.quote(s, safe="")


def matches(pattern, value):
    return isinstance(value, str) and re.fullmatch(pattern, value) is not None


def load_package(zip_path, project, design, zip_hash, manifest_hash):
    require(matches(SLUG, project) and matches(SLUG, design), "Invalid selected identity")
    require(matches(HEX, zip_hash) and matches(HEX, manifest_hash), "Expected external SHA-256 values required")
    with open(zip_path, "rb") as f:
        raw = f.read(80 * MIB + 1)
    require(len(raw) <= 80 * MIB and digest(raw) == zip_hash, "ZIP exceeds limit or SHA-256 mismatch")
    files = {}
    total = 0
    with zipfile.ZipFile(io.BytesIO(raw)) as z:
        require(len(z.infolist()) <= 220, "Too many ZIP entries")
        seen = set()
        for entry in z.infolist():
            p = entry.filename
            require(p == entry.orig_filename and p.isascii() and "\\" not in p and
                    all(x not in ("", ".", "..") for x in p.rstrip("/").split("/")), "Unsafe archive path")
            require(p not in seen, "Duplicate ZIP entry")
            seen.add(p)
            mode = stat.S_IFMT(entry.external_attr >> 16)
            if entry.is_dir():
                require(mode in (0, stat.S_IFDIR) and
                        (ROOT.startswith(p) or TARGET.startswith(p) or
                         re.fullmatch(rf"{ROOT}{SLUG}/(?:{SLUG}/(?:images/)?)?", p) or
                         re.fullmatch(rf"{TARGET}[a-z0-9-]+/", p)), "Unexpected ZIP directory")
                continue
            require(mode in (0, stat.S_IFREG) and not entry.flag_bits & 1, "Non-regular or encrypted ZIP entry")
            require(any(r.fullmatch(p) for r in (MANIFEST, IMAGE, SPEC, REFERENCE)), "Non-design path in ZIP")
            limit = 128 * 1024 if p.endswith("/manifest.json") else 8 * MIB
            require(0 < entry.file_size <= limit, "File exceeds limit")
            total += entry.file_size
            require(total <= 80 * MIB and len(files) < 103, "Expanded ZIP exceeds limit")
            with z.open(entry) as item:
                data = item.read(limit + 1)
            require(len(data) == entry.file_size, "ZIP member length mismatch")
            files[p] = data
    mp = f"{ROOT}{project}/{design}/manifest.json"
    require(mp in files and digest(files[mp]) == manifest_hash, "Manifest missing or SHA-256 mismatch")
    m = exact_json(files[mp])
    require(isinstance(m, dict) and m.get("projectId") == project and m.get("designId") == design, "Manifest identity mismatch")
    t = m.get("visualTarget")
    require(isinstance(t, dict) and matches(SPEC, t.get("specPath")) and matches(REFERENCE, t.get("referencePath")), "Invalid visual target paths")
    require(t["specPath"].rsplit("/", 1)[0] == t["referencePath"].rsplit("/", 1)[0], "Visual target folder mismatch")
    assets = m.get("assets")
    require(isinstance(assets, list) and 1 <= len(assets) <= 100, "Invalid manifest image count")
    folder = mp.rsplit("/", 1)[0]
    expected = {mp, t["specPath"], t["referencePath"]}
    for a in assets:
        require(isinstance(a, dict) and isinstance(a.get("path"), str), "Invalid manifest image")
        p = folder + "/" + a["path"]
        require(matches(IMAGE, p) and p not in expected, "Invalid or duplicate image path")
        expected.add(p)
    require(set(files) == expected, "Missing or unlisted files in design ZIP")
    exact_json(files[t["specPath"]])
    # Write only allowlisted regular files to a fresh private directory; do not execute
    # the supplied prototype, scripts, or package. Reuse the reviewed official validator.
    validator = Path(__file__).resolve().with_name("design-artifacts.cjs")
    js = """
const fs=require('node:fs'),path=require('node:path');
const [validator,root,manifest,sha]=process.argv.slice(1);
const {validateManifest}=require(validator);
const result=validateManifest(manifest,p=>fs.readFileSync(path.join(root,p)),sha);
console.log(JSON.stringify({screens:result.screens,images:result.assets.length}));
"""
    with tempfile.TemporaryDirectory(prefix="factory-design-") as d:
        for name, data in files.items():
            p = Path(d) / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_bytes(data)
        result = subprocess.run(["node", "-e", js, str(validator), d, mp, manifest_hash],
                                capture_output=True, text=True, timeout=120,
                                env={k: v for k, v in os.environ.items() if k != "FACTORY_DESIGN_TOKEN"})
        require(result.returncode == 0, "Official manifest/PNG/spec validation failed")
        report = exact_json(result.stdout.encode())
    return {"projectId": project, "designId": design, "zipSha256": zip_hash,
            "manifestPath": mp, "manifestSha256": manifest_hash,
            "targetPaths": [t["specPath"], t["referencePath"]], "files": files,
            "images": report["images"], "screens": report["screens"]}


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class GitHub:
    def __init__(self, token, repo, repo_id, actor_id):
        require(token and re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repo), "Authorized server GitHub configuration required")
        self.root = "/repos/" + repo
        self.repo, self.repo_id = repo, repo_id
        self.actor_ids = set(actor_id if isinstance(actor_id, (list, tuple)) else [actor_id])
        self.actor_id = None
        self.token = token
        self.opener = urllib.request.build_opener(NoRedirect())

    def request(self, method, path, body=None):
        require(path.startswith("/") and not path.startswith("//"), "Invalid REST path")
        req = urllib.request.Request("https://api.github.com" + path, method=method,
            headers={"Authorization": "Bearer " + self.token, "Accept": "application/vnd.github+json",
                     "X-GitHub-Api-Version": "2022-11-28", "User-Agent": "factory-design-bridge",
                     "Content-Type": "application/json"},
            data=json.dumps(body).encode() if body is not None else None)
        try:
            with self.opener.open(req, timeout=60) as r:
                return json.load(r)
        except urllib.error.HTTPError as e:
            if method == "GET" and e.code == 404:
                return None
            raise Blocked(f"GitHub {method} HTTP {e.code} at {path.split('?')[0]}") from None
        except (urllib.error.URLError, TimeoutError):
            raise Blocked(f"GitHub {method} transport error at {path.split('?')[0]}; retry same package") from None

    def get(self, path):
        return self.request("GET", self.root + path)

    def post(self, path, body):
        return self.request("POST", self.root + path, body)

    def put(self, path, body):
        return self.request("PUT", self.root + path, body)

    def preflight(self):
        repo = self.get("")
        user = self.request("GET", "/user")
        require(repo and repo.get("id") == self.repo_id and repo.get("full_name", "").lower() == self.repo.lower() and
                repo.get("default_branch") == "main" and user and user.get("id") in self.actor_ids, "Repository or actor identity mismatch")
        self.actor_id = user["id"]

    def ref(self, branch):
        r = self.get("/git/ref/heads/" + "/".join(encoded(x) for x in branch.split("/")))
        if r is None:
            return None
        sha = r.get("object", {}).get("sha")
        require(matches(SHA, sha), "Invalid Git ref")
        return sha

    def commit(self, sha):
        require(matches(SHA, sha), "Invalid commit SHA")
        c = self.get("/git/commits/" + sha)
        require(c and c.get("sha") == sha and matches(SHA, c.get("tree", {}).get("sha")), "Cannot resolve commit")
        return c

    def tree(self, sha):
        c = self.commit(sha)
        t = self.get("/git/trees/" + c["tree"]["sha"] + "?recursive=1")
        require(t and t.get("truncated") is False and isinstance(t.get("tree"), list), "Incomplete Git tree")
        entries = {x["path"]: x for x in t["tree"] if x.get("type") != "tree"}
        require(len(entries) == sum(x.get("type") != "tree" for x in t["tree"]), "Ambiguous Git tree")
        return entries

    def readback(self, commit, files, tree=None):
        tree = self.tree(commit) if tree is None else tree
        manifests = [p for p in files if MANIFEST.fullmatch(p)]
        require(len(manifests) == 1, "Expected one manifest")
        prefix = manifests[0].rsplit("/", 1)[0] + "/"
        require({p for p in tree if p.startswith(prefix)} == {p for p in files if p.startswith(prefix)}, "Unexpected design bundle contents")
        for path, data in files.items():
            entry = tree.get(path, {})
            require(entry.get("type") == "blob" and entry.get("mode") == "100644" and entry.get("sha") == blob_sha(data), "Unexpected Git file: " + path)
            blob = self.get("/git/blobs/" + entry["sha"])
            require(blob and blob.get("encoding") == "base64" and blob.get("sha") == entry["sha"], "Missing binary blob: " + path)
            got = base64.b64decode("".join(blob["content"].split()), validate=True)
            require(blob_sha(got) == entry["sha"] and digest(got) == digest(data) and got == data, "GitHub byte mismatch: " + path)

    def pr_list(self, branch):
        qs = urllib.parse.urlencode({"state": "all", "base": "main", "head": self.repo.split("/")[0] + ":" + branch, "per_page": 100})
        prs = self.get("/pulls?" + qs)
        require(isinstance(prs, list) and len(prs) <= 1, "Ambiguous prior design PR")
        return prs[0] if prs else None

    def pr(self, number):
        require(isinstance(number, int) and number > 0, "Invalid PR number")
        p = self.get(f"/pulls/{number}")
        require(p and p.get("number") == number, "Missing design PR")
        return p

    def ci(self, pr, head, base, new_target):
        result = {}
        for workflow, (job, steps) in REQUIRED.items():
            if workflow == "visual-reference.yml" and not new_target:
                continue
            w = self.get("/actions/workflows/" + workflow)
            require(w and w.get("state") == "active" and w.get("path") == ".github/workflows/" + workflow, "Required workflow unavailable: " + workflow)
            runs = self.get(f"/actions/workflows/{workflow}/runs?event=pull_request&head_sha={head}&per_page=100")
            require(runs and isinstance(runs.get("workflow_runs"), list) and runs.get("total_count", 101) <= 100, "Incomplete CI history")
            candidates = [r for r in runs["workflow_runs"] if r.get("head_sha") == head and
                          any(p.get("number") == pr and p.get("base", {}).get("sha") == base for p in r.get("pull_requests", []))]
            if not candidates:
                raise Pending("Awaiting exact-head/current-base " + workflow)
            r = max(candidates, key=lambda x: x["id"])
            require(r.get("workflow_id") == w["id"] and r.get("event") == "pull_request" and
                    r.get("repository", {}).get("id") == self.repo_id and r.get("head_repository", {}).get("id") == self.repo_id and
                    r.get("actor", {}).get("id") == self.actor_id, "Untrusted CI run")
            if r.get("status") != "completed":
                raise Pending("CI pending: " + workflow)
            require(r.get("conclusion") == "success", "CI did not pass: " + workflow)
            jobs = self.get(f"/actions/runs/{r['id']}/attempts/{r['run_attempt']}/jobs?per_page=100")
            require(jobs and jobs.get("total_count") == 1 and len(jobs.get("jobs", [])) == 1, "Missing required CI job")
            j = jobs["jobs"][0]
            require(j.get("name") == job and j.get("status") == "completed" and j.get("conclusion") == "success", "Required CI job failed")
            for step in steps:
                require(any(s.get("name") == step and s.get("status") == "completed" and s.get("conclusion") == "success" for s in j.get("steps", [])), "Missing successful CI step: " + step)
            result[workflow] = {"runId": r["id"], "attempt": r["run_attempt"]}
        return result


def planned_additions(package, base_tree):
    files = package["files"]
    prefix = package["manifestPath"].rsplit("/", 1)[0] + "/"
    require(not any(p.startswith(prefix) or p == prefix[:-1] for p in base_tree), "Design bundle already exists; immutable conflict")
    targets = package["targetPaths"]
    present = [p for p in targets if p in base_tree]
    # A shared existing target can be reused only if both files match exactly.
    require(len(present) in (0, 2), "Incomplete existing visual target")
    for p in present:
        x = base_tree[p]
        require(x.get("mode") == "100644" and x.get("type") == "blob" and x.get("sha") == blob_sha(files[p]), "Visual target conflict")
    new = set(files) - set(present)
    for p in new:
        require(p not in base_tree and not any(p.startswith(q + "/") or q.startswith(p + "/") for q in base_tree), "Path conflict")
    # New visual target uses a fresh directory too.
    if not present:
        target_prefix = targets[0].rsplit("/", 1)[0] + "/"
        require(not any(p.startswith(target_prefix) for p in base_tree), "Visual target directory already exists")
    return new


def verify_commit(api, package, base, head):
    before, after = api.tree(base), api.tree(head)
    added = planned_additions(package, before)
    changed = {p for p in set(before) | set(after) if before.get(p) != after.get(p)}
    require(changed == added, "Design commit has non-design changes or missing files")
    api.readback(head, package["files"], after)
    return added


def verify_pr(api, package, pr, head, branch, base, added):
    require(pr.get("head", {}).get("sha") == head and pr["head"].get("ref") == branch and
            pr["head"].get("repo", {}).get("id") == api.repo_id and pr.get("base", {}).get("ref") == "main" and
            pr["base"].get("repo", {}).get("id") == api.repo_id and pr.get("user", {}).get("id") == api.actor_id, "PR head/repository/actor mismatch")
    if not pr.get("merged"):
        require(pr["base"].get("sha") == base, "PR base differs from reviewed main")
    n = pr["number"]
    diff = []
    for page in (1, 2):
        part = api.get(f"/pulls/{n}/files?per_page=100&page={page}")
        require(isinstance(part, list), "Incomplete PR diff")
        diff.extend(part)
    require(pr.get("changed_files") == len(added) == len(diff) and {f["filename"] for f in diff} == added and
            all(f.get("status") == "added" and f.get("sha") == blob_sha(package["files"][f["filename"]]) for f in diff), "Unexpected PR diff")
    return n


def verify_merged(api, package, pr, branch):
    require(pr.get("merged") and pr.get("merged_by", {}).get("id") == api.actor_id and matches(SHA, pr.get("merge_commit_sha")), "Trusted merge not verified")
    merged, head = pr["merge_commit_sha"], pr["head"]["sha"]
    parents = api.commit(merged).get("parents", [])
    require(len(parents) == 1, "Expected squash merge")
    base = parents[0]["sha"]
    added = verify_commit(api, package, base, merged)
    verify_pr(api, package, pr, head, branch, base, added)
    api.readback(head, package["files"])
    ci = api.ci(pr["number"], head, base, any(p.startswith(TARGET) for p in added))
    main = api.ref("main")
    require(main and api.get("/compare/" + merged + "..." + main).get("status") in ("identical", "ahead"), "Design merge not in current main")
    api.readback(main, package["files"])
    return {"state": "DESIGN_PUBLISHED", "pr": pr["number"], "head": head, "ci": ci,
            "mergeCommit": merged, "mainCommit": main, "verifiedFiles": len(package["files"])}


def publish(api, package, checkpoint, wait_seconds=0):
    api.preflight()
    branch = f"feature/design-artifact/{package['projectId']}/{package['designId']}"
    prior = api.pr_list(branch)
    if prior:
        pr = api.pr(prior["number"])
        if pr.get("merged"):
            checkpoint({"state": "MERGED_PENDING_VERIFICATION", "pr": pr["number"]})
            return verify_merged(api, package, pr, branch)
        require(pr.get("state") == "open" and not pr.get("draft"), "Existing PR closed/draft; reconcile instead of duplicating")
    else:
        pr = None
    main = api.ref("main")
    require(main, "Missing main ref")
    head = api.ref(branch)
    if not head:
        require(not pr, "Existing PR missing branch")
        base_tree = api.tree(main)
        added = planned_additions(package, base_tree)
        entries = []
        for p in sorted(added):
            data = package["files"][p]
            obj = api.post("/git/blobs", {"content": base64.b64encode(data).decode("ascii"), "encoding": "base64"})
            require(obj and obj.get("sha") == blob_sha(data), "GitHub blob SHA mismatch")
            entries.append({"path": p, "mode": "100644", "type": "blob", "sha": obj["sha"]})
        tree = api.post("/git/trees", {"base_tree": api.commit(main)["tree"]["sha"], "tree": entries})
        require(tree and matches(SHA, tree.get("sha")), "Git tree creation failed")
        c = api.post("/git/commits", {"message": "Add immutable design candidate " + package["designId"],
                                      "tree": tree["sha"], "parents": [main]})
        require(c and matches(SHA, c.get("sha")), "Git commit creation failed")
        head = c["sha"]
        verify_commit(api, package, main, head)
        require(api.ref("main") == main, "Main advanced before branch creation; retry same package")
        # Never update or force push an existing branch. A lost response is reconciled on retry.
        api.post("/git/refs", {"ref": "refs/heads/" + branch, "sha": head})
    require(api.ref(branch) == head, "Design branch changed")
    parents = api.commit(head).get("parents", [])
    require(len(parents) == 1, "Unexpected design branch history")
    parent = parents[0]["sha"]
    require(api.get("/compare/" + parent + "..." + main).get("status") in ("identical", "ahead"), "Design base is not in main")
    verify_commit(api, package, parent, head)
    added = planned_additions(package, api.tree(main))
    if not pr:
        p = api.post("/pulls", {"title": "Add design candidate " + package["designId"], "head": branch,
                                "base": "main", "body": "Public-safe design only; manifest SHA-256: " + package["manifestSha256"] + ". Not requirement approval or execution authorization.",
                                "draft": False})
        require(p and isinstance(p.get("number"), int), "PR creation not verified")
        pr = api.pr(p["number"])
    number = verify_pr(api, package, pr, head, branch, main, added)
    checkpoint({"state": "PR_OPEN", "pr": number, "head": head, "base": main, "verifiedFiles": len(package["files"])})
    deadline = time.monotonic() + wait_seconds
    while True:
        # Current-base CI must be positively verified; do not silently rebase or force-push.
        require(api.ref("main") == main and api.ref(branch) == head, "Head/base changed; reconcile and retry same package")
        try:
            ci = api.ci(number, head, main, any(p.startswith(TARGET) for p in added))
            break
        except Pending:
            if time.monotonic() >= deadline:
                raise
            time.sleep(min(10, max(0, deadline - time.monotonic())))
    checkpoint({"state": "CI_PASSED", "pr": number, "head": head, "base": main, "ci": ci})
    pr = api.pr(number)
    if pr.get("merged"):
        return verify_merged(api, package, pr, branch)
    require(pr.get("state") == "open" and not pr.get("draft"), "PR no longer open")
    verify_pr(api, package, pr, head, branch, main, added)
    require(api.ref("main") == main and api.ref(branch) == head, "Head/base changed after CI")
    response = api.put(f"/pulls/{number}/merge", {"sha": head, "merge_method": "squash"})
    require(response and response.get("merged"), "GitHub squash merge rejected")
    checkpoint({"state": "MERGED_PENDING_VERIFICATION", "pr": number, "head": head, "ci": ci})
    return verify_merged(api, package, api.pr(number), branch)


def main():
    a = argparse.ArgumentParser(description=__doc__)
    a.add_argument("command", choices=("validate", "publish"))
    a.add_argument("zip", type=Path)
    for key in ("project", "design", "zip-sha256", "manifest-sha256"):
        a.add_argument("--" + key, required=True)
    a.add_argument("--receipt", type=Path, required=True, help="Private durable checkpoint outside repo")
    a.add_argument("--repo", default="huynhngocsonuit2000github/application-factory-knowledge")
    a.add_argument("--repo-id", type=int, default=1488766833)
    a.add_argument("--actor-id", type=int, action="append")
    a.add_argument("--public-safe", action="store_true", help="Operator authorizes this exact package's public design-only publication")
    a.add_argument("--wait-seconds", type=int, default=300)
    args = a.parse_args()
    identity = {"schemaVersion": "1.0", "authorization": "design-candidate-only",
                "projectId": args.project, "designId": args.design,
                "zipSha256": args.zip_sha256, "manifestSha256": args.manifest_sha256}
    state = dict(identity)
    def checkpoint(update):
        state.update(update)
        args.receipt.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile(mode="w", dir=args.receipt.parent, delete=False, encoding="utf-8") as f:
            json.dump(state, f, indent=2)
            f.write("\n")
            temp = f.name
        os.replace(temp, args.receipt)
        print(json.dumps(state), flush=True)
    try:
        require(0 <= args.wait_seconds <= 1800, "Invalid wait duration")
        package = load_package(args.zip, args.project, args.design, args.zip_sha256, args.manifest_sha256)
        checkpoint({"state": "LOCAL_VALIDATED", "manifestPath": package["manifestPath"],
                    "images": package["images"], "screens": package["screens"], "fileCount": len(package["files"])})
        if args.command == "publish":
            require(args.public_safe, "Public-safe operator authorization is required")
            api = GitHub(os.environ.get("FACTORY_DESIGN_TOKEN"), args.repo, args.repo_id, args.actor_id or [120291698])
            checkpoint(publish(api, package, checkpoint, args.wait_seconds))
        return 0
    except Pending as e:
        checkpoint({"state": "PENDING", "reason": str(e)})
        return 2
    except (Blocked, ValueError, KeyError, TypeError, AttributeError, OSError, zipfile.BadZipFile, subprocess.TimeoutExpired) as e:
        # Never expose arbitrary archive bytes, local paths or secrets in a receipt.
        checkpoint({"state": "BLOCKED", "reason": str(e) if isinstance(e, Blocked) else type(e).__name__})
        return 1


if __name__ == "__main__":
    sys.exit(main())
