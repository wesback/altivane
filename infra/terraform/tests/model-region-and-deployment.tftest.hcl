mock_provider "azuread" {
  override_during = plan
  mock_data "azuread_client_config" {
    defaults = { object_id = "00000000-0000-0000-0000-0000000000d0" }
  }
  mock_resource "azuread_application" {
    defaults = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }
  mock_resource "azuread_service_principal" {
    defaults = { object_id = "00000000-0000-0000-0000-0000000000b1" }
  }
}
mock_provider "azurerm" {}
mock_provider "azapi" {}

variables {
  signing_certificate_subject           = "CN=release-signing, O=Synthetic, ST=Example, C=ZZ"
  github_oidc_subject_prefix            = "repo:example@1/demo@2"
  subscription_id                       = "00000000-0000-0000-0000-000000000000"
  tenant_id                             = "11111111-1111-1111-1111-111111111111"
  gateway_api_management_tier           = "Developer"
  gateway_private_link_enabled          = false
  location                              = "uksouth"
  resource_group_name                   = "rg-demo-test"
  vnet_address_space                    = ["10.60.0.0/16"]
  app_subnet_cidr                       = "10.60.1.0/24"
  private_endpoint_subnet_cidr          = "10.60.2.0/24"
  presenter_reviewer_cidrs              = ["203.0.113.0/24"]
  egress_allowed_destinations           = ["198.51.100.0/24"]
  sql_server_name                       = "sql-demo-test"
  sql_admin_group_name                  = "grp-demo-sql-admins"
  sql_admin_group_object_id             = "22222222-2222-2222-2222-222222222222"
  storage_account_name                  = "stdemotest"
  key_vault_name                        = "kv-demo-test"
  model_deployment_name                 = "gpt-demo-test"
  model_name                            = "gpt-demo-model"
  model_version                         = "0000-00-00"
  gateway_approved_application_identity = "55555555-5555-5555-5555-555555555555"
  terraform_principal_object_id         = "33333333-3333-3333-3333-333333333333"
  budget_amount                         = 100
  budget_start_date                     = "2026-11-01T00:00:00Z"
  budget_contact_emails                 = ["ops@example.invalid"]
  telemetry_reader_group_id             = "44444444-4444-4444-4444-444444444444"
  sql_database_name                     = "airlinedemo"
  acr_name                              = "acrdemotest"
  container_apps_environment_name       = "cae-demo-test"
  container_app_name                    = "ca-airline-demo-test"
  image_digest                          = "sha256:0000000000000000000000000000000000000000000000000000000000000000"
  demo_passcode_secret_uri              = "https://kv-demo-test.vault.azure.net/secrets/demo-passcode"
  security_response_owner               = { name = "Response Owner", email = "owner@example.invalid" }
  security_alert_settings               = { enabled = true, failure_threshold = 5, window_minutes = 15, evaluation_frequency_minutes = 5 }
  terraform_state_backend = {
    storage_account_name = "stdemotfstate"
    container_name       = "tfstate"
    key                  = "demo.tfstate"
    use_azuread_auth     = true
    locking_enabled      = true
  }
}

run "standalone_openai_resources_are_removed" {
  command = plan
  assert {
    condition = (
      !strcontains(file("main.tf"), "resource \"azurerm_cognitive_account\" \"model\"") &&
      !strcontains(file("main.tf"), "resource \"azurerm_cognitive_deployment\" \"model\"") &&
      !strcontains(file("main.tf"), "resource \"azurerm_cognitive_deployment\" \"evaluation\"") &&
      !contains(keys(local.private_endpoints), "model") &&
      length(azurerm_cognitive_deployment.foundry) == 0 &&
      length(azurerm_role_assignment.gateway_cognitive_services) == 0
    )
    error_message = "Bootstrap must not provision standalone OpenAI resources, deployments, endpoints or inference grants."
  }
}

run "model_gateway_targets_only_the_foundry_project_route" {
  command = plan
  assert {
    condition = (
      !strcontains(file("main.tf"), "azurerm_api_management_api\" \"gateway_model") &&
      !strcontains(file("main.tf"), "chat/completions") &&
      !strcontains(local.foundry_gateway_policy, "conversation") &&
      strcontains(local.foundry_gateway_policy, "<set-backend-service base-url=\"https://${local.foundry_account_name}.services.ai.azure.com/api\" />") &&
      strcontains(local.foundry_gateway_policy, "<authentication-managed-identity resource=\"https://ai.azure.com\" />")
    )
    error_message = "The gateway may reach only the Foundry project Responses route, with no direct chat-completions fallback."
  }
}

run "rejects_empty_model_deployment_name" {
  command = plan
  variables {
    model_deployment_name = "   "
  }
  expect_failures = [var.model_deployment_name]
}

run "rejects_empty_model_name" {
  command = plan
  variables {
    model_name = ""
  }
  expect_failures = [var.model_name]
}

run "rejects_unsafe_native_alias" {
  command = plan
  variables {
    model_deployment_name = "gpt'unsafe"
  }
  expect_failures = [var.model_deployment_name]
}

run "rejects_empty_model_version" {
  command = plan
  variables {
    model_version = " "
  }
  expect_failures = [var.model_version]
}

run "foundry_model_namespace_stays_private_and_keyless" {
  command = plan
  assert {
    condition = (
      local.foundry_template.resources[0].kind == "AIServices" &&
      local.foundry_template.resources[0].properties.publicNetworkAccess == "Disabled" &&
      local.foundry_template.resources[0].properties.disableLocalAuth &&
      azurerm_private_dns_zone.demo["model"].name == "privatelink.openai.azure.com" &&
      azurerm_private_dns_zone_virtual_network_link.demo["model"].private_dns_zone_name == "privatelink.openai.azure.com"
    )
    error_message = "Foundry's OpenAI-compatible model namespace is not a standalone OpenAI resource and must stay private/keyless."
  }
}
