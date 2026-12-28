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
        with patch("release.head", return_value="new"), patch("release.migrations", side_effect=[1, 2]):
            with self.assertRaisesRegex(RuntimeError, "migrations changed"):
                release.deploy("deploy")

    def test_manual_schema_review_is_bound_to_both_revisions(self):
        with patch("release.revision", return_value="old"), patch("release.head", return_value="new"), \
             patch("release.approved", return_value=True), patch("release.migrations", side_effect=lambda sha: [sha]), \
             patch("release.candidate", return_value="image") as candidate:
            for review in ("other..new", "old..other"):
                with self.assertRaisesRegex(RuntimeError, "migrations changed"):
                    release.deploy("check", review)
            candidate.assert_not_called()
            release.deploy("check", "old..new")
            candidate.assert_called_once_with("old", "new")

    @patch("release.revision", return_value="old")
    @patch("release.approved", return_value=True)
    def test_superseded_release_and_failed_backup_do_not_switch(self, *_):
        with patch("release.migrations", return_value=[]), patch("release.candidate", return_value="new"), \
             patch("release.check"), patch("release.head", side_effect=["new", "other", "new", "new"]), \
             patch("release.run", side_effect=RuntimeError("backup")), patch("release.switch") as switch:
            for reason in ("Superseded", "backup"):
                with self.assertRaisesRegex(RuntimeError, reason):
                    release.deploy("deploy")
            switch.assert_not_called()


if __name__ == "__main__":
    unittest.main()
