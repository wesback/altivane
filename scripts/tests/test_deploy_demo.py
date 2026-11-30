import base64
import importlib.util
import io
import json
import os
import stat
import tarfile
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
SCRIPT_PATH = ROOT / "scripts" / "deploy-demo.py"


def load_module():
    spec = importlib.util.spec_from_file_location("deploy_demo", SCRIPT_PATH)
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    spec.loader.exec_module(module)
    return module


deploy_demo = load_module()
isolated_spec = importlib.util.spec_from_file_location("isolated_workflow", ROOT / "scripts" / "isolated-workflow.py")
isolated_workflow = importlib.util.module_from_spec(isolated_spec)
assert isolated_spec and isolated_spec.loader
isolated_spec.loader.exec_module(isolated_workflow)

DEMO_SUB = "00000000-0000-0000-0000-000000000000"
OPERATOR_SUB = "99999999-9999-4999-8999-999999999999"
EXECUTOR_CIDR = "203.0.113.0/24"
EXECUTOR_SUBNET = "203.0.113.16/28"
APP_CIDR = "198.51.96.0/21"
SIGNING_SUBJECT = "CN=release-signing, O=Synthetic, ST=Example, C=ZZ"
OPERATOR_VNET_ID = (
    f"/subscriptions/{OPERATOR_SUB}/resourceGroups/rg-dev/providers/Microsoft.Network/virtualNetworks/vnet-dev"
)


class DeployDemoTests(unittest.TestCase):
    def test_validate_prefix_accepts_valid_and_rejects_invalid(self):
        self.assertEqual("demo1", deploy_demo.validate_prefix("demo1"))
        self.assertEqual("abc1234567", deploy_demo.validate_prefix("abc1234567"))
        for bad in ("1demo", "ab", "DEMO1", "demo-1", "../bad", "toolongprefix"):
            with self.assertRaises(SystemExit):
                deploy_demo.validate_prefix(bad)

    def test_git_refs_and_guids_are_restricted(self):
        self.assertEqual("feature/demo-1", deploy_demo.validate_git_ref("feature/demo-1"))
        for bad in ("-main", "main;whoami", "HEAD^{commit}", "feature branch"):
            with self.assertRaises(SystemExit):
                deploy_demo.validate_git_ref(bad)
        self.assertEqual(
            "11111111-2222-4333-8444-555555555555",
            deploy_demo.validate_guid("11111111-2222-4333-8444-555555555555", "test"),
        )
        with self.assertRaises(SystemExit):
            deploy_demo.validate_guid("not-a-guid; echo injected", "test")

    def test_derived_names_match_terraform_naming_convention(self):
        names = deploy_demo.derived_names("00000000-0000-0000-0000-000000000000", "demo1")
        self.assertEqual(6, len(names["suffix"]))
        self.assertEqual("rg-demo1-tfstate", names["bootstrap_rg"])
        self.assertEqual(f"stdemo1tf{names['suffix']}", names["state_account"])
        self.assertEqual("rg-demo1", names["resource_group"])
        self.assertEqual(f"acrdemo1{names['suffix']}", names["acr_name"])
        self.assertEqual(f"kv-demo1-{names['suffix']}", names["key_vault"])
        self.assertEqual("ca-demo1", names["container_app"])

    def test_build_backend_hcl_uses_azuread_auth(self):
        hcl = deploy_demo.build_backend_hcl("rg-demo1-tfstate", "stdemo1tf123456", "demo1")
        self.assertIn('resource_group_name  = "rg-demo1-tfstate"', hcl)
        self.assertIn('storage_account_name = "stdemo1tf123456"', hcl)
        self.assertIn('key                  = "demo1.tfstate"', hcl)
        self.assertIn("use_azuread_auth     = true", hcl)

    def test_build_tfvars_phase1_and_phase2(self):
        azure_ctx = {
            "subscription_id": "00000000-0000-0000-0000-000000000000",
            "tenant_id": "11111111-1111-1111-1111-111111111111",
            "operator_id": "22222222-2222-2222-2222-222222222222",
            "operator_name": "Demo Operator",
            "operator_email": "demo@example.invalid",
        }
        manifest = {
            "deploymentName": "runtime",
            "model": "gpt-5",
            "modelVersion": "2025-08-07",
            "region": "swedencentral",
        }
        bootstrap_outputs = {
            "state_account": "stdemo1tf123456",
            "executor_vnet_id": "/subscriptions/0/resourceGroups/rg-demo1-tfstate/providers/Microsoft.Network/virtualNetworks/vnet-demo1-deploy",
            "blob_dns_zone_id": "/subscriptions/0/resourceGroups/rg-demo1-tfstate/providers/Microsoft.Network/privateDnsZones/privatelink.blob.core.windows.net",
            "executor_principal_id": "33333333-3333-3333-3333-333333333333",
        }

        phase1 = deploy_demo.build_tfvars(
            prefix="demo1",
            location="swedencentral",
            azure_ctx=azure_ctx,
            manifest=manifest,
            bootstrap_outputs=bootstrap_outputs,
            presenter_cidrs=["203.0.113.10/32"],
            budget_amount=250,
            github_oidc_subject_prefix="repo:example@1/demo@2",
            signing_certificate_subject=SIGNING_SUBJECT,
            app_vnet_cidrs=[APP_CIDR],
            platform_config={"foundry_enabled": True, "vnet_address_space": ["not-operator-input"],
                             "signing_certificate_subject": "not-operator-input"},
        )
        self.assertTrue(phase1["foundry_enabled"])
        self.assertEqual([APP_CIDR], phase1["vnet_address_space"])
        self.assertEqual("repo:example@1/demo@2", phase1["github_oidc_subject_prefix"])
        self.assertEqual(SIGNING_SUBJECT, phase1["signing_certificate_subject"])
        self.assertNotIn("image_digest", phase1)
        self.assertNotIn("demo_passcode_secret_uri", phase1)
        self.assertNotIn("foundry_runtime_profile", phase1)
        # The human operator, not the executor VM identity, gets portal/data-plane Foundry access.
        self.assertEqual(
            {"principal_id": azure_ctx["operator_id"], "principal_type": "User"},
            phase1["foundry_human_operator"],
        )
        self.assertEqual(
            bootstrap_outputs["executor_principal_id"],
            phase1["deployment_executor"]["principal_id"],
        )

        profile = {
            "records-digitisation": {"name": "a1", "version": "1", "configuration_id": "a" * 64},
            "utilisation-reserves": {"name": "a2", "version": "1", "configuration_id": "b" * 64},
            "transition-planning": {"name": "a3", "version": "1", "configuration_id": "c" * 64},
            "credit-sanctions-monitoring": {"name": "a4", "version": "1", "configuration_id": "d" * 64},
            "contract-compliance": {"name": "a5", "version": "1", "configuration_id": "e" * 64},
        }
        digest = "sha256:" + "0" * 64
        secret_uri = "https://kv-demo1-123456.vault.azure.net/secrets/demo-passcode/abcdef"
        phase2 = deploy_demo.build_tfvars(
            prefix="demo1",
            location="swedencentral",
            azure_ctx=azure_ctx,
            manifest=manifest,
            bootstrap_outputs=bootstrap_outputs,
            presenter_cidrs=["203.0.113.10/32"],
            budget_amount=250,
            github_oidc_subject_prefix="repo:example@1/demo@2",
            signing_certificate_subject=SIGNING_SUBJECT,
            app_vnet_cidrs=[APP_CIDR],
            image_digest=digest,
            passcode_secret_uri=secret_uri,
            foundry_runtime_profile=profile,
        )
        self.assertEqual(digest, phase2["image_digest"])
        self.assertEqual("repo:example@1/demo@2", phase2["github_oidc_subject_prefix"])
        self.assertEqual(SIGNING_SUBJECT, phase2["signing_certificate_subject"])
        self.assertEqual(secret_uri, phase2["demo_passcode_secret_uri"])
        self.assertEqual(profile, phase2["foundry_runtime_profile"])
        self.assertNotIn("assurance_release_config", phase2)

        assurance_cfg = {
            "source_revision": "a" * 40,
            "image_digest": digest,
            "publication_sha256": "c" * 64,
            "filter_policy": "demo-medium-high",
            "producer_principal_id": bootstrap_outputs["executor_principal_id"],
            "links": {
                "project": "https://ai.azure.com/build/overview?wsid=test",
                "evaluation": "https://ai.azure.com/build/evaluation?wsid=test",
            },
        }
        phase2_with_assurance = deploy_demo.build_tfvars(
            prefix="demo1",
            location="swedencentral",
            azure_ctx=azure_ctx,
            manifest=manifest,
            bootstrap_outputs=bootstrap_outputs,
            presenter_cidrs=["203.0.113.10/32"],
            budget_amount=250,
            github_oidc_subject_prefix="repo:example@1/demo@2",
            signing_certificate_subject=SIGNING_SUBJECT,
            app_vnet_cidrs=[APP_CIDR],
            image_digest=digest,
            passcode_secret_uri=secret_uri,
            foundry_runtime_profile=profile,
            assurance_release_config=assurance_cfg,
        )
        self.assertEqual(assurance_cfg, phase2_with_assurance["assurance_release_config"])

    def test_parse_agent_manifest_to_profile(self):
        manifest = {
            "agents": [
                {"workload": "records-digitisation", "name": "agent-1", "version": "1", "configurationId": "a" * 64},
                {"workload": "utilisation-reserves", "name": "agent-2", "version": "2", "configurationId": "b" * 64},
                {"workload": "transition-planning", "name": "agent-3", "version": "1", "configurationId": "c" * 64},
                {"workload": "credit-sanctions-monitoring", "name": "agent-4", "version": "1", "configurationId": "d" * 64},
                {"workload": "contract-compliance", "name": "agent-5", "version": "1", "configurationId": "e" * 64},
            ]
        }
        profile = deploy_demo.parse_agent_manifest_to_profile(manifest)
        self.assertEqual(5, len(profile))
        self.assertEqual("agent-2", profile["utilisation-reserves"]["name"])
        self.assertEqual("2", profile["utilisation-reserves"]["version"])
        self.assertEqual("b" * 64, profile["utilisation-reserves"]["configuration_id"])

    def test_dry_run_exits_zero_without_azure_calls(self):
        with tempfile.TemporaryDirectory() as tmp:
            with mock.patch.dict(os.environ, {"DEPLOY_STATE_DIR": tmp, "AIRLINEDEMO_GITHUB_OIDC_SUBJECT_PREFIX": "",
                                             "AIRLINEDEMO_SIGNING_CERT_SUBJECT": ""}):
                with mock.patch.object(deploy_demo, "discover_azure_context") as discover, \
                     mock.patch.object(deploy_demo, "detect_public_ip_cidr") as detect_ip:
                    repository_subject = ["--github-oidc-subject-prefix", "repo:example@1/demo@2"]
                    subject = repository_subject + ["--signing-certificate-subject", SIGNING_SUBJECT]
                    networks = [
                        "--executor-vnet-cidr", EXECUTOR_CIDR,
                        "--executor-subnet-cidr", EXECUTOR_SUBNET,
                        "--app-vnet-cidr", APP_CIDR,
                    ]
                    cases = (
                        ([], "immutable numeric IDs"),
                        (repository_subject, "--signing-certificate-subject"),
                        (repository_subject + ["--signing-certificate-subject", "   "], "--signing-certificate-subject"),
                        (subject, "--executor-vnet-cidr"),
                        (subject + ["--stage", "bootstrap", "--executor-vnet-cidr", EXECUTOR_CIDR],
                         "--executor-subnet-cidr"),
                        (subject + ["--stage", "platform", "--executor-vnet-cidr", EXECUTOR_CIDR],
                         "--app-vnet-cidr"),
                        (subject + networks + ["--app-vnet-cidr", "not-a-network"], "--app-vnet-cidr"),
                        (subject + networks + ["--app-vnet-cidr", "198.51.100.7/24"], "--app-vnet-cidr"),
                        (subject + networks + ["--executor-vnet-cidr", "::/0"], "--executor-vnet-cidr"),
                        (subject + networks + ["--executor-subnet-cidr", APP_CIDR], "contained"),
                        (subject + networks + ["--app-vnet-cidr", EXECUTOR_CIDR], "overlap"),
                        (["--stage", "destroy", "--include-bootstrap"] + networks, "bootstrap variable file"),
                    )
                    for arguments, message in cases:
                        with self.subTest(arguments=arguments), mock.patch("sys.stderr", new_callable=io.StringIO) as error:
                            with self.assertRaises(SystemExit) as caught:
                                deploy_demo.main(arguments + ["--allow-my-ip", "--dry-run"])
                            self.assertEqual(2, caught.exception.code)
                            self.assertIn(message, error.getvalue())
                    detect_ip.assert_not_called()
                    discover.assert_not_called()

                    rc = deploy_demo.main(subject + networks + ["--dry-run"])
                    for stage in ("prepare-app", "agents", "assurance", "destroy"):
                        self.assertEqual(0, deploy_demo.main(["--stage", stage, "--dry-run"]))

                    deploy_demo.save_json_file(Path(tmp) / "bootstrap.tfvars.json", {
                        "executor_vnet_cidr": EXECUTOR_CIDR,
                        "executor_subnet_cidr": EXECUTOR_SUBNET,
                    })
                    deploy_demo.save_json_file(Path(tmp) / "demo.tfvars.json", {"vnet_address_space": [APP_CIDR]})
                    for stage in ("bootstrap", "platform", "app"):
                        self.assertEqual(0, deploy_demo.main(subject + ["--stage", stage, "--dry-run"]))
                    with self.assertRaises(SystemExit):
                        deploy_demo.main(subject + ["--stage", "app", "--app-vnet-cidr", EXECUTOR_CIDR, "--dry-run"])
                    additional_range = "192.0.2.0/24"
                    deploy_demo.save_json_file(
                        Path(tmp) / "demo.tfvars.json", {"vnet_address_space": [APP_CIDR, additional_range]}
                    )
                    resolved = deploy_demo.resolve_network_inputs(
                        deploy_demo.parse_args(["--stage", "app"]), Path(tmp)
                    )
                    self.assertEqual([APP_CIDR, additional_range], resolved[2])
        self.assertEqual(0, rc)

    def test_isolated_bindings_require_exact_operator_subject_and_main(self):
        args = ["demo1", DEMO_SUB, "11111111-1111-1111-1111-111111111111",
                "example/demo", "1", "2", "repo:example@1/demo@2", "refs/heads/main", "a" * 40]
        self.assertEqual("a" * 40, isolated_workflow.bindings(*args)["commit"])
        for index, value in ((3, "other/demo"), (4, "3"), (5, "3"),
                             (6, ""), (6, "repo:example/demo"), (7, "refs/heads/feature")):
            changed = args.copy()
            changed[index] = value
            with self.subTest(index=index, value=value), self.assertRaises(ValueError):
                isolated_workflow.bindings(*changed)

    def test_vm_setup_uses_signed_package_repositories_without_curl_to_bash(self):
        script = deploy_demo.VM_SETUP_SCRIPT
        self.assertNotIn("curl |", script)
        self.assertNotIn("| sudo bash", script)
        self.assertIn("mktemp -d", script)
        self.assertIn("microsoft-prod.gpg", script)
        self.assertIn("dotnet-sdk-10.0", script)
        self.assertIn("nodesource.list", script)

    def test_bootstrap_scopes_executor_rbac_to_application_group_and_state_container(self):
        source = SCRIPT_PATH.read_text(encoding="utf-8")
        self.assertIn('("Contributor", rg_scope)', source)
        self.assertNotIn('("Owner", sub_scope)', source)
        self.assertIn('"User Access Administrator"', source)
        self.assertIn("--condition-version", source)
        self.assertIn("GuidNotEquals", source)
        self.assertIn('("Storage Blob Data Owner", tfstate_scope)', source)
        outputs = {
            "executor_principal_id": "33333333-3333-3333-3333-333333333333",
            "bootstrap_resource_group": "rg-demo1-tfstate",
            "state_account": "stdemo1tf123456",
            "executor_vnet_id": "executor-vnet",
            "blob_dns_zone_id": "blob-dns",
            "executor_vm_name": "vm-demo1-deploy",
        }

        def fake_run(args, **kwargs):
            payload = {key: {"value": value} for key, value in outputs.items()} if "output" in args else {}
            return mock.Mock(stdout=json.dumps(payload))

        with tempfile.TemporaryDirectory() as tmp, \
             mock.patch.object(deploy_demo, "ensure_ssh_public_key", return_value="ssh-ed25519 test"), \
             mock.patch.object(deploy_demo, "run_cmd", side_effect=fake_run), \
             mock.patch.object(deploy_demo, "run_checked_on_vm"):
            deploy_demo.stage_bootstrap(
                prefix="demo1",
                location="swedencentral",
                azure_ctx={"subscription_id": DEMO_SUB, "tenant_id": DEMO_SUB, "operator_id": DEMO_SUB},
                state_dir=Path(tmp),
                ssh_key_path=None,
                executor_vnet_cidr=EXECUTOR_CIDR,
                executor_subnet_cidr=EXECUTOR_SUBNET,
            )
            saved = deploy_demo.load_json_file(Path(tmp) / "bootstrap.tfvars.json")
        self.assertEqual(EXECUTOR_CIDR, saved["executor_vnet_cidr"])
        self.assertEqual(EXECUTOR_SUBNET, saved["executor_subnet_cidr"])

    def test_prepare_app_transports_passcode_outside_run_command_script(self):
        secret = "demo-passcode-value"
        captured: dict[str, object] = {}

        def fake_run_checked(rg, vm_name, script, *, parameters_file=None):
            captured["rg"] = rg
            captured["vm"] = vm_name
            captured["script"] = script
            captured["parameter_path"] = parameters_file
            captured["parameter_value"] = Path(parameters_file).read_text(encoding="utf-8")
            captured["mode"] = stat.S_IMODE(Path(parameters_file).stat().st_mode)
            return (
                "PREPARE_APP_JSON:"
                '{"image_digest":"sha256:' + "a" * 64 + '",'
                '"demo_passcode_secret_uri":"https://kv.example.invalid/secret"}\n'
                "__DEPLOY_DEMO_OK__\n"
            )

        azure_ctx = {
            "subscription_id": "00000000-0000-0000-0000-000000000000",
            "tenant_id": "11111111-1111-1111-1111-111111111111",
        }
        bootstrap = {
            "bootstrap_resource_group": "rg-demo1-tfstate",
            "executor_vm_name": "vm-demo1-deploy",
            "executor_principal_id": "22222222-2222-2222-2222-222222222222",
        }
        with (
            tempfile.TemporaryDirectory() as tmp,
            mock.patch.object(deploy_demo, "run_checked_on_vm", side_effect=fake_run_checked),
            mock.patch.object(deploy_demo, "run_cmd"),
            mock.patch.object(deploy_demo, "az_tsv", return_value="/subscriptions/demo/mig"),
            mock.patch.object(deploy_demo, "detect_git_short_sha", return_value="abc1234"),
        ):
            prepared = deploy_demo.stage_prepare_app(
                prefix="demo1",
                azure_ctx=azure_ctx,
                bootstrap_outputs=bootstrap,
                tf_outputs={},
                state_dir=Path(tmp),
                passcode=secret,
            )

        self.assertEqual("sha256:" + "a" * 64, prepared["image_digest"])
        self.assertEqual(secret, captured["parameter_value"])
        if os.name != "nt":
            self.assertEqual(0o600, captured["mode"])
        self.assertFalse(Path(captured["parameter_path"]).exists())
        self.assertNotIn(secret, captured["script"])
        self.assertNotIn("passcode_b64", captured["script"])
        self.assertIn('--file "$PASSCODE_FILE"', captured["script"])

    def test_all_stages_includes_assurance_between_agents_and_app(self):
        self.assertEqual(
            ("bootstrap", "platform", "prepare-app", "agents", "assurance", "app"),
            deploy_demo.ALL_STAGES,
        )
        wrapper_help = (ROOT / "scripts" / "deploy-demo.ps1").read_text(encoding="utf-8").split("#>", 1)[0]
        for warning in ("assurance", "live Foundry evaluation", "without verifying the image signature", "-DryRun"):
            self.assertIn(warning, wrapper_help)
        self.assertIn("Python entry point to run assurance independently", wrapper_help)

    def test_build_repo_archive_includes_assurance_runner_and_v5_fixtures(self):
        archive_bytes = deploy_demo.build_repo_archive()
        with tarfile.open(fileobj=io.BytesIO(archive_bytes), mode="r:gz") as tf:
            names = set(tf.getnames())
        self.assertIn("scripts/run-foundry-assurance.py", names)
        self.assertIn("config/telemetry/source-system-proposed-additions.md", names)
        self.assertNotIn("docs/telemetry/source-system-proposed-additions.md", names)
        self.assertIn("backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/v5/manifest.json", names)
        self.assertIn("backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/v5/cases.jsonl", names)

    def test_stage_platform_assigns_gateway_invoke_to_foundry_project_when_connected_models_enabled(self):
        azure_ctx = {
            "subscription_id": "00000000-0000-0000-0000-000000000000",
            "tenant_id": "11111111-1111-1111-1111-111111111111",
            "operator_id": "22222222-2222-2222-2222-222222222222",
            "operator_name": "Demo Operator",
            "operator_email": "demo@example.invalid",
        }
        manifest = {
            "deploymentName": "runtime",
            "model": "gpt-5",
            "modelVersion": "2025-08-07",
            "region": "swedencentral",
        }
        bootstrap = {
            "bootstrap_resource_group": "rg-demo1-tfstate",
            "state_account": "stdemo1tf123456",
            "executor_vm_name": "vm-demo1-deploy",
            "executor_vnet_id": "/subscriptions/0/resourceGroups/rg-demo1-tfstate/providers/Microsoft.Network/virtualNetworks/vnet-demo1-deploy",
            "blob_dns_zone_id": "/subscriptions/0/resourceGroups/rg-demo1-tfstate/providers/Microsoft.Network/privateDnsZones/privatelink.blob.core.windows.net",
            "executor_principal_id": "33333333-3333-3333-3333-333333333333",
        }
        tf_out_payload = {
            "foundry_agent_setup": {
                "value": {
                    "project_principal_id": "44444444-4444-4444-4444-444444444444",
                    "foundry_connected_models_enabled": True,
                }
            },
            "gateway_audience": {"value": "api://gw"},
            "model_endpoint": {"value": "https://apim-demo1.azure-api.net"},
        }
        gateway_app = {"app_id": "app-id-1", "sp_id": "sp-id-1", "role_id": "role-id-1"}
        assigned: list[str] = []

        with (
            tempfile.TemporaryDirectory() as tmp,
            mock.patch.object(deploy_demo, "ensure_gateway_entra_app", return_value=gateway_app),
            mock.patch.object(deploy_demo, "sync_repo_to_vm"),
            mock.patch.object(
                deploy_demo,
                "run_checked_on_vm",
                return_value=f"TF_OUTPUTS_JSON:{json.dumps(tf_out_payload)}\n__DEPLOY_DEMO_OK__\n",
            ),
            mock.patch.object(deploy_demo, "az_tsv", return_value="55555555-5555-5555-5555-555555555555"),
            mock.patch.object(
                deploy_demo,
                "assign_gateway_invoke_role",
                side_effect=lambda gw, pid: assigned.append(pid),
            ),
        ):
            deploy_demo.stage_platform(
                prefix="demo1",
                location="swedencentral",
                azure_ctx=azure_ctx,
                manifest=manifest,
                bootstrap_outputs=bootstrap,
                state_dir=Path(tmp),
                presenter_cidrs=["203.0.113.10/32"],
                budget_amount=250,
                github_oidc_subject_prefix="repo:example@1/demo@2",
                signing_certificate_subject=SIGNING_SUBJECT,
                app_vnet_cidrs=[APP_CIDR],
            )
            tfvars = deploy_demo.load_json_file(Path(tmp) / "demo.tfvars.json")

        self.assertEqual([APP_CIDR], tfvars["vnet_address_space"])
        self.assertEqual(SIGNING_SUBJECT, tfvars["signing_certificate_subject"])
        self.assertEqual(
            [
                "55555555-5555-5555-5555-555555555555",
                "44444444-4444-4444-4444-444444444444",
            ],
            assigned,
        )

    def test_operator_vnet_id_is_validated(self):
        parsed = deploy_demo.parse_vnet_id(OPERATOR_VNET_ID)
        self.assertEqual(
            {"subscription": OPERATOR_SUB, "resource_group": "rg-dev", "name": "vnet-dev"},
            parsed,
        )
        for bad in ("vnet-dev", OPERATOR_VNET_ID + "/subnets/a", OPERATOR_VNET_ID.replace("rg-dev", "rg dev;x")):
            with self.assertRaises(SystemExit):
                deploy_demo.parse_vnet_id(bad)

    def test_connect_operator_vnet_peers_both_ways_and_tolerates_zone_conflicts(self):
        demo_id = f"/subscriptions/{DEMO_SUB}/resourceGroups/rg-demo1/providers/Microsoft.Network/virtualNetworks/vnet-demo"

        def fake_az_json(*args):
            if args[:3] == ("network", "vnet", "peering"):
                if "vnet-demo" in args:
                    return [{"name": "deployment-executor", "remoteVirtualNetwork": {"id": "/other"}}]
                return []
            if args[:3] == ("network", "private-dns", "zone"):
                return ["privatelink.services.ai.azure.com", "privatelink.blob.core.windows.net", "already"]
            zone = args[args.index("-z") + 1]
            if zone == "already":
                return [{"name": "manual", "virtualNetwork": {"id": OPERATOR_VNET_ID.upper()}}]
            return []

        calls: list[list[str]] = []

        def fake_run_cmd(cmd, **kwargs):
            calls.append(cmd)
            failed = "privatelink.blob.core.windows.net" in cmd
            return mock.Mock(returncode=1 if failed else 0, stdout="", stderr="conflict")

        with (
            tempfile.TemporaryDirectory() as tmp,
            mock.patch.object(deploy_demo, "az_json", side_effect=fake_az_json),
            mock.patch.object(deploy_demo, "run_cmd", side_effect=fake_run_cmd),
            mock.patch("sys.stderr", new_callable=io.StringIO) as stderr,
        ):
            deploy_demo.connect_operator_vnet(
                prefix="demo1",
                azure_ctx={"subscription_id": DEMO_SUB},
                operator_vnet_id=OPERATOR_VNET_ID,
                state_dir=Path(tmp),
            )
            saved = json.loads((Path(tmp) / "operator-vnet.json").read_text(encoding="utf-8"))

        self.assertEqual(OPERATOR_VNET_ID, saved["operator_vnet_id"])
        peerings = [c for c in calls if c[:5] == ["az", "network", "vnet", "peering", "create"]]
        self.assertEqual(2, len(peerings))
        self.assertIn(OPERATOR_VNET_ID, peerings[0])
        self.assertIn(demo_id, peerings[1])
        for peering in peerings:
            self.assertEqual("false", peering[peering.index("--allow-forwarded-traffic") + 1])
        links = [c for c in calls if c[:6] == ["az", "network", "private-dns", "link", "vnet", "create"]]
        self.assertEqual(
            ["privatelink.services.ai.azure.com", "privatelink.blob.core.windows.net"],
            [c[c.index("-z") + 1] for c in links],
        )
        for link in links:
            self.assertEqual("false", link[link.index("--registration-enabled") + 1])
        self.assertIn("privatelink.blob.core.windows.net", stderr.getvalue())

    def test_disconnect_operator_vnet_removes_only_operator_links_and_peerings(self):
        demo_id = f"/subscriptions/{DEMO_SUB}/resourceGroups/rg-demo1/providers/Microsoft.Network/virtualNetworks/vnet-demo"

        def fake_az_json(*args):
            if args[:3] == ("network", "vnet", "peering"):
                if "vnet-demo" in args:
                    return [
                        {"name": "deployment-executor", "remoteVirtualNetwork": {"id": "/executor"}},
                        {"name": "operator-dev-vm", "remoteVirtualNetwork": {"id": OPERATOR_VNET_ID}},
                    ]
                return [{"name": "airline-demo1", "remoteVirtualNetwork": {"id": demo_id}}]
            if args[:3] == ("network", "private-dns", "zone"):
                return ["privatelink.services.ai.azure.com"]
            return [
                {"name": "link-executor", "virtualNetwork": {"id": "/executor"}},
                {"name": "link-operator-dev-vm", "virtualNetwork": {"id": OPERATOR_VNET_ID}},
            ]

        calls: list[list[str]] = []
        with (
            mock.patch.object(deploy_demo, "az_json", side_effect=fake_az_json),
            mock.patch.object(deploy_demo, "run_cmd", side_effect=lambda cmd, **kw: calls.append(cmd)),
        ):
            deploy_demo.disconnect_operator_vnet(
                prefix="demo1", azure_ctx={"subscription_id": DEMO_SUB}, operator_vnet_id=OPERATOR_VNET_ID
            )

        deleted = [c[c.index("-n") + 1] for c in calls]
        self.assertEqual(["link-operator-dev-vm", "operator-dev-vm", "airline-demo1"], deleted)
        self.assertTrue(all("delete" in c for c in calls))

    def test_stage_assurance_attaches_identities_and_saves_release_json(self):
        azure_ctx = {
            "subscription_id": "00000000-0000-0000-0000-000000000000",
            "tenant_id": "11111111-1111-1111-1111-111111111111",
        }
        bootstrap = {
            "bootstrap_resource_group": "rg-demo1-tfstate",
            "executor_vm_name": "vm-demo1-deploy",
            "executor_principal_id": "33333333-3333-3333-3333-333333333333",
        }
        tf_outputs = {
            "foundry_agent_setup": {
                "value": {
                    "project_endpoint": "https://ai-demo1.services.ai.azure.com/api/projects/airline-demo",
                    "project_name": "airline-demo",
                    "account_resource_id": "/subscriptions/0/resourceGroups/rg-demo1/providers/Microsoft.CognitiveServices/accounts/ai-demo1",
                    "project_resource_id": "/subscriptions/0/resourceGroups/rg-demo1/providers/Microsoft.CognitiveServices/accounts/ai-demo1/projects/airline-demo",
                    "app_insights_resource_id": "/subscriptions/0/resourceGroups/rg-demo1/providers/Microsoft.Insights/components/appi-demo1",
                    "assurance_container_uri": "https://stdemo1abc123.blob.core.windows.net/assurance",
                    "gateway_endpoint": "https://apim-demo1.azure-api.net",
                    "gateway_audience": "api://gw",
                    "evaluator_identity_resource_id": "/subscriptions/0/resourceGroups/rg-demo1/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-demo1-foundry-evaluator",
                    "runtime_identity_resource_id": "/subscriptions/0/resourceGroups/rg-demo1/providers/Microsoft.ManagedIdentity/userAssignedIdentities/id-airline-app",
                    "filter_policy": "demo-medium-high",
                    "judge_deployment": "gateway-judge/judge",
                }
            }
        }
        prepared = {"image_digest": "sha256:" + "b" * 64, "demo_passcode_secret_uri": "https://kv/sec"}
        release_marker = {
            "assurance_release_config": {
                "source_revision": "a" * 40,
                "image_digest": "sha256:" + "b" * 64,
                "publication_sha256": "c" * 64,
                "filter_policy": "demo-medium-high",
                "producer_principal_id": "33333333-3333-3333-3333-333333333333",
                "links": {"project": "https://ai.azure.com/build/overview?wsid=test"},
            },
            "evaluationRunId": "evalrun_1",
        }
        az_calls: list[list[str]] = []

        with (
            tempfile.TemporaryDirectory() as tmp,
            mock.patch.object(deploy_demo, "run_cmd", side_effect=lambda args, **kw: az_calls.append(args)),
            mock.patch.object(deploy_demo, "az_tsv", side_effect=["eval-client-id", "app-client-id"]),
            mock.patch.object(deploy_demo, "detect_git_full_sha", return_value="a" * 40),
            mock.patch.object(
                deploy_demo,
                "run_checked_on_vm",
                return_value=f"ASSURANCE_RELEASE_JSON:{json.dumps(release_marker)}\n__DEPLOY_DEMO_OK__\n",
            ) as run_on_vm,
        ):
            state_dir = Path(tmp)
            result = deploy_demo.stage_assurance(
                prefix="demo1",
                azure_ctx=azure_ctx,
                bootstrap_outputs=bootstrap,
                tf_outputs=tf_outputs,
                prepared=prepared,
                state_dir=state_dir,
            )
            saved = json.loads((state_dir / "assurance-release.json").read_text(encoding="utf-8"))

        self.assertEqual(release_marker, result)
        self.assertEqual(release_marker, saved)
        script = run_on_vm.call_args.args[2]
        config_line = next(line for line in script.splitlines() if '> "$WORK/assurance-config.json"' in line)
        config = json.loads(base64.b64decode(config_line.split("'")[1]))
        self.assertEqual(
            "/var/lib/airlinedemo/demo1/repo/backend/AirlineDemo.Api.Tests/Fixtures/FoundryEvaluation/v5",
            config["fixtureDir"],
        )
        self.assertEqual(2, len(az_calls))
        self.assertIn("assign", az_calls[0])
        self.assertIn("remove", az_calls[1])
        self.assertIn(tf_outputs["foundry_agent_setup"]["value"]["evaluator_identity_resource_id"], az_calls[0])
        self.assertIn(tf_outputs["foundry_agent_setup"]["value"]["runtime_identity_resource_id"], az_calls[0])
        self.assertIn(tf_outputs["foundry_agent_setup"]["value"]["evaluator_identity_resource_id"], az_calls[1])
        self.assertIn(tf_outputs["foundry_agent_setup"]["value"]["runtime_identity_resource_id"], az_calls[1])


if __name__ == "__main__":
    unittest.main()
