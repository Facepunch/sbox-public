#!/usr/bin/env python3

"""Tests for SyncPublicRepoFilter.py's shader boundaries, on small synthetic repositories.

Run: python engine/Tools/SboxBuild/Steps/SyncPublicRepoFilterTest.py (needs git and `pip install git-filter-repo`).
"""

import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))

VFX = b"HEADER\n{\n\tDescription = \"private\";\n}\n\nMODES\n{\n\tForward();\n}\n"
SLANG = b"// skin.shader's COMMON block isn't needed here\nimport sbox.surface;\npublic struct Skin {}\n"
SKIN = "game/core/shaders/skin.shader"
UNLIT = "game/core/shaders/unlit.shader"
OURS = "game/core/shaders/ours.shader"

INCLUDES = ["engine/**", "game/**"]
CONFIG_BEFORE = {"include_globs": INCLUDES, "exclude_globs": [SKIN, UNLIT], "path_renames": {}}
CONFIG_AFTER = {"include_globs": INCLUDES, "exclude_globs": [], "slang_shader_globs": [SKIN, UNLIT], "path_renames": {}}

ENV = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@t", GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@t")


def git(repo, *args, data=None):
    return subprocess.run(["git", *args], cwd=repo, env=ENV, input=data, check=True, capture_output=True).stdout


class Repo:
    """A source repository built commit by commit with fixed dates, so filtered hashes are reproducible."""

    def __init__(self, path):
        self.path = path
        self.tick = 0
        os.makedirs(path)
        git(path, "init", "-q", "-b", "main")
        git(path, "config", "core.autocrlf", "false")

    def commit(self, message, files=None, delete=()):
        for name, data in (files or {}).items():
            full = os.path.join(self.path, name)
            os.makedirs(os.path.dirname(full), exist_ok=True)
            with open(full, "wb") as fp:
                fp.write(data)
            git(self.path, "add", name)
        for name in delete:
            git(self.path, "rm", "-q", name)
        return self._commit("commit", "-q", "--allow-empty", "-m", message)

    def merge(self, branch, message, files=None):
        git(self.path, "merge", "-q", "--no-commit", "--no-ff", "-s", "ours", branch)
        for name, data in (files or {}).items():
            with open(os.path.join(self.path, name), "wb") as fp:
                fp.write(data)
            git(self.path, "add", name)
        return self._commit("commit", "-q", "-m", message)

    def _commit(self, *args):
        self.tick += 1
        date = f"{1700000000 + self.tick} +0000"
        subprocess.run(["git", *args], cwd=self.path, check=True, capture_output=True,
                       env=dict(ENV, GIT_AUTHOR_DATE=date, GIT_COMMITTER_DATE=date))
        return git(self.path, "rev-parse", "HEAD").decode().strip()


class ShaderBoundaryTest(unittest.TestCase):
    def setUp(self):
        self.root = tempfile.mkdtemp(prefix="sync-filter-test-")
        self.src = Repo(os.path.join(self.root, "src"))
        s = self.src
        self.c0 = s.commit("root", {"engine/a.cs": b"0", SKIN: VFX, OURS: b"ours 0"})
        self.b1 = s.commit("policy boundary", {"engine/a.cs": b"1"})
        self.c2 = s.commit("private skin edit", {SKIN: VFX + b"// 2\n", "engine/a.cs": b"2"})
        git(s.path, "branch", "master")
        # The Slang boundary is c2, master's tip when main left it: still VFX at the paths
        self.c3 = s.commit("private sources deleted", delete=[SKIN])
        self.b2 = s.commit("slang at the old paths", {SKIN: SLANG, UNLIT: SLANG + b"// unlit\n"})
        self.c5 = s.commit("slang edit", {SKIN: SLANG + b"// 5\n"})
        git(s.path, "checkout", "-q", "master")
        self.m1 = s.commit("master's private skin edit", {SKIN: VFX + b"// m1\n", "engine/m.cs": b"m"})
        git(s.path, "checkout", "-q", "main")
        self.merge = s.merge("master", "merge master into main", {"engine/m.cs": b"m"})
        self.c7 = s.commit("after the merge", {"engine/a.cs": b"7"})

    def tearDown(self):
        shutil.rmtree(self.root, ignore_errors=True)

    def filtered(self, config, refs=("main", "master"), slang=None):
        """Filter a clone holding `refs`; returns (repo, {original commit: filtered commit or None})."""
        name = f"run{len(os.listdir(self.root))}"
        out = os.path.join(self.root, name)
        git(self.root, "init", "-q", "--bare", out)
        git(out, "fetch", "-q", self.src.path, *[f"+refs/heads/{r}:refs/heads/{r}" for r in refs])
        git(out, "symbolic-ref", "HEAD", f"refs/heads/{refs[0]}")
        cfg = os.path.join(self.root, name + ".json")
        with open(cfg, "w") as fp:
            json.dump(config, fp)
        script = ("import json, sys; sys.path.insert(0, sys.argv[1]); import SyncPublicRepoFilter as f; "
                  "f.filter_repository(json.load(open(sys.argv[2])), sys.argv[3], sys.argv[4])")
        result = subprocess.run([sys.executable, "-c", script, HERE, cfg, self.b1, slang or self.c2],
                                cwd=out, env=ENV, capture_output=True, text=True)
        if result.returncode != 0:
            raise RuntimeError(result.stderr)
        mapping = {}
        with open(os.path.join(out, "filter-repo", "commit-map")) as fp:
            for line in fp.read().split("\n")[1:]:
                if line:
                    old, new = line.split()
                    mapping[old] = None if set(new) == {"0"} else new
        return out, mapping

    def blob(self, repo, commit, path):
        if commit is None:  # pruned: it changed nothing published
            return None
        entry = git(repo, "ls-tree", commit, "--", path).split()
        return git(repo, "cat-file", "blob", entry[2].decode()) if entry else None

    def test_published_history_keeps_its_commits(self):
        # m1 descends from the boundary but has only VFX at the paths: it filters as when they were hidden
        before_repo, before = self.filtered(CONFIG_BEFORE)
        after_repo, after = self.filtered(CONFIG_AFTER)
        for commit in (self.c0, self.b1, self.c2, self.c3, self.m1):
            self.assertEqual(before[commit], after[commit], commit)
        self.assertEqual(git(before_repo, "rev-parse", "master"), git(after_repo, "rev-parse", "master"))
        self.assertNotEqual(before[self.b2], after[self.b2])

    def test_paths_hidden_up_to_the_boundary_and_visible_after(self):
        repo, mapping = self.filtered(CONFIG_AFTER)
        for commit in (self.c0, self.b1, self.c2, self.c3, self.m1):
            self.assertIsNone(self.blob(repo, mapping[commit], SKIN), commit)
        self.assertEqual(self.blob(repo, mapping[self.b1], OURS), b"ours 0")
        self.assertEqual(self.blob(repo, mapping[self.b2], SKIN), SLANG)
        self.assertEqual(self.blob(repo, mapping[self.b2], UNLIT), SLANG + b"// unlit\n")
        for commit in (self.c5, self.merge, self.c7):
            self.assertEqual(self.blob(repo, mapping[commit], SKIN), SLANG + b"// 5\n", commit)
        self.assertEqual(self.blob(repo, mapping[self.c7], "engine/m.cs"), b"m")
        self.assertNoVfx(repo)

    def test_squash_onto_master_publishes_the_paths(self):
        git(self.src.path, "checkout", "-q", "master")
        squash = self.src.commit("squash main", {SKIN: SLANG, UNLIT: SLANG + b"// unlit\n"})
        _, before = self.filtered(CONFIG_BEFORE, refs=("master",))
        repo, after = self.filtered(CONFIG_AFTER, refs=("master",))
        self.assertEqual(before[self.m1], after[self.m1])
        self.assertIsNone(self.blob(repo, after[self.m1], SKIN))
        self.assertEqual(self.blob(repo, after[squash], SKIN), SLANG)
        self.assertEqual(self.blob(repo, after[squash], UNLIT), SLANG + b"// unlit\n")
        self.assertNoVfx(repo)

    def test_branch_without_the_boundary_hides_the_paths(self):
        before_repo, _ = self.filtered(CONFIG_BEFORE, refs=("master",))
        after_repo, after = self.filtered(CONFIG_AFTER, refs=("master",), slang=self.b2)
        self.assertEqual(git(before_repo, "rev-parse", "master"), git(after_repo, "rev-parse", "master"))
        self.assertIsNone(self.blob(after_repo, after[self.m1], SKIN))

    def test_unchanged_paths_after_the_boundary_come_from_the_tree(self):
        # c5's delta lacks unlit.shader, which it doesn't touch: it comes from c5's full tree
        repo, mapping = self.filtered(CONFIG_AFTER, slang=self.b2)
        self.assertIsNone(self.blob(repo, mapping[self.b2], SKIN))
        self.assertIsNone(self.blob(repo, mapping[self.b2], UNLIT))
        self.assertEqual(self.blob(repo, mapping[self.c5], SKIN), SLANG + b"// 5\n")
        self.assertEqual(self.blob(repo, mapping[self.c5], UNLIT), SLANG + b"// unlit\n")

    def test_vfx_over_a_published_shader_deletes_it(self):
        back = self.src.commit("private source back at the old path", {SKIN: VFX})
        repo, mapping = self.filtered(CONFIG_AFTER)
        self.assertIsNone(self.blob(repo, mapping[back], SKIN))
        self.assertEqual(self.blob(repo, mapping[back], UNLIT), SLANG + b"// unlit\n")
        self.assertNoVfx(repo)

    def assertNoVfx(self, repo):
        """No VFX blob anywhere in the filtered history, at any path."""
        for line in git(repo, "rev-list", "--all", "--objects").decode().splitlines():
            oid = line.split()[0]
            if git(repo, "cat-file", "-t", oid).strip() == b"blob":
                self.assertNotIn(b"HEADER", git(repo, "cat-file", "blob", oid), line)

if __name__ == "__main__":
    unittest.main()
