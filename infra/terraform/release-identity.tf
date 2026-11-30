# Workflow identities for building, signing, and releasing digest-pinned images (FR-011, AC-018, AC-019).
# GitHub Actions authenticates with OIDC federation: no client secret, storage key, or registry password is stored.

variable "signing_certificate_name" {
  description = "Name of the Key Vault certificate whose public part verifies image signatures."
  type        = string
  default     = "release-image-signing-certificate"
  nullable    = false
}

variable "signing_certificate_subject" {
  description = "Operator-supplied distinguished name for the image-signing certificate"
  type        = string
  nullable    = false
  validation {
    condition     = length(trimspace(var.signing_certificate_subject)) > 0
    error_message = "signing_certificate_subject must be supplied by the operator."
  }
}

variable "github_oidc_subject_prefix" {
  description = "Immutable GitHub OIDC repository subject prefix supplied by the operator."
  type        = string
  nullable    = false
  validation {
    condition     = can(regex("^repo:[A-Za-z0-9-]+@[0-9]+/[A-Za-z0-9._-]+@[0-9]+$", var.github_oidc_subject_prefix))
    error_message = "github_oidc_subject_prefix must contain the GitHub owner and repository names and immutable numeric IDs."
  }
  validation {
    condition = !var.enable_build_runner || var.build_runner_github_repository == null ? true : (
      lower(trimprefix(replace(var.github_oidc_subject_prefix, "/@[0-9]+/", ""), "repo:")) == lower(var.build_runner_github_repository)
    )
    error_message = "The build runner repository must match the GitHub OIDC subject repository."
  }
}

locals {
  github_oidc_issuer                 = "https://token.actions.githubusercontent.com"
  github_audience                    = "api://AzureADTokenExchange"
  github_subject_prefix              = var.github_oidc_subject_prefix
  github_isolated_environment_prefix = "airlinedemo-${local.name_prefix}-${local.build_runner_registration_id}"
  github_build_environment           = "${local.github_isolated_environment_prefix}-build"
  github_release_environment         = "${local.github_isolated_environment_prefix}-release"
  # Key Vault creates the key that backs a certificate under the certificate's name, so this is the signing key.
  signing_key_id = "${azurerm_key_vault.kv.id}/keys/${var.signing_certificate_name}"
}

resource "azurerm_user_assigned_identity" "build" {
  name                = "id-airline-build"
  location            = azurerm_resource_group.demo.location
  resource_group_name = azurerm_resource_group.demo.name
}

resource "azurerm_user_assigned_identity" "release" {
  name                = "id-airline-release"
  location            = azurerm_resource_group.demo.location
  resource_group_name = azurerm_resource_group.demo.name
}

# Build workflow: runs only from main, pushes images to the private ACR.
resource "azurerm_federated_identity_credential" "build" {
  name                      = "fic-airline-build-main"
  user_assigned_identity_id = azurerm_user_assigned_identity.build.id
  audience                  = [local.github_audience]
  issuer                    = local.github_oidc_issuer
  subject                   = var.build_runner_isolated ? "${local.github_subject_prefix}:environment:${local.github_build_environment}" : "${local.github_subject_prefix}:ref:refs/heads/main"
}

# Release workflow: runs only inside the production-release environment, which requires product-owner approval.
resource "azurerm_federated_identity_credential" "release" {
  name                      = "fic-airline-release-production"
  user_assigned_identity_id = azurerm_user_assigned_identity.release.id
  audience                  = [local.github_audience]
  issuer                    = local.github_oidc_issuer
  subject                   = var.build_runner_isolated ? "${local.github_subject_prefix}:environment:${local.github_release_environment}" : "${local.github_subject_prefix}:environment:production-release"
}

output "isolated_workflow_bindings" {
  description = "Deployment-specific runner label and GitHub environments; null when isolation is disabled"
  value = var.build_runner_isolated ? {
    runner_label        = local.build_runner_label
    runner_name         = local.build_runner_registration_name
    build_environment   = local.github_build_environment
    release_environment = local.github_release_environment
  } : null
}

resource "azurerm_role_assignment" "build_acr_push" {
  scope                = azurerm_container_registry.acr.id
  role_definition_name = "AcrPush"
  principal_id         = azurerm_user_assigned_identity.build.principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_role_assignment" "release_acr_push" {
  scope                = azurerm_container_registry.acr.id
  role_definition_name = "AcrPush"
  principal_id         = azurerm_user_assigned_identity.release.principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_key_vault_certificate" "signing" {
  name         = var.signing_certificate_name
  key_vault_id = azurerm_key_vault.kv.id

  # Keep private executor connectivity until the data-plane operation completes, including destroy.
  depends_on = [
    azurerm_role_assignment.terraform_kv_certificates,
    azurerm_private_endpoint.demo,
    azurerm_private_dns_zone_virtual_network_link.demo,
    azurerm_private_dns_zone_virtual_network_link.executor,
    azurerm_virtual_network_peering.app_to_executor,
    azurerm_virtual_network_peering.executor_to_app,
    azurerm_network_security_perimeter_association.key_vault,
  ]

  certificate_policy {
    issuer_parameters {
      name = "Self"
    }

    key_properties {
      exportable = false
      key_size   = 3072
      key_type   = "RSA"
      reuse_key  = true
    }

    secret_properties {
      content_type = "application/x-pkcs12"
    }

    lifetime_action {
      action {
        action_type = "AutoRenew"
      }
      trigger {
        lifetime_percentage = 80
      }
    }

    x509_certificate_properties {
      # Notation trust policies reject an identity without C, ST and O attributes.
      subject            = var.signing_certificate_subject
      key_usage          = ["digitalSignature"]
      validity_in_months = 12
    }
  }
}

resource "azurerm_role_assignment" "release_signing_key" {
  scope                = local.signing_key_id
  role_definition_name = "Key Vault Crypto User"
  principal_id         = azurerm_user_assigned_identity.release.principal_id
  principal_type       = "ServicePrincipal"

  # The key scope only exists once the certificate has created it.
  depends_on = [azurerm_key_vault_certificate.signing]
}

resource "azurerm_role_assignment" "release_signing_certificate" {
  scope                = azurerm_key_vault_certificate.signing.resource_manager_versionless_id
  role_definition_name = "Key Vault Certificate User"
  principal_id         = azurerm_user_assigned_identity.release.principal_id
  principal_type       = "ServicePrincipal"
}
