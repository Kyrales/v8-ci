"""Real Bash/filesystem regression tests; no Docker daemon or live server is used.

Windows: docker run --rm --network none -v "${PWD}:/repo:ro" --entrypoint python3 rust:1.98 /repo/tests/shell/test_input_promotion.py
Linux: python3 tests/shell/test_input_promotion.py
"""
import hashlib
import os
from pathlib import Path
import shlex
import subprocess
import tempfile
import time
import unittest

TEMPLATE = Path(__file__).resolve().parents[2] / "gui/V8Ci.Gui/Assets/Docker/remote-image-build.template"
OWNER = "a" * 64


class InputPromotionTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.inputs = self.root / "inputs"
        self.inputs.mkdir()
        self.project = self.inputs / "project"
        self.counter = 0

    def script(self, promotions=None, owner=OWNER, fail_build=False, cache_cleanup="", image_owner="-"):
        self.counter += 1
        work = self.root / str(self.counter)
        (work / "context/inputs").mkdir(parents=True)
        (work / "builder").mkdir()
        (work / "context/inputs/platform.run").write_text("new platform")
        (work / "context/inputs/edt.tar").write_text("new edt")
        for name in ("base.dt", "1Cv8.1CD"):
            (work / "context/inputs" / name).write_bytes(b"fresh base")
        runner = work / "context/inputs/v8-runner"
        runner.write_text("#!/bin/sh\necho 'v8-runner 1.2.3'\n")
        runner.chmod(0o700)
        (work / "context/v8-ci").write_text("cli")
        (work / "context/Dockerfile").write_text("runner={{RUNNER_PLACEHOLDER}}")
        quote = shlex.quote
        self.platform = self.project / "platform/8.5/platform.run"
        self.edt = self.project / "edt/2026/edt.tar"
        if promotions is None:
            promotions = f"promote context/inputs/platform.run {quote(str(self.platform))}\npromote context/inputs/edt.tar {quote(str(self.edt))}\npromote context/inputs/v8-runner {quote(str(self.project / 'v8-runner/main/v8-runner'))} 700"
        fake = '''
fake_docker() {
    case "$1" in
        buildx) mkdir -p runner-out; printf '%040d' 0 > runner-out/commit; printf 'v8-runner 1.2.3' > runner-out/version; printf runner > runner-out/v8-runner; chmod 700 runner-out/v8-runner ;;
        build) ''' + ("return 47" if fail_build else ":") + ''' ;;
        run) : ;;
        image) if [[ $2 == inspect ]]; then printf '%s' ''' + shlex.quote(image_owner) + '''; else touch candidate-removed; fi ;;
        *) return 99 ;;
    esac
}
'''
        replacements = {
            "ID": "test", "REFERENCE": "test", "BASE_IMAGE": "test", "DOCKER": "fake_docker",
            "REPOSITORY": "test", "REVISION": "main", "RUNNER_PLACEHOLDER": "runner_version",
            "OVERLAY": "", "IMAGE_IDENTITY": "printf 'sha256:%064d test' 0", "VERIFY_IMAGE": "true",
            "VERIFY_BASE": "", "PUBLISH": "", "PROMOTE": promotions,
            "INPUTS_BASE": quote(str(self.inputs)), "INPUT_OWNER": quote(owner),
            "LEGACY_BASE_INPUTS": quote(str(self.root / "legacy")),
            "INPUT_LOCK": quote(str(self.root / "locks/inputs.lock")),
            "RUNNER_COMMIT": "-", "RUNNER_VERSION": "-", "RUNNER_SHA": "-",
            "OFFLINE_SYSTEM": "", "SONAR_SCANNER": "", "BUILD_ARGUMENTS": "", "ROLLBACK_MANIFEST": "",
            "CACHE_CLEANUP": cache_cleanup,
        }
        script = TEMPLATE.read_text()
        for name, value in replacements.items():
            script = script.replace("{{" + name + "}}", value)
        script = script.replace("umask 077", "umask 077\n" + fake, 1)
        path = work / "build.sh"
        path.write_text(script)
        return path

    def run_script(self, script, success=True):
        result = subprocess.run(["bash", str(script), "-"], capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, success, result.stdout + result.stderr)
        return result

    def seed(self):
        self.platform.parent.mkdir(parents=True, exist_ok=True)
        self.platform.write_text("old platform")

    def test_cache_cleanup_runs_after_success_and_failure(self):
        for fail in (False, True):
            cache = self.root / "disposable-installer"
            cache.write_bytes(b"cached installer")
            script = self.script(fail_build=fail, cache_cleanup="rm -f -- " + shlex.quote(str(cache)))
            self.run_script(script, success=not fail)
            self.assertFalse(cache.exists())

    def test_failed_build_removes_only_its_owned_candidate(self):
        for owner in ('test', 'another-operation'):
            script = self.script(fail_build=True, image_owner=owner)
            self.run_script(script, success=False)
            self.assertEqual((script.parent / 'candidate-removed').exists(), owner == 'test')

    def test_successful_repeat_replaces_same_paths_and_preserves_snapshot(self):
        script = self.script()
        self.seed()
        snapshot = self.root / "snapshot"
        os.link(self.platform, snapshot)
        self.run_script(script)
        self.assertEqual(self.platform.read_text(), "new platform")
        self.assertEqual(snapshot.read_text(), "old platform")
        self.assertEqual((self.project / "v8-runner/main/v8-runner").stat().st_mode & 0o777, 0o700)
        self.run_script(self.script())
        self.assertEqual(self.platform.read_text(), "new platform")
        self.assertEqual(list(self.inputs.rglob(".input.*")), [])

    def test_failure_after_replacement_restores_original_and_removes_new_file(self):
        script = self.script()
        self.seed()
        replaced = script.parent / "replaced"
        script.write_text(script.read_text().replace("stage=complete; state succeeded", "[[ $(cat -- " + shlex.quote(str(self.platform)) + ") == 'new platform' ]]\ntouch " + shlex.quote(str(replaced)) + "\nfalse\nstage=complete; state succeeded"))
        self.run_script(script, success=False)
        self.assertTrue(replaced.exists(), "failure must happen after the successful replacement")
        self.assertEqual(self.platform.read_text(), "old platform")
        self.assertFalse(self.edt.exists())

    def test_second_promotion_failure_rolls_back_first_replacement(self):
        script = self.script()
        self.seed()
        self.edt.parent.mkdir(parents=True)
        self.edt.mkdir()  # A directory cannot be replaced by an input file.
        self.run_script(script, success=False)
        self.assertEqual(self.platform.read_text(), "old platform")
        self.assertTrue(self.edt.is_dir())

    def test_terminal_status_failure_rolls_back_saved_inputs(self):
        script = self.script()
        self.seed()
        script.write_text(script.read_text().replace(
            "stage=complete; state succeeded",
            "stage=complete; mkdir status.tmp; state succeeded"))
        self.run_script(script, success=False)
        self.assertEqual(self.platform.read_text(), "old platform")
        self.assertFalse(self.edt.exists())

    def test_scope_lock_serializes_through_rollback_and_terminal_state(self):
        first = self.script()
        self.seed()
        entered = self.root / "entered"
        release = self.root / "release"
        second_entered = self.root / "second-entered"
        first.write_text(first.read_text().replace(
            "stage=complete; state succeeded",
            "touch " + shlex.quote(str(entered)) + "; while [[ ! -e " + shlex.quote(str(release)) + " ]]; do sleep 0.02; done; false"))
        second = self.script()
        second.write_text(second.read_text().replace(
            "stage=complete; state succeeded", "touch " + shlex.quote(str(second_entered)) + "; stage=complete; state succeeded"))
        a = subprocess.Popen(["bash", str(first), "-"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        b = None
        try:
            deadline = time.monotonic() + 5
            while not entered.exists() and time.monotonic() < deadline:
                time.sleep(0.02)
            self.assertTrue(entered.exists(), "first publisher did not reach its transaction barrier")
            b = subprocess.Popen(["bash", str(second), "-"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                status = second.parent / "status"
                if status.exists() and "save-inputs" in status.read_text():
                    break
                time.sleep(0.02)
            self.assertTrue(status.exists() and "save-inputs" in status.read_text())
            time.sleep(0.1)
            self.assertIsNone(b.poll(), "second publisher bypassed the lock")
            self.assertFalse(second_entered.exists())
            release.touch()
            self.assertNotEqual(a.wait(timeout=5), 0)
            self.assertEqual(b.wait(timeout=5), 0)
            self.assertEqual(self.platform.read_text(), "new platform")
            self.assertTrue(second_entered.exists())
        finally:
            for process in (a, b):
                if process is not None and process.poll() is None:
                    process.kill()
                    process.wait()

    def test_inherited_worker_lock_survives_waiting_and_promotion(self):
        import fcntl

        script = self.script()
        worker_lock = self.root / "worker.lock"
        input_lock = self.root / "locks/inputs.lock"
        input_lock.parent.mkdir(exist_ok=True)
        waiting = self.root / "waiting"
        entered = self.root / "promoting"
        release = self.root / "release"
        script.write_text(script.read_text().replace(
            "umask 077", "umask 077\nflock() { if [[ $1 == -x ]]; then touch " + shlex.quote(str(waiting)) + "; fi; command flock \"$@\"; }", 1).replace(
            "stage=complete; state succeeded",
            "touch " + shlex.quote(str(entered)) + "; while [[ ! -e " + shlex.quote(str(release)) + " ]]; do sleep 0.02; done; stage=complete; state succeeded"))
        with input_lock.open("w") as held:
            fcntl.flock(held, fcntl.LOCK_EX)
            # This matches the detached launcher: exec keeps the exact worker fd
            # alive in the full template process, with no parent retaining it.
            launcher = 'exec 9>"$1"; flock -n 9 || exit 99; exec bash "$2" -'
            process = subprocess.Popen(["bash", "-c", launcher, "launcher", str(worker_lock), str(script)],
                                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try:
                deadline = time.monotonic() + 5
                while not waiting.exists() and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertTrue(waiting.exists(), "worker did not reach the input lock")
                probe = subprocess.run(["flock", "-n", str(worker_lock), "true"])
                self.assertEqual(probe.returncode, 1, "worker lock was released while waiting for the input lock")
                fcntl.flock(held, fcntl.LOCK_UN)
                deadline = time.monotonic() + 5
                while not entered.exists() and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertTrue(entered.exists(), "worker did not reach the promotion barrier")
                probe = subprocess.run(["flock", "-n", str(worker_lock), "true"])
                self.assertEqual(probe.returncode, 1, "worker lock was released during promotion")
                release.touch()
                self.assertEqual(process.wait(timeout=5), 0)
                probe = subprocess.run(["flock", "-n", str(worker_lock), "true"])
                self.assertEqual(probe.returncode, 0, "worker lock remained held after worker exit")
            finally:
                if process.poll() is None:
                    process.kill()
                    process.wait()

    def test_cross_filesystem_source_uses_copy_then_atomic_replacement(self):
        script = self.script()
        self.seed()
        with tempfile.TemporaryDirectory(dir="/dev/shm") as cross_directory:
            source = Path(cross_directory) / "platform.run"
            source.write_text("cross filesystem")
            script.write_text(script.read_text().replace(
                "promote context/inputs/platform.run ", "promote " + shlex.quote(str(source)) + " "))
            self.run_script(script)
            self.assertEqual(self.platform.read_text(), "cross filesystem")
            self.assertEqual(source.read_text(), "cross filesystem")

    def test_failed_build_changes_no_saved_files(self):
        script = self.script(fail_build=True)
        self.seed()
        self.run_script(script, success=False)
        self.assertEqual(self.platform.read_text(), "old platform")
        self.assertFalse((self.project / ".v8-ci-owner").exists())

    def test_symlink_destination_is_rejected_without_changing_target(self):
        script = self.script()
        self.seed()
        self.platform.unlink()
        target = self.root / "outside"
        target.write_text("outside")
        self.platform.symlink_to(target)
        self.run_script(script, success=False)
        self.assertEqual(target.read_text(), "outside")
        self.assertTrue(self.platform.is_symlink())

    def test_symlink_parent_is_rejected(self):
        script = self.script()
        self.project.mkdir()
        outside = self.root / "outside"
        outside.mkdir()
        (self.project / "platform").symlink_to(outside)
        self.run_script(script, success=False)
        self.assertEqual(list(outside.iterdir()), [])

    def test_symlink_owner_marker_is_rejected(self):
        script = self.script()
        self.project.mkdir()
        outside = self.root / "owner"
        outside.write_text(OWNER)
        (self.project / ".v8-ci-owner").symlink_to(outside)
        self.run_script(script, success=False)
        self.assertFalse(self.platform.exists())
        self.assertEqual(outside.read_text(), OWNER)

    def test_other_owner_cannot_replace_project(self):
        self.run_script(self.script())
        self.platform.write_text("keep")
        self.run_script(self.script(owner="b" * 64), success=False)
        self.assertEqual(self.platform.read_text(), "keep")
        self.assertEqual((self.project / ".v8-ci-owner").read_text().strip(), OWNER)

    def test_base_replacement_ignores_existing_owner_and_keeps_marker(self):
        for owner in (None, OWNER, "b" * 64, "legacy-owner"):
            with self.subTest(owner=owner):
                destination = self.project / "base/ib_extend/1Cv8.1CD"
                destination.parent.mkdir(parents=True, exist_ok=True)
                marker = self.project / ".v8-ci-owner"
                marker.unlink(missing_ok=True)
                if owner is not None:
                    marker.write_text(owner)
                destination.write_bytes(b"old base")
                promotion = f"promote context/inputs/1Cv8.1CD {shlex.quote(str(destination))} 600 base"
                self.run_script(self.script(promotion))
                self.assertEqual(destination.read_bytes(), b"fresh base")
                self.assertEqual(marker.read_text() if marker.exists() else None, owner)
                destination.write_bytes(b"previous successful base")
                self.run_script(self.script(promotion + "\nfalse"), success=False)
                self.assertEqual(destination.read_bytes(), b"previous successful base")

    def test_base_writers_with_different_scopes_share_the_input_lock(self):
        destination = self.project / "base/base.dt"
        promotion = f"promote context/inputs/base.dt {shlex.quote(str(destination))} 600 base"
        first = self.script(promotion, owner="a" * 64)
        second = self.script(promotion, owner="b" * 64)
        (second.parent / "context/inputs/base.dt").write_bytes(b"second user base")
        entered = self.root / "first-entered"
        release = self.root / "release-first"
        first.write_text(first.read_text().replace("stage=complete; state succeeded",
            "touch " + shlex.quote(str(entered)) + "; while [[ ! -e " + shlex.quote(str(release)) + " ]]; do sleep 0.02; done; stage=complete; state succeeded"))
        a = subprocess.Popen(["bash", str(first), "-"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        b = None
        try:
            deadline = time.monotonic() + 5
            while not entered.exists() and time.monotonic() < deadline:
                time.sleep(0.02)
            self.assertTrue(entered.exists())
            b = subprocess.Popen(["bash", str(second), "-"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            deadline = time.monotonic() + 5
            while time.monotonic() < deadline:
                status = second.parent / "status"
                if status.exists() and "save-inputs" in status.read_text():
                    break
                time.sleep(0.02)
            self.assertTrue(status.exists() and "save-inputs" in status.read_text())
            time.sleep(0.1)
            self.assertIsNone(b.poll(), "the second user's writer bypassed inputs.lock")
            self.assertEqual(destination.read_bytes(), b"fresh base")
            release.touch()
            self.assertEqual(a.wait(timeout=5), 0)
            self.assertEqual(b.wait(timeout=5), 0)
            self.assertEqual(destination.read_bytes(), b"second user base")
        finally:
            release.touch()
            for process in (a, b):
                if process is not None and process.poll() is None:
                    process.kill()
                    process.wait()

    def test_retained_base_publishes_and_rolls_back_at_the_same_path(self):
        for relative in ("base/base.dt", "base/ib/1Cv8.1CD"):
            with self.subTest(relative=relative):
                destination = self.project / relative
                destination.parent.mkdir(parents=True, exist_ok=True)
                marker = self.project / ".v8-ci-owner"
                marker.write_text(OWNER)
                destination.write_bytes(b"old base")
                promotions = f"promote context/inputs/{destination.name} {shlex.quote(str(destination))} 600 {OWNER}"
                failed = self.script(promotions + "\nfalse")
                self.run_script(failed, success=False)
                self.assertEqual(destination.read_bytes(), b"old base")
                self.run_script(self.script(promotions))
                self.assertEqual(hashlib.sha256(destination.read_bytes()).digest(), hashlib.sha256(b"fresh base").digest())
                inode = destination.stat().st_ino
                self.run_script(self.script(promotions))
                self.assertEqual(destination.stat().st_ino, inode)
                marker.write_text("b" * 64)
                self.run_script(self.script(promotions), success=False)
                self.assertEqual(destination.stat().st_ino, inode)

    def test_retained_legacy_base_is_replaced_under_its_scoped_directory(self):
        destination = self.root / "legacy" / ("a" * 32) / "base.dt"
        destination.parent.mkdir(parents=True)
        destination.write_bytes(b"old base")
        promotions = f"promote context/inputs/base.dt {shlex.quote(str(destination))} 600 -"
        self.run_script(self.script(promotions))
        self.assertEqual(destination.read_bytes(), b"fresh base")


if __name__ == "__main__":
    unittest.main(verbosity=2)
