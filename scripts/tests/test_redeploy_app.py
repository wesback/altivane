import importlib.util
import io
import json
import os
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = ROOT / "scripts" / "redeploy-app.py"


def load_module():
    spec = importlib.util.spec_from_file_location("redeploy_app", SCRIPT_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    spec.loader.exec_module(module)
    return module


redeploy_app = load_module()


class RedeployAppTests(unittest.TestCase):
    def test_validate_prefix_accepts_valid_and_rejects_invalid(self):
        self.assertEqual("demo1", redeploy_app.validate_prefix("demo1"))
        self.assertEqual("abc1234567", redeploy_app.validate_prefix("abc1234567"))
        for bad in ("1demo", "ab", "DEMO1", "demo-1", "../bad", "toolongprefix"):
            with self.assertRaises(SystemExit):
                redeploy_app.validate_prefix(bad)

    def test_validate_git_ref_rejects_option_and_shell_expressions(self):
        self.assertEqual("feature/demo-1", redeploy_app.validate_git_ref("feature/demo-1"))
        for bad in ("-main", "../main", "main;whoami", "HEAD^{commit}", "feature branch"):
            with self.assertRaises(SystemExit):
                redeploy_app.validate_git_ref(bad)

    def test_run_on_vm_uses_a_short_file_backed_scripts_argument(self):
        captured: list[list[str]] = []
        with mock.patch.object(
            redeploy_app,
            "run_cmd",
            side_effect=lambda args, **_: captured.append(args) or mock.Mock(stdout="Enable succeeded"),
        ), mock.patch.object(redeploy_app, "az_json", side_effect=lambda *args: captured.append(["az", *args]) or {}):
            redeploy_app.run_on_vm("rg", "vm", "x" * 20_000)

        command = captured[-1]
        scripts = command[command.index("--scripts") + 1]
        self.assertTrue(scripts.startswith("@"))
        self.assertLess(sum(len(value) for value in command), 8_192)

    def test_reseed_only_rejects_incompatible_flags(self):
        with self.assertRaises(SystemExit):
            redeploy_app.main(["--prefix", "demo1", "--reseed-only", "--sync-terraform", "--dry-run"])
        with self.assertRaises(SystemExit):
            redeploy_app.main(["--prefix", "demo1", "--reseed-only", "--run-migrations", "--dry-run"])

    def test_dry_run_plans_default_fast_rollout(self):
        buf = io.StringIO()
        with tempfile.TemporaryDirectory() as tmp:
            with mock.patch.dict(os.environ, {"DEPLOY_STATE_DIR": tmp}):
                with redirect_stdout(buf):
                    rc = redeploy_app.main([
                        "--prefix", "demo1",
                        "--repo-url", "https://github.com/example/airlinedemo.git",
                        "--git-ref", "abc1234",
                        "--dry-run",
                    ])
        self.assertEqual(0, rc)
        plan = json.loads(buf.getvalue())
        self.assertFalse(plan["reseed"])
        self.assertFalse(plan["reseed_only"])
        self.assertFalse(plan["sync_terraform"])
        self.assertEqual(["build-and-push", "update-container-app", "health-check"], plan["steps"])

    def test_dry_run_plans_reseed_migrations_and_sync_terraform(self):
        buf = io.StringIO()
        with tempfile.TemporaryDirectory() as tmp:
            with mock.patch.dict(os.environ, {"DEPLOY_STATE_DIR": tmp}):
                with redirect_stdout(buf):
                    rc = redeploy_app.main([
                        "--prefix", "demo1",
                        "--repo-url", "https://github.com/example/airlinedemo.git",
                        "--git-ref", "main",
                        "--reseed",
                        "--run-migrations",
                        "--sync-terraform",
                        "--dry-run",
                    ])
        self.assertEqual(0, rc)
        plan = json.loads(buf.getvalue())
        self.assertTrue(plan["reseed"])
        self.assertEqual(
            [
                "build-and-push",
                "run-migrations",
                "reseed-sql",
                "sync-terraform-and-update-container-app",
                "health-check",
            ],
            plan["steps"],
        )

    def test_dry_run_plans_reseed_only(self):
        buf = io.StringIO()
        with tempfile.TemporaryDirectory() as tmp:
            with mock.patch.dict(os.environ, {"DEPLOY_STATE_DIR": tmp}):
                with redirect_stdout(buf):
                    rc = redeploy_app.main([
                        "--prefix", "demo1",
                        "--repo-url", "https://github.com/example/airlinedemo.git",
                        "--git-ref", "main",
                        "--reseed-only",
                        "--dry-run",
                    ])
        self.assertEqual(0, rc)
        plan = json.loads(buf.getvalue())
        self.assertTrue(plan["reseed"])
        self.assertTrue(plan["reseed_only"])
        self.assertEqual(["reseed-sql", "restart-container-app", "health-check"], plan["steps"])

    def test_redeploy_with_reseed_runs_clear_before_rollout_and_updates_prepared_state(self):
        digest = "sha256:" + "a" * 64
        vm_calls: list[tuple[str, str, str]] = []

        def fake_run_checked_on_vm(rg: str, vm_name: str, script: str) -> str:
            vm_calls.append((rg, vm_name, script))
            if "docker build" in script:
                return f"IMAGE_DIGEST:{digest}\n__REDEPLOY_APP_OK__\n"
            if "reset-demo-data" in script:
                return "RESEED_TABLES_CLEARED:18\n__REDEPLOY_APP_OK__\n"
            if "az containerapp update" in script:
                return "APP_URL:https://ca-demo1.example.invalid\n__REDEPLOY_APP_OK__\n"
            raise AssertionError(f"Unexpected VM script:\n{script}")

        with tempfile.TemporaryDirectory() as tmp:
            state_dir = Path(tmp)
            (state_dir / "prepared-app.json").write_text(
                json.dumps({"image_digest": "sha256:" + "0" * 64, "demo_passcode_secret_uri": "https://kv/secret"}),
                encoding="utf-8",
            )
            with (
                mock.patch.dict(os.environ, {"DEPLOY_STATE_DIR": tmp}),
                mock.patch.object(redeploy_app.shutil, "which", return_value="/usr/bin/fake"),
                mock.patch.object(
                    redeploy_app,
                    "discover_azure_context",
                    return_value={
                        "subscription_id": "00000000-0000-0000-0000-000000000000",
                        "tenant_id": "11111111-1111-1111-1111-111111111111",
                    },
                ),
                mock.patch.object(redeploy_app, "sync_git_ref_to_vm") as mock_sync,
                mock.patch.object(redeploy_app, "resolve_short_sha", return_value="abc1234"),
                mock.patch.object(redeploy_app, "run_checked_on_vm", side_effect=fake_run_checked_on_vm),
                mock.patch.object(redeploy_app, "poll_health", return_value=True) as mock_health,
            ):
                rc = redeploy_app.main([
                    "--prefix", "demo1",
                    "--repo-url", "https://github.com/example/airlinedemo.git",
                    "--git-ref", "main",
                    "--reseed",
                ])

            self.assertEqual(0, rc)
            mock_sync.assert_called_once()
            self.assertEqual(3, len(vm_calls))
            self.assertIn("docker build", vm_calls[0][2])
            self.assertIn("reset-demo-data", vm_calls[1][2])
            self.assertIn("az containerapp update", vm_calls[2][2])
            self.assertNotIn("terraform -chdir=infra/terraform apply", vm_calls[2][2])
            mock_health.assert_called_once_with("https://ca-demo1.example.invalid", timeout_seconds=120)

            updated_prepared = json.loads((state_dir / "prepared-app.json").read_text(encoding="utf-8"))
            self.assertEqual(digest, updated_prepared["image_digest"])
            self.assertEqual("https://kv/secret", updated_prepared["demo_passcode_secret_uri"])

    def test_reseed_only_restarts_active_revision_without_building_image(self):
        vm_calls: list[tuple[str, str, str]] = []

        def fake_run_checked_on_vm(rg: str, vm_name: str, script: str) -> str:
            vm_calls.append((rg, vm_name, script))
            if "reset-demo-data" in script:
                return "RESEED_TABLES_CLEARED:18\n__REDEPLOY_APP_OK__\n"
            if "az containerapp revision restart" in script:
                return "RESTARTED_REVISION:ca-demo1--0000001\nAPP_URL:https://ca-demo1.example.invalid\n__REDEPLOY_APP_OK__\n"
            raise AssertionError(f"Unexpected VM script:\n{script}")

        with tempfile.TemporaryDirectory() as tmp:
            with (
                mock.patch.dict(os.environ, {"DEPLOY_STATE_DIR": tmp}),
                mock.patch.object(redeploy_app.shutil, "which", return_value="/usr/bin/fake"),
                mock.patch.object(
                    redeploy_app,
                    "discover_azure_context",
                    return_value={
                        "subscription_id": "00000000-0000-0000-0000-000000000000",
                        "tenant_id": "11111111-1111-1111-1111-111111111111",
                    },
                ),
                mock.patch.object(redeploy_app, "sync_git_ref_to_vm") as mock_sync,
                mock.patch.object(redeploy_app, "run_checked_on_vm", side_effect=fake_run_checked_on_vm),
                mock.patch.object(redeploy_app, "poll_health", return_value=True),
            ):
                rc = redeploy_app.main([
                    "--prefix", "demo1",
                    "--repo-url", "https://github.com/example/airlinedemo.git",
                    "--git-ref", "main",
                    "--reseed-only",
                ])

            self.assertEqual(0, rc)
            mock_sync.assert_called_once()
            self.assertEqual(2, len(vm_calls))
            self.assertIn("reset-demo-data", vm_calls[0][2])
            self.assertIn("az containerapp revision restart", vm_calls[1][2])

    def test_sync_git_ref_to_vm_uploads_archive_without_git_clone(self):
        vm_calls: list[str] = []

        with (
            mock.patch.object(redeploy_app.shutil, "which", return_value="git"),
            mock.patch.object(
                redeploy_app.subprocess, "run",
                return_value=mock.Mock(returncode=0, stdout=b"tar-gz-bytes"),
            ) as archive_command,
        ):
            self.assertEqual(b"tar-gz-bytes", redeploy_app.build_git_archive("main"))
        archive_args = archive_command.call_args.args[0]
        self.assertIn("config", archive_args)
        self.assertNotIn("docs/telemetry", archive_args)

        def fake_run(rg: str, vm_name: str, script: str) -> str:
            vm_calls.append(script)
            return "__REDEPLOY_APP_OK__\n"

        with (
            mock.patch.object(redeploy_app, "build_git_archive", return_value=b"tar-gz-bytes"),
            mock.patch.object(redeploy_app, "run_checked_on_vm", side_effect=fake_run),
        ):
            redeploy_app.sync_git_ref_to_vm("rg-demo1-tfstate", "vm-demo1-deploy", "demo1", "main")

        self.assertEqual(3, len(vm_calls))
        self.assertTrue(all("git clone" not in script for script in vm_calls))
        self.assertIn('sudo rm -rf "$WORK/repo"', vm_calls[2])
        self.assertIn('tar -xzf - -C "$WORK/repo"', vm_calls[2])


if __name__ == "__main__":
    unittest.main()
