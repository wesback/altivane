namespace AirlineDemo.Api.Tests;

using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;

public sealed class SignedReleaseWorkflowTests
{
    private const string WorkflowPath = ".github/workflows/release.yml";
    private const string IsolatedWorkflowPath = ".github/workflows/release-isolated.yml";

    [Fact]
    public void Demo_release_keeps_environment_without_manual_approval_preflight()
    {
        var workflow = ReadWorkflow();

        Assert.Matches(@"environment:\s*production-release", workflow);
        Assert.DoesNotContain("environment: ''", workflow);

        var release = JobBody(workflow, "release");
        Assert.DoesNotContain("needs: preflight", release);
        Assert.DoesNotContain("required_reviewers", workflow);
        Assert.DoesNotContain("RELEASE_GOVERNANCE_TOKEN", workflow);
        Assert.DoesNotContain("PRODUCT_OWNER_LOGIN", workflow);
        Assert.DoesNotContain("  preflight:", workflow);
        Assert.Matches(@"environment:\s*production-release", release);
    }

    // AC: M-12. Deployment only follows a successful build of trusted CI: the build run must be a
    // successful push to main from .github/workflows/build.yml, checked via the Actions API before signing.
    [Fact]
    public void Release_verifies_build_run_is_trusted_ci_before_signing()
    {
        var workflow = ReadWorkflow();
        var provenance = StepBody(workflow, "Verify build run provenance");

        Assert.Contains("repos/$REPO/actions/runs/$BUILD_RUN_ID", provenance);
        Assert.Contains(".github/workflows/build.yml", provenance);
        Assert.Contains("\"$event\" != \"push\"", provenance);
        Assert.Contains("\"$branch\" != \"main\"", provenance);
        Assert.Contains("\"$conclusion\" != \"success\"", provenance);
        Assert.Contains("exit 1", provenance);
        Assert.True(workflow.IndexOf("- name: Verify build run provenance", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Sign image digest", StringComparison.Ordinal),
            "Build run provenance must be verified before the digest is signed.");
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void Release_requires_github_cli_in_the_runner_image(
        bool installed, int expectedExitCode)
    {
        var workflow = ReadWorkflow();
        var script = RunScript(workflow, "Ensure GitHub CLI is available");
        var result = RunGitHubCliSetup(script, installed);

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Empty(result.Calls);
        if (installed)
            Assert.Equal("gh version test\n", result.Output);
        else
            Assert.Contains("private runner image must provide GitHub CLI", result.Output);
        Assert.True(workflow.IndexOf("- name: Ensure GitHub CLI is available", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Verify build run provenance", StringComparison.Ordinal));
    }

    // AC: M-12. OIDC: federated credentials only, no stored cloud secrets.
    [Fact]
    public void Release_authenticates_with_oidc_and_stores_no_cloud_secrets()
    {
        var workflow = ReadWorkflow();

        Assert.Contains("id-token: write", workflow);
        Assert.Matches(@"azure/login@[0-9a-f]{40} # v2\.\d+\.\d+", workflow);
        Assert.DoesNotContain("creds:", workflow);
        Assert.DoesNotContain("client-secret", workflow, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("AZURE_CREDENTIALS", workflow);
        Assert.DoesNotContain("secrets.AZURE", workflow, StringComparison.OrdinalIgnoreCase);
    }

    // AC: M-12. Mutable tags are rejected: the input must be a sha256 digest.
    [Fact]
    public void Release_rejects_mutable_tags_and_requires_sha256_digest()
    {
        var workflow = ReadWorkflow();

        Assert.Contains("^sha256:[0-9a-f]{64}$", workflow);
        Assert.Contains("tags and other references are rejected", workflow);
        Assert.Contains("@$IMAGE_DIGEST", workflow);
    }

    // AC: image is signed with Notation via the Azure Key Vault key, and verified before deploy.
    [Fact]
    public void Release_signs_with_notation_and_key_vault_key()
    {
        var step = StepBody(ReadWorkflow(), "Sign image digest");

        Assert.Contains("notation sign", step);
        Assert.Contains("--plugin azure-kv", step);
        Assert.Contains("--id \"$SIGNING_KEY_ID\"", step);
        Assert.Contains("--force-referrers-tag=false", step);
        Assert.DoesNotContain("--allow-referrers-api", step);
    }

    [Fact]
    public void Release_selects_cli_credentials_and_the_self_signed_certificate()
    {
        var workflow = ReadWorkflow();
        var sign = StepBody(workflow, "Sign image digest");

        Assert.Contains("--plugin-config self_signed=true", sign);
        Assert.Contains("--plugin-config credential_type=azurecli", sign);
        Assert.True(workflow.IndexOf("- name: Azure login (OIDC)", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Sign image digest", StringComparison.Ordinal));
    }

    // AC: signing verifies the certificate and digest; activation is owned by the Foundry coordinator.
    [Fact]
    public void Release_verifies_signature_and_digest_without_deploying()
    {
        var workflow = ReadWorkflow();
        var verify = StepBody(workflow, "Verify signature and digest");

        Assert.Contains("notation verify \"$ACR_LOGIN_SERVER/$IMAGE_REPOSITORY@$IMAGE_DIGEST\"", verify);
        Assert.Contains("if [[ \"$actual\" != \"$IMAGE_DIGEST\" ]]; then", verify);
        Assert.Contains("digest mismatch", verify);
        Assert.Contains("exit 1", verify);

        // Fail closed: no workflow step may ignore a verification failure.
        Assert.Contains("set -euo pipefail", verify);
        Assert.DoesNotContain("|| true", workflow);
        Assert.DoesNotContain("continue-on-error", workflow, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("if:", verify);
        Assert.DoesNotContain("az containerapp", workflow, StringComparison.OrdinalIgnoreCase);

        // Trust: the signing certificate is downloaded from Key Vault, added to Notation's CA trust store, and a strict
        // trust policy pins the certificate subject and the registry scope before `notation verify` runs.
        Assert.Contains("az keyvault certificate download", verify);
        Assert.Contains("notation cert add --type ca --store airlinedemo", verify);
        const string clearStore = "rm -rf \"$HOME/.config/notation/truststore/x509/ca/airlinedemo\"";
        Assert.Contains(clearStore, verify);
        Assert.True(verify.IndexOf(clearStore, StringComparison.Ordinal) < verify.IndexOf("notation cert add", StringComparison.Ordinal),
            "A stale trust store from an earlier run on a self-hosted runner must be cleared before the certificate is added.");
        Assert.Contains("trustpolicy.json", verify);
        Assert.Contains("--arg scope \"$ACR_LOGIN_SERVER/$IMAGE_REPOSITORY\"", verify);
        Assert.Contains("registryScopes: [$scope]", verify);
        Assert.Contains("signatureVerification: {level: \"strict\"}", verify);
        Assert.Contains("x509.subject: \\($subject)", verify);
        Assert.Contains("AZURE_KV_SIGNING_CERT_SUBJECT", verify);
        Assert.True(verify.IndexOf("trustpolicy.json", StringComparison.Ordinal) < verify.IndexOf("notation verify", StringComparison.Ordinal),
            "The trust policy must be written before notation verify runs.");
        var signIndex = workflow.IndexOf("- name: Sign image digest", StringComparison.Ordinal);
        Assert.True(signIndex >= 0 && signIndex < workflow.IndexOf("- name: Verify signature and digest", StringComparison.Ordinal),
            "The image must be signed before signature and digest verification.");
        Assert.True(workflow.IndexOf("- name: Verify signature and digest", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Retain release evidence", StringComparison.Ordinal),
            "Signature and digest verification must run before evidence retention.");
    }

    [Theory]
    [InlineData(true, true, true, 0, true, true)]
    [InlineData(false, true, true, 23, true, false)]
    [InlineData(true, false, true, 1, true, true)]
    [InlineData(true, true, false, 1, false, false)]
    public void Release_verification_fails_closed(
        bool validSignature, bool matchingDigest, bool hasSubject, int expectedExitCode,
        bool verificationAttempted, bool registryQueried)
    {
        var script = RunScript(ReadWorkflow(), "Verify signature and digest");
        var result = RunSignatureCheck(script, validSignature, matchingDigest, hasSubject);
        var digest = "sha256:" + new string('a', 64);

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(verificationAttempted, result.Calls.Contains(
            $"notation verify registry.example.invalid/airline-api@{digest}", StringComparison.Ordinal));
        Assert.Equal(registryQueried, result.Calls.Contains(
            $"az acr repository show --name synthetic-registry --image airline-api@{digest} --query digest -o tsv",
            StringComparison.Ordinal));
        if (!matchingDigest)
        {
            Assert.Contains("digest mismatch", result.Output);
        }
        if (!hasSubject)
        {
            Assert.Contains("are required to trust the signing certificate", result.Output);
        }
    }

    [Theory]
    [InlineData(null, true, true, 0, true, true)]
    [InlineData(null, false, true, 23, true, false)]
    [InlineData(null, true, false, 1, true, true)]
    [InlineData("", true, true, 1, false, false)]
    [InlineData("   ", true, true, 1, false, false)]
    [InlineData("O=Synthetic,ST=Example,C=ZZ", true, true, 1, false, false)]
    [InlineData("CN=other,O=Synthetic,ST=Example,C=ZZ", true, true, 1, false, false)]
    [InlineData("*", true, true, 1, false, false)]
    public void Isolated_release_verification_requires_the_complete_operator_subject(
        string? configuredSubject, bool validSignature, bool matchingDigest, int expectedExitCode,
        bool verificationAttempted, bool registryQueried)
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepoRoot(), IsolatedWorkflowPath)).Replace("\r\n", "\n");
        Assert.Contains("SIGNING_CERT_SUBJECT: ${{ vars.AZURE_KV_SIGNING_CERT_SUBJECT }}", workflow);
        Assert.Contains("AZURE_KV_SIGNING_CERT_SUBJECT is required", StepBody(workflow, "Verify isolated target"));
        var script = RunScript(workflow, "Verify signature and digest");
        var result = RunSignatureCheck(script, validSignature, matchingDigest, true, configuredSubject);
        var digest = "sha256:" + new string('a', 64);

        Assert.Equal(expectedExitCode, result.ExitCode);
        Assert.Equal(verificationAttempted, result.Calls.Contains(
            $"notation verify registry.example.invalid/airline-api@{digest}", StringComparison.Ordinal));
        Assert.Equal(registryQueried, result.Calls.Contains(
            $"az acr repository show --name synthetic-registry --image airline-api@{digest} --query digest -o tsv",
            StringComparison.Ordinal));
        if (verificationAttempted)
        {
            using var policy = JsonDocument.Parse(result.TrustPolicy);
            var statement = policy.RootElement.GetProperty("trustPolicies")[0];
            Assert.Equal("strict", statement.GetProperty("signatureVerification").GetProperty("level").GetString());
            Assert.Equal("registry.example.invalid/airline-api", statement.GetProperty("registryScopes")[0].GetString());
            Assert.Equal("x509.subject: " + result.ConfiguredSubject, statement.GetProperty("trustedIdentities")[0].GetString());
        }
        else
        {
            Assert.DoesNotContain("notation cert add", result.Calls);
            Assert.Contains("AZURE_KV_SIGNING_CERT_SUBJECT", result.Output);
        }
    }

    [Fact]
    public void Bootstrap_compatibility_input_never_skips_checks_or_deploys()
    {
        var workflow = ReadWorkflow();

        Assert.Matches(@"bootstrap_only:\s+description: [^\n]+\s+required: false\s+default: false\s+type: boolean", workflow);
        Assert.Matches(@"environment:\s*production-release", JobBody(workflow, "release"));
        Assert.DoesNotContain("bootstrap_only", StepBody(workflow, "Verify build run provenance"));
        Assert.DoesNotContain("bootstrap_only", StepBody(workflow, "Verify build evidence present"));
        Assert.DoesNotContain("bootstrap_only", StepBody(workflow, "Sign image digest"));
        Assert.DoesNotContain("bootstrap_only", StepBody(workflow, "Verify signature and digest"));
        Assert.DoesNotContain("inputs.bootstrap_only", workflow);
        Assert.DoesNotContain("az containerapp", workflow, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("if: always()", StepBody(workflow, "Retain release evidence"));
    }

    // AC: private registry use. The ACR must resolve to a private address; public resolution fails the release.
    [Fact]
    public void Release_requires_private_registry_endpoint()
    {
        var step = StepBody(ReadWorkflow(), "Private registry connectivity");

        Assert.Contains("getent hosts", step);
        Assert.Contains("private endpoint is required", step);
        Assert.Contains("resolves to public address", step);
        Assert.Contains("10\\.", step);
    }

    // AC: private registry use. The release job must run on a private-network runner, not a hosted runner.
    [Fact]
    public void Release_job_runs_on_private_network_runner()
    {
        var workflow = ReadWorkflow();

        Assert.Contains("runs-on: [self-hosted, linux, x64, private-acr]", workflow);
        Assert.DoesNotContain("runs-on: ubuntu-latest\n    timeout-minutes: 30", workflow);
    }

    // ACR refresh credentials must be exchanged before repository API reads.
    [Fact]
    public void Signature_export_exchanges_refresh_token_for_repository_scoped_access()
    {
        var step = StepBody(ReadWorkflow(), "Sign image digest");

        Assert.Contains("--data-urlencode \"grant_type=refresh_token\"", step);
        Assert.Contains("--data-urlencode \"service=$ACR_LOGIN_SERVER\"", step);
        Assert.Contains("--data-urlencode \"scope=repository:$IMAGE_REPOSITORY:pull\"", step);
        Assert.Contains("--data-urlencode \"refresh_token=$refresh_token\"", step);
        Assert.Contains("\"https://$ACR_LOGIN_SERVER/oauth2/token\"", step);
        Assert.Equal(3, Regex.Matches(step, Regex.Escape("-H \"Authorization: Bearer $token\"")).Count);
        Assert.DoesNotContain("-u \"00000000-0000-0000-0000-000000000000:", step);
    }

    [Theory]
    [InlineData("{\"access_token\":\"opaque-access\"}", 0, "opaque-access\n")]
    [InlineData("{}", 4, "")]
    [InlineData("{\"access_token\":\"\"}", 4, "")]
    [InlineData("{\"access_token\":null}", 4, "")]
    [InlineData("{\"access_token\":42}", 4, "")]
    [InlineData("{\"error\":\"invalid_grant\"}", 4, "")]
    public async Task Signature_export_requires_a_nonempty_access_token(
        string response, int expectedExitCode, string expectedOutput)
    {
        var step = StepBody(ReadWorkflow(), "Sign image digest");
        var filter = Regex.Match(step, @"\|\s*jq -er '([^']+)'");
        Assert.True(filter.Success, "The access-token exchange must fail closed when its response has no usable token.");
        var psi = new ProcessStartInfo("jq")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-er");
        psi.ArgumentList.Add(filter.Groups[1].Value);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("jq could not be started.");
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        process.StandardInput.Write(response);
        process.StandardInput.Close();
        var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(expectedExitCode, process.ExitCode);
        Assert.Equal(expectedOutput, stdout.Replace("\r\n", "\n"));
        Assert.Equal("", await stderr);
    }

    // AC: SBOM, audit output, and signature retained for 90 days; missing artifacts fail the release.
    [Fact]
    public void Release_retains_sbom_audit_and_signature_for_90_days()
    {
        var workflow = ReadWorkflow();
        var retain = StepBody(workflow, "Retain release evidence");

        Assert.Contains("retention-days: 90", retain);
        Assert.Contains("if-no-files-found: error", retain);
        Assert.Contains("sbom/", retain);
        Assert.Contains("audit/", retain);
        Assert.Contains("artifacts/signature/", retain);
    }

    [Fact]
    public void Release_fails_when_build_evidence_is_missing()
    {
        var step = StepBody(ReadWorkflow(), "Verify build evidence present");

        Assert.Contains("test -s evidence/sbom/dotnet-sbom.cdx.json", step);
        Assert.Contains("test -s evidence/sbom/npm-sbom.cdx.json", step);
        Assert.Contains("test -s evidence/audit/dotnet-vulnerable.txt", step);
        Assert.Contains("test -s evidence/audit/npm-audit.json", step);
    }

    [Fact]
    public void Release_downloads_evidence_from_the_build_run()
    {
        var step = StepBody(ReadWorkflow(), "Download build evidence");

        Assert.Contains("name: supply-chain-evidence", step);
        Assert.Contains("run-id: ${{ inputs.build_run_id }}", step);
    }

    // AC: Notation and the Key Vault plugin are installed from pinned, checksum-verified releases before signing.
    [Fact]
    public void Release_installs_pinned_notation_and_key_vault_plugin_before_signing()
    {
        var workflow = ReadWorkflow();
        var install = StepBody(workflow, "Install Notation and Azure Key Vault plugin");

        Assert.Matches(@"NOTATION_SHA256:\s*""[0-9a-f]{64}""", install);
        Assert.Matches(@"AZURE_KV_PLUGIN_SHA256:\s*""[0-9a-f]{64}""", install);
        Assert.Contains("sha256sum -c -", install);
        Assert.Contains("$work/bin", install);
        Assert.DoesNotContain("sudo install", install);
        Assert.Contains("notation-azure-kv", install);
        Assert.True(workflow.IndexOf("- name: Install Notation and Azure Key Vault plugin", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Sign image digest", StringComparison.Ordinal),
            "Notation must be installed before the signing step runs.");
    }

    // AC: RELEASE-DIGEST-01. The digest is read from its own artifact of the specified build run, never the release run.
    [Fact]
    public void Release_downloads_digest_artifact_from_the_named_build_run()
    {
        var workflow = ReadWorkflow();
        var step = StepBody(workflow, "Download image digest");

        Assert.Matches(@"uses: actions/download-artifact@[0-9a-f]{40} # v4\.\d+\.\d+", step);
        Assert.Contains("name: image-digest", step);
        Assert.Contains("path: evidence/image", step);
        Assert.Contains("run-id: ${{ inputs.build_run_id }}", step);
        Assert.Contains("github-token: ${{ github.token }}", step);
        Assert.DoesNotContain("github.run_id", step);
    }

    // AC: RELEASE-DIGEST-02. The requested digest must be well formed and equal the image-digest artifact before signing.
    [Fact]
    public void Release_binds_requested_digest_to_separate_artifact_before_signing()
    {
        var workflow = ReadWorkflow();
        var script = RunScript(workflow, "Verify build evidence present");

        // A malformed value that also matches the artifact must be rejected by the format guard itself.
        var malformed = "sha256:" + new string('A', 64);
        var malformedRun = RunDigestCheck(script, malformed, malformed);
        Assert.Equal(1, malformedRun.ExitCode);
        Assert.Contains("IMAGE_DIGEST must be sha256:<64 lowercase hex>", malformedRun.Output);
        Assert.DoesNotContain("was not produced by build run", malformedRun.Output);

        // Covers every lowercase hex digit, so the guard must accept the full [0-9a-f] range.
        var valid = "sha256:" + string.Concat(Enumerable.Repeat("0123456789abcdef", 4));
        var matching = RunDigestCheck(script, valid, valid);
        Assert.Equal(0, matching.ExitCode);

        var missing = RunDigestCheck(script, valid, artifactDigest: null);
        Assert.Equal(1, missing.ExitCode);

        var other = "sha256:" + new string('b', 64);
        var mismatch = RunDigestCheck(script, valid, other);
        Assert.Equal(1, mismatch.ExitCode);
        Assert.Contains("image digest " + valid + " was not produced by build run 1", mismatch.Output);
        Assert.Contains("image-digest artifact recorded " + other, mismatch.Output);
        Assert.True(workflow.IndexOf("- name: Download image digest", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Verify build evidence present", StringComparison.Ordinal),
            "The image-digest artifact must be downloaded before it is checked.");
        Assert.True(workflow.IndexOf("- name: Verify build evidence present", StringComparison.Ordinal)
            < workflow.IndexOf("- name: Sign image digest", StringComparison.Ordinal),
            "Digest binding must be checked before the digest is signed.");
    }

    // AC: the signature itself is exported and retained, not only an inspection report.
    [Fact]
    public void Release_exports_signature_artifact_before_retention()
    {
        var sign = StepBody(ReadWorkflow(), "Sign image digest");

        Assert.DoesNotContain("notation download", sign);
        Assert.Contains("/v2/$IMAGE_REPOSITORY/referrers/$IMAGE_DIGEST", sign);
        Assert.Contains("application/vnd.cncf.notary.signature", sign);
        Assert.Contains("artifacts/signature/signature.cose", sign);
        Assert.Contains("exported signature does not match its registry digest", sign);
        Assert.Contains("test -s artifacts/signature/signature.cose", sign);
    }

    private static string RunScript(string workflow, string stepName)
    {
        var lines = StepBody(workflow, stepName).Split('\n');
        var runIndex = Array.FindIndex(lines, line => line.Trim() == "run: |");
        Assert.True(runIndex >= 0, $"Workflow step '{stepName}' has no run script.");

        return string.Join('\n', lines.Skip(runIndex + 1).Select(line => line.Length >= 10 ? line[10..] : line.TrimStart()));
    }

    private static (int ExitCode, string Output, string Calls, string TrustPolicy, string ConfiguredSubject) RunSignatureCheck(
        string script, bool validSignature, bool matchingDigest, bool hasSubject, string? configuredSubject = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "release-signature-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bin = Path.Combine(dir, "bin");
            var home = Path.Combine(dir, "home");
            Directory.CreateDirectory(bin);
            Directory.CreateDirectory(home);
            var certificate = Path.Combine(dir, "synthetic-cert.pem");
            using (var key = RSA.Create(2048))
            {
                var request = new CertificateRequest(
                    "CN=release-signing, O=Synthetic, ST=Example, C=ZZ",
                    key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
                File.WriteAllText(certificate, generated.ExportCertificatePem());
            }
            if (hasSubject && configuredSubject is null)
            {
                var subjectProcess = new ProcessStartInfo("openssl")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                foreach (var argument in new[] { "x509", "-in", certificate, "-noout", "-subject", "-nameopt", "RFC2253" })
                {
                    subjectProcess.ArgumentList.Add(argument);
                }
                using var reader = Process.Start(subjectProcess) ?? throw new InvalidOperationException("openssl could not be started.");
                var subjectOutput = reader.StandardOutput.ReadToEnd().Trim();
                var subjectError = reader.StandardError.ReadToEnd();
                reader.WaitForExit();
                Assert.True(reader.ExitCode == 0, subjectError);
                Assert.StartsWith("subject=", subjectOutput);
                configuredSubject = subjectOutput["subject=".Length..];
            }
            var az = Path.Combine(bin, "az");
            var notation = Path.Combine(bin, "notation");
            var calls = Path.Combine(dir, "calls");
            File.WriteAllText(az, """
                #!/bin/bash
                set -euo pipefail
                printf 'az %s\n' "$*" >> "$CALLS"
                if [[ "$1 $2 $3" == "keyvault certificate download" ]]; then
                  cp "$CERT_FIXTURE" "$RUNNER_TEMP/signing-cert.pem"
                elif [[ "$1 $2 $3" == "acr repository show" ]]; then
                  printf '%s\n' "$REGISTRY_DIGEST"
                else
                  exit 2
                fi
                """.Replace("\r\n", "\n"));
            File.WriteAllText(notation, """
                #!/bin/bash
                set -euo pipefail
                printf 'notation %s\n' "$*" >> "$CALLS"
                if [[ "$1 $2" == "cert add" ]]; then mkdir -p "$XDG_CONFIG_HOME/notation"; fi
                if [[ "$1" == verify && "$VALID_SIGNATURE" == false ]]; then exit 23; fi
                """.Replace("\r\n", "\n"));
            if (!OperatingSystem.IsWindows())
            {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(az, mode);
                File.SetUnixFileMode(notation, mode);
            }

            var scriptPath = Path.Combine(dir, "verify.sh");
            File.WriteAllText(scriptPath, script);
            var digest = "sha256:" + new string('a', 64);
            var psi = new ProcessStartInfo("bash", scriptPath)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            psi.Environment["HOME"] = home;
            psi.Environment["XDG_CONFIG_HOME"] = dir;
            psi.Environment["RUNNER_TEMP"] = dir;
            psi.Environment["CALLS"] = calls;
            psi.Environment["CERT_FIXTURE"] = certificate;
            psi.Environment["KV_NAME"] = "synthetic-vault";
            psi.Environment["SIGNING_CERT_NAME"] = "synthetic-cert";
            psi.Environment["SIGNING_CERT_SUBJECT"] = hasSubject ? configuredSubject : "";
            psi.Environment["ACR_NAME"] = "synthetic-registry";
            psi.Environment["ACR_LOGIN_SERVER"] = "registry.example.invalid";
            psi.Environment["IMAGE_REPOSITORY"] = "airline-api";
            psi.Environment["IMAGE_DIGEST"] = digest;
            psi.Environment["REGISTRY_DIGEST"] = matchingDigest ? digest : "sha256:" + new string('b', 64);
            psi.Environment["VALID_SIGNATURE"] = validSignature ? "true" : "false";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("bash could not be started.");
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            var policy = Path.Combine(dir, "notation", "trustpolicy.json");
            return (process.ExitCode, stdout + stderr.Result, File.Exists(calls) ? File.ReadAllText(calls) : "",
                File.Exists(policy) ? File.ReadAllText(policy) : "", configuredSubject ?? "");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // Runs a release check script in a temporary directory with the evidence files present.
    // A null artifactDigest means evidence/image/digest.txt is absent.
    private static (int ExitCode, string Output) RunDigestCheck(string script, string requestedDigest, string? artifactDigest)
    {
        var dir = Path.Combine(Path.GetTempPath(), "release-digest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "evidence", "sbom"));
            Directory.CreateDirectory(Path.Combine(dir, "evidence", "audit"));
            Directory.CreateDirectory(Path.Combine(dir, "evidence", "image"));
            File.WriteAllText(Path.Combine(dir, "evidence", "sbom", "dotnet-sbom.cdx.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "evidence", "sbom", "npm-sbom.cdx.json"), "{}");
            File.WriteAllText(Path.Combine(dir, "evidence", "audit", "dotnet-vulnerable.txt"), "none");
            File.WriteAllText(Path.Combine(dir, "evidence", "audit", "npm-audit.json"), "{}");
            if (artifactDigest is not null)
            {
                File.WriteAllText(Path.Combine(dir, "evidence", "image", "digest.txt"), artifactDigest + "\n");
            }

            var scriptPath = Path.Combine(dir, "check.sh");
            File.WriteAllText(scriptPath, script);

            var psi = new ProcessStartInfo("bash", scriptPath)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["IMAGE_DIGEST"] = requestedDigest;
            psi.Environment["BUILD_RUN_ID"] = "1";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("bash could not be started.");
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout + stderr.Result);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static (int ExitCode, string Output, string Calls) RunGitHubCliSetup(
        string script, bool installed)
    {
        var dir = Path.Combine(Path.GetTempPath(), "release-cli-" + Guid.NewGuid().ToString("N"));
        try
        {
            var bin = Path.Combine(dir, "bin");
            Directory.CreateDirectory(bin);
            var gh = Path.Combine(dir, "gh");
            var sudo = Path.Combine(bin, "sudo");
            var calls = Path.Combine(dir, "calls");
            File.WriteAllText(gh, "#!/bin/bash\nprintf 'gh version test\\n'\n");
            File.WriteAllText(sudo, """
                #!/bin/bash
                set -euo pipefail
                printf '%s\n' "$*" >> "$APT_CALLS"
                if [[ "$*" == "apt-get install -y gh" ]]; then
                  if [[ "$INSTALL_FAILS" == true ]]; then exit 42; fi
                  /bin/cp "$GH_STUB" "$TOOLS/gh"
                fi
                """.Replace("\r\n", "\n"));
            if (!OperatingSystem.IsWindows())
            {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                File.SetUnixFileMode(gh, mode);
                File.SetUnixFileMode(sudo, mode);
            }
            if (installed)
            {
                File.Copy(gh, Path.Combine(bin, "gh"));
            }

            var scriptPath = Path.Combine(dir, "setup.sh");
            File.WriteAllText(scriptPath, script);
            var psi = new ProcessStartInfo("bash", scriptPath)
            {
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["PATH"] = bin;
            psi.Environment["APT_CALLS"] = calls;
            psi.Environment["TOOLS"] = bin;
            psi.Environment["GH_STUB"] = gh;
            psi.Environment["INSTALL_FAILS"] = "false";

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("bash could not be started.");
            var stderr = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, stdout + stderr.Result, File.Exists(calls) ? File.ReadAllText(calls) : "");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string ReadWorkflow() =>
        File.ReadAllText(Path.Combine(FindRepoRoot(), WorkflowPath)).Replace("\r\n", "\n");

    private static string JobBody(string workflow, string jobName)
    {
        var header = $"\n  {jobName}:\n";
        var start = workflow.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Workflow job '{jobName}' is missing.");

        var next = Regex.Match(workflow[(start + header.Length)..], @"\n  [A-Za-z][\w-]*:\n");
        return next.Success ? workflow.Substring(start, header.Length + next.Index) : workflow[start..];
    }

    private static string StepBody(string workflow, string stepName)
    {
        var header = $"- name: {stepName}";
        var start = workflow.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Workflow step '{stepName}' is missing.");

        var next = workflow.IndexOf("\n      - ", start + header.Length, StringComparison.Ordinal);
        return next < 0 ? workflow[start..] : workflow[start..next];
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, WorkflowPath)))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root with .github/workflows/release.yml not found.");
    }
}
