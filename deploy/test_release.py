import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import release


class DeploymentTests(unittest.TestCase):
    def setUp(self):
        old = os.getcwd()
        root = tempfile.TemporaryDirectory()
        self.addCleanup(root.cleanup)
        self.addCleanup(os.chdir, old)
        os.chdir(root.name)
        Path("compose.yaml").write_text("old")

    def test_rejected_jobs(self):
        run = {"head_sha": "new", "head_branch": "main", "status": "completed",
               "head_repository": {"full_name": release.REPO}, "conclusion": "success",
               "event": "push", "id": 1}
        with patch("release.github", side_effect=[{"workflow_runs": [run]}, {"jobs": []}]):
            with self.assertRaisesRegex(RuntimeError, "Missing successful"):
                release.approved("new")

    def test_success_and_rollback_state(self):
        with patch("release.activate", side_effect=release.COMPOSE.write_text):
            release.switch("old", "new", "sha")
        self.assertEqual(release.COMPOSE.read_text(), "new")
        self.assertEqual(release.PREVIOUS.read_text(), "old")
        self.assertFalse(release.PENDING.exists())

    def test_failed_swagger_export_reverts_images_and_blocks_retry(self):
        with patch("release.run", side_effect=[RuntimeError("Swagger"), b""]), \
             patch("release.compose"), patch("release.check"):
            with self.assertRaisesRegex(RuntimeError, "Swagger"):
                release.switch("old", "new", "bad")
        self.assertEqual(release.COMPOSE.read_text(), "old")
        self.assertEqual(release.BLOCKED.read_text(), "bad")
        self.assertFalse(release.PENDING.exists())

    def test_interrupted_rollout_recovers_before_another_poll(self):
        release.PENDING.write_text(json.dumps({"before": "old", "target": "bad"}))
        with patch("release.activate") as activation:
            with self.assertRaisesRegex(RuntimeError, "Recovered"):
                release.deploy("deploy")
        activation.assert_called_once_with("old")
        self.assertFalse(release.PENDING.exists())

    @patch("release.revision", return_value="old")
    @patch("release.approved", return_value=True)
    def test_migrations_hold_deployment(self, *_):
        with patch("release.head", return_value="new"), patch("release.migrations", side_effect=[1, 2]), \
             patch("release.candidate"), patch("release.current", return_value={"api": "image"}), \
             patch("release.additive", return_value=False), patch("release.report") as report:
            with self.assertRaisesRegex(RuntimeError, "migrations changed"):
                release.deploy("deploy")
            report.assert_called_once_with("new", "review_required")

    def test_manual_schema_review_is_bound_to_both_revisions(self):
        with patch("release.revision", return_value="old"), patch("release.head", return_value="new"), \
             patch("release.approved", return_value=True), patch("release.migrations", side_effect=lambda sha: [sha]), \
             patch("release.current", return_value={"api": "image"}), patch("release.bundle") as bundle, \
             patch("release.additive", return_value=False), patch("release.candidate", return_value="image"):
            for review in ("other..new", "old..other"):
                with self.assertRaisesRegex(RuntimeError, "migrations changed"):
                    release.deploy("check", review)
            bundle.assert_not_called()
            release.deploy("check", "old..new")
            bundle.assert_called_once_with("image", "new")

    @patch("release.revision", return_value="old")
    @patch("release.approved", return_value=True)
    def test_superseded_release_and_failed_backup_do_not_switch(self, *_):
        with patch("release.migrations", return_value=[]), patch("release.candidate", return_value="new"), \
             patch("release.current", return_value={"api": "image"}), patch("release.bundle"), \
             patch("release.check"), patch("release.head", side_effect=["new", "other", "new", "new"]), \
             patch("release.run", side_effect=RuntimeError("backup")), patch("release.switch") as switch:
            for reason in ("Superseded", "backup"):
                with self.assertRaisesRegex(RuntimeError, reason):
                    release.deploy("deploy")
            switch.assert_not_called()

    def test_schema_review_requires_unchanged_history_and_compiled_additions(self):
        first, second = "20260101000000_First", "20260202000000_Second"
        old = {first + ".cs": "a", first + ".Designer.cs": "b", "ApplicationDbContextModelSnapshot.cs": "c"}
        new = {**old, second + ".cs": "d", second + ".Designer.cs": "e"}
        with patch("release.compose", return_value=first) as history, patch("release.run") as inspect:
            inspect.return_value = b"additive\n"
            self.assertTrue(release.additive(old, new, "image"))
            self.assertFalse(release.additive(old, {**new, first + ".cs": "changed"}, "image"))
            self.assertFalse(release.additive(old, {**old, second + ".cs": "d"}, "image"))
            self.assertFalse(release.additive(old, {**old, "ApplicationDbContextModelSnapshot.cs": "x"}, "image"))
            inspect.return_value = b"review_required"
            self.assertFalse(release.additive(old, new, "image"))
            history.return_value = "different"
            self.assertFalse(release.additive(old, new, "image"))

    def test_proxy_failure_restores_host_files_and_previous_release(self):
        with patch("release.host_files", return_value={"config": "old"}), \
             patch("release.install_host", side_effect=[RuntimeError("nginx"), None]) as install, \
             patch("release.activate") as activate, patch("release.report") as report:
            with self.assertRaisesRegex(RuntimeError, "nginx"):
                release.switch("old", "new", "bad", {"config": "new"})
            self.assertEqual(install.call_args.args[0], {"config": "old"})
            activate.assert_called_once_with("old")
            report.assert_called_once_with("bad", "rolled_back")
            self.assertFalse(release.PENDING.exists())

    def test_successful_switch_saves_matching_host_snapshot(self):
        with patch("release.host_files", return_value={"config": "old"}), \
             patch("release.install_host"), patch("release.activate"), patch("release.run"):
            release.switch("old", "new", "sha", {"config": "new"})
            self.assertEqual(json.loads(release.PREVIOUS_HOST.read_text()),
                             {"compose": "old", "host": {"config": "old"}})

    def test_unverified_host_script_is_rejected_before_installation(self):
        def extract(*args):
            if args[1] == "create":
                return b"candidate"
            if args[1] == "cp":
                Path(args[-1]).write_bytes(b"modified")
        with patch("release.run", side_effect=extract) as command, patch("release.github", return_value=[]):
            with self.assertRaisesRegex(RuntimeError, "does not match"):
                release.bundle("image", "target")
            command.assert_called_with("docker", "rm", "candidate")

    def test_additive_release_reports_success_only_after_backup_and_switch(self):
        events = []
        with patch("release.revision", return_value="old"), patch("release.head", return_value="new"), \
             patch("release.approved", return_value=True), patch("release.migrations", side_effect=[1, 2]), \
             patch("release.current", return_value={"api": "image"}), patch("release.bundle", return_value={}), \
             patch("release.additive", return_value=True), patch("release.candidate", return_value="new"), \
             patch("release.check"), patch("release.run", side_effect=lambda *a, **kw: events.append(a[1])), \
             patch("release.compose", return_value="0"), patch("release.switch", side_effect=lambda *a: events.append("switch")), \
             patch("release.report", side_effect=lambda sha, status: events.append(status)):
            release.deploy("deploy")
        self.assertEqual(events, ["backup.sh", "deploying", "switch", "deployed"])

    def test_public_status_excludes_private_details(self):
        with patch("release.PUBLIC_STATUS", Path("release.json")):
            release.report("a" * 40, "deployed")
            self.assertEqual(json.loads(Path("release.json").read_text()),
                             {"target": "a" * 40, "status": "deployed"})


if __name__ == "__main__":
    unittest.main()
