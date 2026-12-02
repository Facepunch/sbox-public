#!/usr/bin/env python3

"""s&box public repository filtering helpers."""

import argparse
import json
import posixpath
import re
import subprocess
import sys
from pathlib import PurePosixPath
from typing import Dict, Iterable, List, Optional, Set
import git_filter_repo as fr

_LFS_POINTER_PREFIX = b"version https://git-lfs.github.com/spec/v1"

SHADER_POLICY_BOUNDARY = "2f5eac37b6314c3ac604fcf867ea42c60da91ebb"

# Frozen from SyncPublicRepo.cs at SHADER_POLICY_BOUNDARY^, not current config.
# Future visibility expansions also need forward-only boundaries; changing the
# timeless filename policy alone rewrites already-published history.
LEGACY_SHADER_ALLOWLIST = (
    "game/core/shaders/**/vr_*",
    "game/core/shaders/**/*.hlsl",
    "game/core/shaders/**/*.shader_c",
    "game/core/shaders/common.fxc",
    "game/core/shaders/common_samplers.fxc",
    "game/core/shaders/descriptor_set_support.fxc",
    "game/core/shaders/system.fxc",
    "game/core/shaders/tiled_culling.hlsl",
    "game/core/shaders/skinning_cs.shader",
    "game/core/shaders/yuv_resolve.shader",
    "game/core/shaders/sbox_pixel.fxc",
    "game/core/shaders/sbox_shared.fxc",
    "game/core/shaders/sbox_vertex.fxc",
)

# The first commit whose core shaders at the private VFX sources' old paths (skin.shader, unlit.shader, tools_*.shader,
# ...) are our own Slang. The config's "slang_shader_globs" are hidden before it and visible from it on, so history
# published before it keeps its commits. Only a branch containing it publishes them; master hides them throughout.
SLANG_SHADER_BOUNDARY = "88d615bdfaed9ff1a030a70e91d424d3c254fb5c"

# A VFX source's top-level blocks. No Slang shader has these, and every private VFX source does.
_VFX_BLOCK = re.compile(rb"^[ \t]*(?:HEADER|MODES|FEATURES|COMMON)[ \t]*(?:\{|\r?$)", re.M)


def _is_vfx(data: bytes) -> bool:
    return _VFX_BLOCK.search(data) is not None


class FilenameFilter:
    """Applies include/exclude rules and renames."""

    def __init__(self, config: Dict[str, object]) -> None:
        self._include_globs = tuple(_normalise_glob(p) for p in config.get("include_globs", []) or [])
        self._exclude_globs = tuple(_normalise_glob(p) for p in config.get("exclude_globs", []) or [])

        renames = config.get("path_renames", {}) or {}
        self._rename_targets: Dict[str, str] = {
            _normalise_path(src): str(dest)
            for src, dest in renames.items()
        }

    def __call__(self, filename: bytes) -> Optional[bytes]:
        path_text = filename.decode("utf-8", "ignore")
        normalised = _normalise_path(path_text)
        path = PurePosixPath(normalised)

        allowed = _matches_any_glob(path, self._include_globs)

        if allowed and _matches_any_glob(path, self._exclude_globs):
            allowed = False

        if not allowed:
            return None

        rename_target = self._rename_targets.get(normalised)
        if rename_target:
            return rename_target.encode("utf-8")

        return filename


class ShaderPolicyFilter:
    """Gate shader visibility by original ancestry and import the boundary tree."""

    def __init__(self, filename_filter, boundary=SHADER_POLICY_BOUNDARY) -> None:
        self._boundary = boundary.encode("ascii")
        history = subprocess.check_output(
            ["git", "rev-list", "--reverse", "--topo-order", "--parents", "--all"]
        ).splitlines()
        if not any(line.split()[0] == self._boundary for line in history):
            raise RuntimeError(
                f"Shader policy boundary {boundary} is not reachable/included in the filter history; "
                "restore history containing the boundary before filtering."
            )

        self._modern_commits = set()
        for line in history:
            commit, *parents = line.split()
            # Master's published history is linear; a Steam branch's has merges. A merge
            # within one policy filters its delta like any commit, but one crossing the
            # boundary needs tree reconciliation, not just filtering deltas: reject it.
            if len(parents) > 1:
                modern = [p in self._modern_commits for p in parents]
                if any(modern) and not all(modern):
                    raise RuntimeError(
                        f"Shader policy filtering does not support merges across the policy boundary ({commit.decode()}); "
                        "policy-crossing merges require explicit tree reconciliation."
                    )
            if commit == self._boundary or any(p in self._modern_commits for p in parents):
                self._modern_commits.add(commit)

        self._imports = []
        self._blob_data = {}
        # Read the complete B tree and its blobs before fast-export/fast-import
        # start. Unchanged files will not appear in B's delta, and HEAD is wrong.
        tree = subprocess.check_output(["git", "ls-tree", "-rz", boundary])
        for entry in tree.split(b"\0"):
            if not entry:
                continue
            info, filename = entry.split(b"\t", 1)
            mode, kind, oid = info.split()
            if not self._new_shader(filename):
                continue
            target = filename_filter(filename)
            if target is None:
                continue
            if kind != b"blob":
                raise RuntimeError(f"Unsupported shader tree entry at boundary: {filename!r} ({kind!r})")
            self._imports.append((target, mode, oid))
            if oid not in self._blob_data:
                self._blob_data[oid] = subprocess.check_output(["git", "cat-file", "blob", oid.decode()])

    @staticmethod
    def _new_shader(filename: bytes) -> bool:
        path = _normalise_path(filename.decode("utf-8", "ignore"))
        return path.startswith("game/core/shaders/") and not _matches_any_glob(
            PurePosixPath(path), LEGACY_SHADER_ALLOWLIST
        )

    def filter_commit(self, commit, repo_filter) -> None:
        # Filename callbacks are cached, so they must remain epoch-independent.
        if commit.original_id not in self._modern_commits:
            commit.file_changes = [c for c in commit.file_changes if not self._new_shader(c.filename)]
        elif commit.original_id == self._boundary:
            marks = {}
            for oid, data in self._blob_data.items():
                blob = fr.Blob(data)
                # Default insertion runs the blob callback, including LFS and
                # symlink detection. Raw OIDs would bypass mark-based stripping.
                repo_filter.insert(blob)
                marks[oid] = blob.id
            changes = {c.filename: c for c in commit.file_changes}
            for filename, mode, oid in self._imports:
                changes[filename] = fr.FileChange(b"M", filename, marks[oid], mode)
            commit.file_changes = [c for _, c in sorted(changes.items())]


class ForwardVisibilityFilter:
    """Paths hidden before a boundary commit and visible from it on.

    Hiding happens per commit, not in the (cached, epoch-independent) filename filter, so commits that don't descend
    from the boundary filter exactly as when the paths were excluded outright: published history keeps its hashes. A
    branch without the boundary hides the paths throughout. A visible commit whose first parent isn't (the boundary,
    or a merge bringing it in) takes the paths from its full tree, since its delta lacks unchanged ones. A VFX source at
    one of the paths in a visible commit stops the filter: those are private wherever they appear.
    """

    def __init__(self, globs, filename_filter, boundary=SLANG_SHADER_BOUNDARY) -> None:
        self._globs = tuple(_normalise_glob(p) for p in globs)
        self._vfx_blobs: Set[int] = set()
        self._visible_commits = set()
        self._imports = {}
        self._blob_data = {}
        if not self._globs:
            return

        boundary_id = boundary.encode("ascii")
        history = subprocess.check_output(
            ["git", "rev-list", "--reverse", "--topo-order", "--parents", "--all"]
        ).splitlines()
        crossings = []
        for line in history:
            commit, *parents = line.split()
            if commit == boundary_id or any(p in self._visible_commits for p in parents):
                self._visible_commits.add(commit)
                if not parents or parents[0] not in self._visible_commits:
                    crossings.append(commit)

        for commit in crossings:
            imports = []
            tree = subprocess.check_output(["git", "ls-tree", "-rz", commit.decode("ascii")])
            for entry in tree.split(b"\0"):
                if not entry:
                    continue
                info, filename = entry.split(b"\t", 1)
                mode, kind, oid = info.split()
                if not self.matches(filename):
                    continue
                target = filename_filter(filename)
                if target is None:
                    continue
                if kind != b"blob":
                    raise RuntimeError(f"Unsupported tree entry at {commit.decode()}: {filename!r} ({kind!r})")
                if oid not in self._blob_data:
                    data = subprocess.check_output(["git", "cat-file", "blob", oid.decode()])
                    if _is_vfx(data):
                        raise RuntimeError(f"VFX source at {filename.decode()} in {commit.decode()}, which publishes it")
                    self._blob_data[oid] = data
                imports.append((target, mode, oid))
            self._imports[commit] = imports

    def matches(self, filename: bytes) -> bool:
        path = _normalise_path(filename.decode("utf-8", "ignore"))
        return _matches_any_glob(PurePosixPath(path), self._globs)

    def is_visible(self, commit_id: bytes) -> bool:
        return commit_id in self._visible_commits

    def blob_callback(self, blob, _metadata) -> None:
        if self._visible_commits and _is_vfx(blob.data):
            self._vfx_blobs.add(blob.id)

    def filter_commit(self, commit, repo_filter) -> None:
        if not self._globs:
            return
        if commit.original_id not in self._visible_commits:
            commit.file_changes = [c for c in commit.file_changes if not self.matches(c.filename)]
            return

        for change in commit.file_changes:
            if change.type == b"M" and change.blob_id in self._vfx_blobs and self.matches(change.filename):
                raise RuntimeError(
                    f"VFX source at {change.filename.decode()} in {commit.original_id.decode()}, which publishes it"
                )

        imports = self._imports.get(commit.original_id)
        if imports:
            changes = {c.filename: c for c in commit.file_changes}
            marks = {}
            added = False
            for filename, mode, oid in imports:
                if filename in changes:
                    continue
                if oid not in marks:
                    blob = fr.Blob(self._blob_data[oid])
                    repo_filter.insert(blob)
                    marks[oid] = blob.id
                changes[filename] = fr.FileChange(b"M", filename, marks[oid], mode)
                added = True
            if added:
                commit.file_changes = [c for _, c in sorted(changes.items())]


class LfsPointerFilter:
    """Strips LFS pointer blobs and dangling symlinks from commits."""

    def __init__(self) -> None:
        self._lfs_blob_ids: Set[int] = set()
        self._symlink_targets: Dict[int, str] = {}
        self._stripped_paths: Set[str] = set()

    def blob_callback(self, blob, _metadata) -> None:
        if blob.data.startswith(_LFS_POINTER_PREFIX):
            self._lfs_blob_ids.add(blob.id)
        elif len(blob.data) < 512:
            try:
                self._symlink_targets[blob.id] = blob.data.decode("utf-8").rstrip("\n")
            except UnicodeDecodeError:
                pass

    def strip_lfs_from_commit(self, commit) -> None:
        original = commit.file_changes

        stripped_this_commit: Set[str] = set()
        after_lfs = []
        for change in original:
            if change.blob_id in self._lfs_blob_ids:
                stripped_this_commit.add(change.filename.decode("utf-8", "replace"))
                continue
            after_lfs.append(change)

        filtered = []
        for change in after_lfs:
            if change.mode == b"120000" and change.blob_id in self._symlink_targets:
                target = self._symlink_targets[change.blob_id]
                symlink_dir = PurePosixPath(change.filename.decode("utf-8", "replace")).parent
                resolved = posixpath.normpath(str(symlink_dir / target))
                if resolved in stripped_this_commit:
                    stripped_this_commit.add(change.filename.decode("utf-8", "replace"))
                    continue
            filtered.append(change)

        self._stripped_paths.update(stripped_this_commit)
        commit.file_changes = filtered

    def log_summary(self) -> None:
        print(f"[LfsPointerFilter] Detected {len(self._lfs_blob_ids)} LFS pointer blob(s)")
        print(f"[LfsPointerFilter] Stripped {len(self._stripped_paths)} unique path(s) from history")
        if self._stripped_paths:
            for path in sorted(self._stripped_paths):
                print(f"  - {path}")


class BaselineCommitCallback:
    """Rewrites the root commit metadata."""

    _base_message = (
        "Open source release\n\n"
        "This commit imports the C# engine code and game files, excluding C++ source code."
    )

    def __call__(self, commit, metadata) -> None:
        if commit.parents:
            return

        commit.message = self._base_message.encode("utf-8")
        commit.message += b"\n\n[Source-Commit: " + commit.original_id + b"]\n"
        commit.author_name = b"s&box team"
        commit.author_email = b"sboxbot@facepunch.com"
        commit.committer_name = b"s&box team"
        commit.committer_email = b"sboxbot@facepunch.com"


def _normalise_path(value: str) -> str:
    return value.replace("\\", "/").lower()


def _normalise_glob(pattern: str) -> str:
    return _normalise_path(pattern or "")


def _matches_any_glob(path: PurePosixPath, patterns: Iterable[str]) -> bool:
    for glob in patterns:
        if path.full_match(glob):
            return True
    return False


def filter_repository(config, boundary=SHADER_POLICY_BOUNDARY, slang_boundary=SLANG_SHADER_BOUNDARY) -> None:
    filename_filter = FilenameFilter(config)
    slang_filter = ForwardVisibilityFilter(config.get("slang_shader_globs", []) or [], filename_filter, slang_boundary)
    if slang_filter.is_visible(boundary.encode("ascii")):
        raise RuntimeError(f"The Slang shader boundary {slang_boundary} must come after the shader policy boundary {boundary}.")
    # The policy boundary's tree predates the Slang one: it imports none of the paths hidden before it.
    shader_filter = ShaderPolicyFilter(lambda f: None if slang_filter.matches(f) else filename_filter(f), boundary)
    baseline_callback = BaselineCommitCallback()
    lfs_filter = LfsPointerFilter()

    def blob_callback(blob, metadata):
        lfs_filter.blob_callback(blob, metadata)
        slang_filter.blob_callback(blob, metadata)

    def commit_callback(commit, metadata):
        shader_filter.filter_commit(commit, repo_filter)
        slang_filter.filter_commit(commit, repo_filter)
        lfs_filter.strip_lfs_from_commit(commit)
        baseline_callback(commit, metadata)

    options = fr.FilteringOptions.parse_args([], error_on_empty=False)
    options.force = True

    repo_filter = fr.RepoFilter(
        options,
        blob_callback=blob_callback,
        filename_callback=filename_filter,
        commit_callback=commit_callback,
    )

    repo_filter.run()
    lfs_filter.log_summary()


def main(argv: Optional[List[str]] = None) -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", required=True)
    args = parser.parse_args(argv)

    with open(args.config, "r", encoding="utf-8") as fp:
        config = json.load(fp)

    try:
        filter_repository(config)
    except RuntimeError as ex:
        parser.exit(1, f"Shader policy filter failed: {ex}\n")
    return 0

if __name__ == "__main__":
    sys.exit(main())
