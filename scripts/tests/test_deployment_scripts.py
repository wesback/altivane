import os
import shutil
import sys
import tempfile
import unittest
from pathlib import Path

if __package__:
    from .shell_test_utils import run_shell_script, shell_test_environment
else:
    from shell_test_utils import run_shell_script, shell_test_environment

ROOT = Path(__file__).resolve().parents[2]
BOOTSTRAP = ROOT / "scripts/bootstrap-deployment.sh"
DESTROY = ROOT / "scripts/destroy-deployment.sh"
PREBOOTSTRAP = ROOT / "scripts/prebootstrap-deployment.sh"


class LifecycleScriptTests(unittest.TestCase):
    def test_prebootstrap_configuration_and_help(self):
        help_result = self.run_script(PREBOOTSTRAP, args=("--help",))
        self.assertEqual(0, help_result.returncode)
        self.assertIn("--register-providers", help_result.stdout)

        missing_env = {
            name: self.env[name] for name in ("PATH", "CALL_LOG", "TEST_PYTHON", "SystemRoot")
            if name in self.env
        }
        missing = self.run_script(PREBOOTSTRAP, env=missing_env)
        self.assertNotEqual(0, missing.returncode)
        for name in ("AZURE_SUBSCRIPTION_ID", "AZURE_TENANT_ID",
                     "RESOURCE_GROUP_NAME", "TFVARS_FILE", "BACKEND_CONFIG_FILE"):
            self.assertIn(f"required deployment environment variable {name}", missing.stderr)

        aliases = self.env.copy()
        for name in ("AZURE_SUBSCRIPTION_ID", "AZURE_TENANT_ID", "RESOURCE_GROUP_NAME", "TFVARS_FILE"):
            aliases.pop(name, None)
        aliases.update({
            "AIRLINEDEMO_SUBSCRIPTION_ID": "00000000-0000-0000-0000-000000000000",
            "AIRLINEDEMO_TENANT_ID": "11111111-1111-1111-1111-111111111111",
            "AIRLINEDEMO_RESOURCE_GROUP_NAME": "rg-airline-demo",
            "AIRLINEDEMO_OPERATOR_VARS_FILE": "/tmp/readiness.tfvars",
            "BACKEND_CONFIG_FILE": "/tmp/backend.hcl",
        })
        aliased = self.run_script(PREBOOTSTRAP, env=aliases)
        self.assertNotIn(
            "required deployment environment variable AZURE_SUBSCRIPTION_ID",
            aliased.stderr)
        self.assertNotIn(
            "required deployment environment variable AZURE_TENANT_ID",
            aliased.stderr)
        self.assertNotIn(
            "required deployment environment variable RESOURCE_GROUP_NAME",
            aliased.stderr)
        self.assertNotIn(
            "required deployment environment variable TFVARS_FILE",
            aliased.stderr)
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        base = Path(self.temp.name)
        self.bin = base / "bin"
        self.bin.mkdir()
        self.root = base / "repository"
        (self.root / "scripts").mkdir(parents=True)
        (self.root / "infra" / "terraform").mkdir(parents=True)
        for script in (BOOTSTRAP, DESTROY, PREBOOTSTRAP):
            shutil.copy2(script, self.root / "scripts" / script.name)
        self.log = self.bin / "calls.log"
        for name in ("terraform", "az"):
            path = self.bin / name
            path.write_text("#!/bin/sh\necho \"$0|$*\" >> \"$CALL_LOG\"\n"
                             + (self._az_body() if name == "az" else self._terraform_body()))
            path.chmod(0o755)
        self.bash, test_path = shell_test_environment(self.bin)
        self.env = os.environ.copy()
        self.env.update({
            "PATH": test_path, "CALL_LOG": str(self.log),
            "TEST_PYTHON": sys.executable,
            "MSYS_NO_PATHCONV": "1",
            "AZURE_TENANT_ID": "11111111-1111-1111-1111-111111111111",
            "AZURE_SUBSCRIPTION_ID": "00000000-0000-0000-0000-000000000000",
            "RESOURCE_GROUP_NAME": "rg-airline-demo", "TFVARS_FILE": "/tmp/readiness.tfvars",
            "BACKEND_CONFIG_FILE": "/tmp/backend.hcl", "AZ_FAIL": "0", "TF_FAIL": "0",
            "STATE_GROUP": "rg-airline-demo", "STATE_SHOW_FAIL": "0",
            "STATE_ID": "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-airline-demo",
            "STATE_ID_MISSING": "0",
        })

    def tearDown(self):
        self.temp.cleanup()

    def _az_body(self):
        return ('if [ "${AZ_FAIL:-0}" = "1" ]; then exit 1; fi\n'
                'if echo "$*" | grep -q "tenantId"; then printf "11111111-1111-1111-1111-111111111111\\n"; else printf "00000000-0000-0000-0000-000000000000\\n"; fi\n')

    def _terraform_body(self):
        return ('if echo "$*" | grep -q " plan -destroy " && [ -f infra/terraform/zz_teardown_override.tf ]; then\n'
                '  grep -c "prevent_destroy = false" infra/terraform/zz_teardown_override.tf | sed "s/^/override:/" >> "$CALL_LOG"\n'
                '  grep -c "delete_nested_items_during_deletion = true" infra/terraform/zz_teardown_override.tf | sed "s/^/nested:/" >> "$CALL_LOG"\n'
                'fi\n'
                'if [ "${TF_FAIL:-0}" = "1" ] && echo "$*" | grep -q " destroy "; then exit 1; fi\n'
                'if echo "$*" | grep -q " show -json "; then\n'
                '  printf \'{"resource_changes":[{"address":"azurerm_resource_group.demo","change":{"actions":["%s"],"before":{"id":"%s"}}}]}\\n\' "${PLAN_ACTION:-delete}" "${PLAN_GROUP:-$STATE_ID}"\n'
                'fi\n'
                'if echo "$*" | grep -q " state show "; then\n'
                '  if [ "${STATE_SHOW_FAIL:-0}" = "1" ]; then exit 1; fi\n'
                '  if [ "${STATE_ID_MISSING:-0}" = "1" ]; then exit 0; fi\n'
                '  printf \'# azurerm_resource_group.demo:\\nresource "azurerm_resource_group" "demo" {\\n    id       = "%s"\\n    location = "westeurope"\\n    name     = "%s"\\n}\\n\' "${STATE_ID:-/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-airline-demo}" "$STATE_GROUP"\n'
                'fi\n')

    def calls(self):
        if not self.log.exists():
            return []
        return self.log.read_text().splitlines()

    def run_script(self, script, args=(), env=None, input_text=None):
        run_env = dict(self.env if env is None else env)
        isolated_script = self.root / "scripts" / script.name
        return run_shell_script(isolated_script, args, bash=self.bash, cwd=self.root,
                                env=run_env, input_text=input_text)

    def test_bootstrap_preflight_and_apply_sequence(self):
        result = self.run_script(BOOTSTRAP, input_text="yes\n")
        self.assertEqual(0, result.returncode, result.stderr)
        calls = self.calls()
        init = next(c for c in calls if "init -backend-config=/tmp/backend.hcl" in c)
        plan = next(c for c in calls if " plan -var-file=/tmp/readiness.tfvars -out=" in c)
        show = next(c for c in calls if " show /tmp/" in c and c.endswith(".tfplan"))
        apply = next(c for c in calls if " apply /tmp/" in c)
        self.assertLess(calls.index(init), calls.index(plan))
        self.assertLess(calls.index(plan), calls.index(show))
        self.assertLess(calls.index(show), calls.index(apply))
        plan_path = plan.split("-out=", 1)[1]
        self.assertTrue(show.endswith(f" show {plan_path}"))
        self.assertTrue(apply.endswith(f" apply {plan_path}"))
        self.assertFalse(any("docker" in c.lower() or "containerapp update" in c.lower() for c in calls))

        for name in ("AZURE_SUBSCRIPTION_ID", "AZURE_TENANT_ID", "RESOURCE_GROUP_NAME",
                     "TFVARS_FILE", "BACKEND_CONFIG_FILE"):
            self.log.unlink(missing_ok=True)
            env = self.env.copy()
            env.pop(name)
            missing = self.run_script(BOOTSTRAP, env=env, input_text="yes\n")
            self.assertEqual(2, missing.returncode)
            self.assertEqual(f"Missing required deployment configuration: {name}\n", missing.stderr)
            self.assertEqual([], self.calls())

        for mismatch, message in (("AZURE_TENANT_ID", "tenant mismatch"),
                                  ("AZURE_SUBSCRIPTION_ID", "subscription mismatch")):
            self.log.unlink(missing_ok=True)
            env = self.env.copy(); env[mismatch] = "different"
            mismatch_result = self.run_script(BOOTSTRAP, env=env, input_text="yes\n")
            self.assertNotEqual(0, mismatch_result.returncode)
            self.assertIn(message, mismatch_result.stderr)
            self.assertFalse(any(" apply " in c for c in self.calls()))

        self.log.unlink(missing_ok=True)
        declined = self.run_script(BOOTSTRAP, input_text="no\n")
        self.assertNotEqual(0, declined.returncode)
        self.assertFalse(any(" apply " in c for c in self.calls()))

    def test_destroy_can_save_plan_without_deleting_resources(self):
        result = self.run_script(DESTROY, args=("--plan-only", "/tmp/reviewed-destroy.tfplan"))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(any(" plan -destroy " in call and "-out=/tmp/reviewed-destroy.tfplan" in call
                            for call in self.calls()))
        self.assertFalse(any(" apply " in call or " destroy " in call for call in self.calls()))

    def test_destroy_plan_lifts_prevent_destroy_only_for_the_teardown_run(self):
        result = self.run_script(DESTROY, args=("--plan-only", "/tmp/reviewed-destroy.tfplan"))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("override:5", self.calls())
        self.assertIn("nested:1", self.calls())
        self.assertFalse((self.root / "infra/terraform/zz_teardown_override.tf").exists())

    def test_saved_destroy_plan_is_verified_and_applied_exactly(self):
        result = self.run_script(DESTROY, args=("--yes", "--apply-plan", "/tmp/reviewed-destroy.tfplan"))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(1, len([c for c in self.calls() if c.endswith(" apply /tmp/reviewed-destroy.tfplan")]))
        self.assertFalse(any(" plan " in c or " destroy " in c for c in self.calls()))

    def test_destroy_plan_can_be_checked_without_deleting_anything(self):
        result = self.run_script(DESTROY, args=("--check-plan", "/tmp/reviewed-destroy.tfplan"))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("Verified saved destroy plan for rg-airline-demo; nothing applied.\n", result.stdout)
        self.assertFalse(any(" apply " in call or " destroy " in call for call in self.calls()))
        self.log.unlink(missing_ok=True)
        invalid = self.run_script(DESTROY, args=("--check-plan", "/tmp/reviewed-destroy.tfplan"),
                                  env=dict(self.env, PLAN_ACTION="update"))
        self.assertNotEqual(0, invalid.returncode)
        self.assertFalse(any(" apply " in call or " destroy " in call for call in self.calls()))

    def test_saved_plan_rejects_different_scope_or_non_destroy_actions(self):
        for overrides in ({"PLAN_GROUP": "/subscriptions/other/resourceGroups/rg-other"},
                          {"PLAN_ACTION": "update"}):
            with self.subTest(overrides=overrides):
                self.log.unlink(missing_ok=True)
                result = self.run_script(DESTROY, args=("--yes", "--apply-plan", "/tmp/reviewed-destroy.tfplan"),
                                         env=dict(self.env, **overrides))
                self.assertNotEqual(0, result.returncode)
                self.assertFalse(any(" apply " in c for c in self.calls()))

    def test_destroy_confirmation_authentication_and_success_output(self):
        success = self.run_script(DESTROY, args=("--yes",))
        self.assertEqual(0, success.returncode, success.stderr)
        destroy_calls = [c for c in self.calls() if " destroy " in c]
        self.assertEqual(1, len(destroy_calls))
        self.assertTrue(destroy_calls[0].endswith(" destroy -var-file=/tmp/readiness.tfvars -var=resource_group_name=rg-airline-demo -auto-approve"))
        self.assertEqual("Destroyed deployment resources for rg-airline-demo.\n", success.stdout)

        self.log.unlink(missing_ok=True)
        env = self.env.copy(); env["STATE_ID"] = "/SUBSCRIPTIONS/00000000-0000-0000-0000-000000000000/RESOURCEGROUPS/RG-AIRLINE-DEMO"
        case_insensitive = self.run_script(DESTROY, args=("--yes",), env=env)
        self.assertEqual(0, case_insensitive.returncode, case_insensitive.stderr)
        self.assertEqual(1, len([c for c in self.calls() if " destroy " in c]))
        self.assertIn("Destroyed deployment resources for rg-airline-demo.", success.stdout)

        self.log.unlink(missing_ok=True)
        absent_yes = self.run_script(DESTROY)
        self.assertNotEqual(0, absent_yes.returncode)
        self.assertFalse(any("Destroyed deployment resources" in absent_yes.stdout for _ in (0,)))
        self.assertEqual([], [c for c in self.calls() if " destroy " in c])

        env = self.env.copy(); env.pop("RESOURCE_GROUP_NAME")
        missing_rg = self.run_script(DESTROY, args=("--yes",), env=env)
        self.assertEqual(2, missing_rg.returncode)
        self.assertEqual([], [c for c in self.calls() if " destroy " in c])

        env = self.env.copy(); env["AZ_FAIL"] = "1"
        auth_fail = self.run_script(DESTROY, args=("--yes",), env=env)
        self.assertNotEqual(0, auth_fail.returncode)
        self.assertFalse(any(" destroy " in c for c in self.calls()))

        # The selected state must belong to RESOURCE_GROUP_NAME, and it is read after init and before destroy.
        self.log.unlink(missing_ok=True)
        self.run_script(DESTROY, args=("--yes",))
        calls = self.calls()
        init = next(c for c in calls if "init -backend-config=/tmp/backend.hcl" in c)
        state = next(c for c in calls if " state show " in c and c.endswith("azurerm_resource_group.demo"))
        destroy = next(c for c in calls if " destroy " in c)
        self.assertLess(calls.index(init), calls.index(state))
        self.assertLess(calls.index(state), calls.index(destroy))

        mismatches = (
            "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-other-deployment",
            "other-subscription/resourceGroups/rg-airline-demo",
            "/subscriptions/other-subscription/resourceGroups/rg-airline-demo",
        )
        for state_id in mismatches:
            self.log.unlink(missing_ok=True)
            env = self.env.copy(); env["STATE_ID"] = state_id
            wrong_state = self.run_script(DESTROY, args=("--yes",), env=env)
            self.assertEqual(3, wrong_state.returncode)
            self.assertIn("Terraform state mismatch", wrong_state.stderr)
            self.assertNotIn("Destroyed deployment resources", wrong_state.stdout)
            self.assertEqual([], [c for c in self.calls() if " destroy " in c])

        self.log.unlink(missing_ok=True)
        env = self.env.copy(); env["STATE_ID_MISSING"] = "1"
        missing_id = self.run_script(DESTROY, args=("--yes",), env=env)
        self.assertEqual(3, missing_id.returncode)
        self.assertIn("Cannot read the resource group ID from the Terraform state", missing_id.stderr)
        self.assertNotIn("Destroyed deployment resources", missing_id.stdout)
        self.assertEqual([], [c for c in self.calls() if " destroy " in c])

        self.log.unlink(missing_ok=True)
        env = self.env.copy(); env["STATE_SHOW_FAIL"] = "1"
        unreadable_state = self.run_script(DESTROY, args=("--yes",), env=env)
        self.assertEqual(3, unreadable_state.returncode)
        self.assertIn("Cannot read the resource group from the Terraform state", unreadable_state.stderr)
        self.assertEqual([], [c for c in self.calls() if " destroy " in c])

        self.log.unlink(missing_ok=True)
        env = self.env.copy(); env["TF_FAIL"] = "1"
        failed_destroy = self.run_script(DESTROY, args=("--yes",), env=env)
        self.assertNotEqual(0, failed_destroy.returncode)
        self.assertNotIn("Destroyed deployment resources", failed_destroy.stdout)


if __name__ == "__main__":
    unittest.main()
