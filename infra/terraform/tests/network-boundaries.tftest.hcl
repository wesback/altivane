run "independent_executor_uses_peering_and_shared_blob_dns" {
  command = plan
  variables {
    deployment_executor = {
      vnet_id          = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-tfstate/providers/Microsoft.Network/virtualNetworks/vnet-executor"
      blob_dns_zone_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-tfstate/providers/Microsoft.Network/privateDnsZones/privatelink.blob.core.windows.net"
      principal_id     = "11111111-1111-1111-1111-111111111111"
    }
  }
  assert {
    condition = (
      length(azurerm_virtual_network_peering.app_to_executor) == 1 &&
      azurerm_virtual_network_peering.app_to_executor[0].remote_virtual_network_id == var.deployment_executor.vnet_id &&
      azurerm_virtual_network_peering.executor_to_app[0].resource_group_name == "rg-demo-tfstate" &&
      azurerm_virtual_network_peering.executor_to_app[0].virtual_network_name == "vnet-executor"
    )
    error_message = "The independent executor needs scoped peering in both directions."
  }
  assert {
    condition = (
      !contains(keys(azurerm_private_dns_zone.demo), "blob") &&
      !contains(keys(azurerm_private_dns_zone_virtual_network_link.executor), "blob") &&
      azurerm_private_dns_zone_virtual_network_link.demo["blob"].resource_group_name == "rg-demo-tfstate" &&
      azurerm_private_dns_zone_virtual_network_link.demo["blob"].private_dns_zone_name == "privatelink.blob.core.windows.net" &&
      length(azurerm_private_dns_zone_virtual_network_link.monitor_executor) == 4 &&
      azurerm_private_dns_zone_virtual_network_link.gateway_executor[0].private_dns_zone_name == "azure-api.net" &&
      azurerm_private_dns_zone_virtual_network_link.gateway_executor[0].virtual_network_id == var.deployment_executor.vnet_id &&
      alltrue([for link in azurerm_private_dns_zone_virtual_network_link.monitor_executor : link.virtual_network_id == var.deployment_executor.vnet_id]) &&
      local.blob_dns_zone_id == var.deployment_executor.blob_dns_zone_id
    )
    error_message = "The executor and app must share one Blob namespace, not conflicting linked zones."
  }
  assert {
    condition = (
      azurerm_storage_container.assurance.name == "assurance" &&
      azurerm_storage_container.assurance.container_access_type == "private" &&
      azurerm_role_assignment.app_assurance.role_definition_name == "Storage Blob Data Reader" &&
      length(azurerm_role_assignment.executor_assurance) == 1 &&
      azurerm_role_assignment.executor_assurance[0].role_definition_name == "Storage Blob Data Contributor" &&
      strcontains(file("identity-and-telemetry.tf"), "scope                = azurerm_storage_container.assurance.id") &&
      strcontains(file("identity-and-telemetry.tf"), "principal_id         = var.deployment_executor.principal_id") &&
      strcontains(file("identity-and-telemetry.tf"), "principal_id         = azurerm_user_assigned_identity.app.principal_id")
    )
    error_message = "The app may only read assurance receipts, while the exact deployment executor may write them."
  }
  assert {
    condition = (
      length([
        for env in azurerm_container_app.app[0].template[0].container[0].env :
        env.name if env.name == "Assurance__EvidenceContainerUri"
      ]) == 1 &&
      strcontains(file("container-hosting.tf"), "name  = \"Assurance__EvidenceContainerUri\"") &&
      strcontains(file("container-hosting.tf"), "primary_blob_endpoint") &&
      strcontains(file("container-hosting.tf"), "/assurance")
    )
    error_message = "The application must receive the exact private assurance container URI."
  }
}

run "original_network_creates_no_executor_bridge" {
  command = plan
  override_resource {
    target          = azuread_application.gateway[0]
    override_during = plan
    values = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }
  assert {
    condition = (
      length(azurerm_virtual_network_peering.app_to_executor) == 0 &&
      length(azurerm_virtual_network_peering.executor_to_app) == 0 &&
      length(azurerm_private_dns_zone_virtual_network_link.executor) == 0 &&
      length(azurerm_private_dns_zone_virtual_network_link.monitor_executor) == 0 &&
      length(azurerm_private_dns_zone_virtual_network_link.gateway_executor) == 0 &&
      length(azurerm_private_endpoint.gateway) == 0 &&
      !strcontains(local.foundry_gateway_policy, "PrivateEndpointConnection") &&
      contains(keys(azurerm_private_dns_zone.demo), "blob")
    )
    error_message = "Without an executor configuration the original network must remain unchanged."
  }
}

run "standard_v2_gateway_restricts_agent_api_to_private_link" {
  command = plan
  variables {
    gateway_private_link_enabled = true
    gateway_api_management_tier  = "StandardV2"
    deployment_executor = {
      vnet_id          = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-tfstate/providers/Microsoft.Network/virtualNetworks/vnet-executor"
      blob_dns_zone_id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-tfstate/providers/Microsoft.Network/privateDnsZones/privatelink.blob.core.windows.net"
    }
  }
  override_resource {
    target          = azurerm_subnet.private_endpoints
    override_during = plan
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.Network/virtualNetworks/vnet-demo/subnets/snet-private-endpoints"
    }
  }
  override_resource {
    target          = azurerm_api_management.gateway
    override_during = plan
    values = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.ApiManagement/service/apim-demo-test"
    }
  }
  override_resource {
    target          = azuread_application.gateway[0]
    override_during = plan
    values = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }
  assert {
    condition = (
      azurerm_api_management.gateway.sku_name == "StandardV2_1" &&
      azurerm_api_management.gateway.virtual_network_type == "External" &&
      azurerm_subnet.gateway.delegation[0].service_delegation[0].name == "Microsoft.Web/serverFarms" &&
      length(azurerm_private_endpoint.gateway) == 1 &&
      azurerm_private_endpoint.gateway[0].subnet_id == azurerm_subnet.private_endpoints.id &&
      azurerm_private_endpoint.gateway[0].private_service_connection[0].private_connection_resource_id == azurerm_api_management.gateway.id &&
      azurerm_private_endpoint.gateway[0].private_service_connection[0].subresource_names == tolist(["Gateway"]) &&
      length(azapi_update_resource.gateway_public_network) == 1 &&
      azapi_update_resource.gateway_public_network[0].body.properties.publicNetworkAccess == "Disabled" &&
      strcontains(file("main.tf"), "depends_on = [azurerm_private_endpoint.gateway]") &&
      strcontains(file("foundry-gateway.tf"), "depends_on = [azurerm_api_management_api_policy.foundry]")
    )
    error_message = "The v2 gateway must use a delegated outbound subnet and an inbound private endpoint."
  }
  assert {
    condition = (
      azurerm_private_dns_zone.gateway.name == "privatelink.azure-api.net" &&
      length(azurerm_private_dns_a_record.gateway) == 0 &&
      azurerm_private_dns_zone_virtual_network_link.gateway.resolution_policy == "NxDomainRedirect" &&
      azurerm_private_dns_zone_virtual_network_link.gateway_executor[0].resolution_policy == "NxDomainRedirect"
    )
    error_message = "The v2 gateway must use the private-link DNS zone with fallback for unrelated public endpoints."
  }
  assert {
    condition = (
      var.gateway_api_management_tier == "StandardV2" &&
      var.gateway_private_link_enabled &&
      can(regex("(?s)variable \"gateway_api_management_tier\".*?default\\s+=\\s+\"StandardV2\"", file("variables.tf"))) &&
      can(regex("(?s)variable \"gateway_private_link_enabled\".*?default\\s+=\\s+true", file("variables.tf")))
    )
    error_message = "The module defaults must select the StandardV2 private-link topology together."
  }
  assert {
    condition = (
      strcontains(local.foundry_gateway_policy, "context.Request.PrivateEndpointConnection == null") &&
      strcontains(local.foundry_gateway_policy, "gateway_private_endpoint_required") &&
      can(regex("(?s)PrivateEndpointConnection.*validate-jwt.*rewrite-uri", local.foundry_gateway_policy))
    )
    error_message = "The agent API must reject public ingress before authentication and backend routing."
  }
}

run "private_link_gateway_requires_standard_v2" {
  command = plan
  variables {
    gateway_private_link_enabled = true
    gateway_api_management_tier  = "Developer"
  }
  expect_failures = [azurerm_api_management.gateway]
}

run "standard_v2_gateway_requires_private_link" {
  command = plan
  variables {
    gateway_private_link_enabled = false
    gateway_api_management_tier  = "StandardV2"
  }
  expect_failures = [azurerm_api_management.gateway]
}

mock_provider "azuread" {
  mock_data "azuread_client_config" {
    defaults = {
      object_id = "00000000-0000-0000-0000-0000000000d0"
    }

  }
  mock_resource "azuread_application" {
    defaults = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }
  mock_resource "azuread_service_principal" {
    defaults = {
      object_id = "00000000-0000-0000-0000-0000000000b1"
    }
  }
}
mock_provider "azurerm" {
  mock_resource "azurerm_mssql_server" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.Sql/servers/sql-demo-test"
    }
  }

  mock_resource "azurerm_storage_account" {
    defaults = {
      id                    = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.Storage/storageAccounts/stdemotest"
      primary_blob_endpoint = "https://stdemotest.blob.core.windows.net/"
    }
  }

  mock_resource "azurerm_user_assigned_identity" {
    defaults = {
      client_id    = "99999999-9999-9999-9999-999999999999"
      principal_id = "88888888-8888-8888-8888-888888888888"
    }
  }

  mock_resource "azurerm_cognitive_account" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.CognitiveServices/accounts/cs-demo-test"
    }
  }

  mock_resource "azurerm_key_vault" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.KeyVault/vaults/kv-demo-test"
    }
  }

  mock_resource "azurerm_virtual_network" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.Network/virtualNetworks/vnet-demo"
    }
  }

  mock_resource "azurerm_subnet" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.Network/virtualNetworks/vnet-demo/subnets/snet-private-endpoints"
    }
  }

  mock_resource "azurerm_private_dns_zone" {
    defaults = {
      id = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test/providers/Microsoft.Network/privateDnsZones/privatelink.openai.azure.com"
    }
  }
}
mock_provider "azapi" {}

variables {
  signing_certificate_subject           = "CN=release-signing, O=Synthetic, ST=Example, C=ZZ"
  github_oidc_subject_prefix            = "repo:example@1/demo@2"
  subscription_id                       = "00000000-0000-0000-0000-000000000000"
  tenant_id                             = "11111111-1111-1111-1111-111111111111"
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
  gateway_endpoint                      = "https://apim-demo-test.private.invalid/"
  gateway_region                        = "uksouth"
  gateway_api_management_tier           = "Developer"
  gateway_private_link_enabled          = false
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

run "private_gateway_requires_complete_configuration_and_blocks_public_or_direct_model_access" {
  command = plan

  override_resource {
    target          = azuread_application.gateway[0]
    override_during = plan
    values = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }

  assert {
    condition     = azurerm_api_management.gateway.virtual_network_type == "Internal" && azurerm_api_management.gateway.identity[0].type == "SystemAssigned" && can(regex("(?s)virtual_network_configuration \\{\\s*subnet_id\\s*=\\s*azurerm_subnet\\.gateway\\.id", file("main.tf")))
    error_message = "The gateway must be injected into its own subnet in Internal mode (private address only) and use its managed identity."
  }
  assert {
    condition = (
      local.foundry_template.resources[0].properties.publicNetworkAccess == "Disabled" &&
      local.foundry_template.resources[0].properties.disableLocalAuth &&
      output.model_endpoint == var.gateway_endpoint &&
      strcontains(local.foundry_gateway_policy, "validate-jwt") &&
      strcontains(local.foundry_gateway_policy, "<value>${var.gateway_approved_application_identity}</value>") &&
      strcontains(local.foundry_gateway_policy, "<audience>api://00000000-0000-0000-0000-0000000000c1</audience>") &&
      !can(regex("(?i)subscription-key", local.foundry_gateway_policy)) &&
      !strcontains(file("main.tf"), "chat/completions") &&
      !strcontains(file("main.tf"), "azurerm_cognitive_account\" \"content_safety")
    )
    error_message = "Only the Foundry project route may reach the model, through the approved caller identity, without subscription keys or a direct chat-completions or Content Safety route."
  }
}

run "gateway_policy_requires_the_seven_correlation_headers" {
  command = plan

  override_resource {
    target          = azuread_application.gateway[0]
    override_during = plan
    values = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }

  assert {
    condition = alltrue([
      for name in [
        "x-gateway-arm",
        "x-gateway-run",
        "x-gateway-package",
        "x-gateway-case",
        "x-gateway-model-configuration",
        "x-gateway-suite-version",
        "x-gateway-call-identity"
      ] : strcontains(local.foundry_gateway_policy, name)
    ]) && strcontains(local.foundry_gateway_policy, "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$") && strcontains(local.foundry_gateway_policy, "<set-status code=\"400\" reason=\"Bad Request\" />") && strcontains(local.foundry_gateway_policy, "gateway correlation rejected") && can(regex("(?s)validate-jwt.*x-gateway-arm.*rewrite-uri", local.foundry_gateway_policy))
    error_message = "The gateway policy must validate all seven correlation headers after JWT validation and before URI rewriting, returning HTTP 400 with gateway correlation rejected."
  }

  assert {
    condition = !alltrue([
      for name in ["x-gateway-arm", "x-gateway-run", "x-gateway-package", "x-gateway-case", "x-gateway-model-configuration", "x-gateway-suite-version", "x-gateway-call-identity"] : strcontains(replace(local.foundry_gateway_policy, "x-gateway-case", ""), name)
    ])
    error_message = "Removing x-gateway-case by string replacement must make the seven-header assertion fail."
  }
}

run "M-13_ingress_and_egress_allowlists" {
  command = plan

  assert {
    condition     = toset([for r in values(azurerm_network_security_rule.ingress_allow) : r.source_address_prefix]) == toset(["203.0.113.0/24"]) && length(azurerm_network_security_rule.ingress_allow) == 1 && azurerm_network_security_rule.ingress_deny_all.access == "Deny"
    error_message = "The complete inbound allow-rule set must equal the approved presenter/reviewer CIDRs, and inbound must end in deny-all."
  }
  assert {
    condition     = alltrue([for r in values(azurerm_network_security_rule.ingress_allow) : r.access == "Allow" && r.direction == "Inbound" && r.destination_port_range == "443" && r.destination_address_prefix == "10.60.1.0/24"])
    error_message = "Every inbound allow rule must be Allow on TCP 443 into the app subnet only."
  }
  assert {
    condition     = toset([for r in values(azurerm_network_security_rule.egress_allow) : r.destination_address_prefix]) == toset(["198.51.100.0/24"]) && length(azurerm_network_security_rule.egress_allow) == 1 && azurerm_network_security_rule.egress_deny_all.access == "Deny"
    error_message = "Only the approved egress destination may be allowed and outbound must end in deny-all."
  }
  # Azure's default AllowInternetOutBound sits at priority 65000; the deny-all must be
  # outbound, match every destination, and rank above that default (lower number wins).
  assert {
    condition     = azurerm_network_security_rule.egress_deny_all.direction == "Outbound" && azurerm_network_security_rule.egress_deny_all.destination_address_prefix == "*" && azurerm_network_security_rule.egress_deny_all.priority == 4096 && azurerm_network_security_rule.egress_deny_all.priority < 65000
    error_message = "Outbound deny-all must match all destinations at priority 4096, ahead of Azure's default outbound allow (65000)."
  }
  assert {
    condition     = alltrue([for r in values(azurerm_network_security_rule.egress_allow) : r.priority < azurerm_network_security_rule.egress_deny_all.priority])
    error_message = "Every explicit egress allow rule must have higher precedence than the deny-all."
  }
  # M-13/M-18: app-to-private-endpoint traffic needs this outbound allow, ahead of the deny-all.
  assert {
    condition     = azurerm_network_security_rule.egress_private_endpoints.direction == "Outbound" && azurerm_network_security_rule.egress_private_endpoints.access == "Allow" && azurerm_network_security_rule.egress_private_endpoints.protocol == "Tcp" && azurerm_network_security_rule.egress_private_endpoints.destination_port_range == "443" && azurerm_network_security_rule.egress_private_endpoints.source_address_prefix == "10.60.1.0/24" && azurerm_network_security_rule.egress_private_endpoints.destination_address_prefix == "10.60.2.0/24" && azurerm_network_security_rule.egress_private_endpoints.priority < azurerm_network_security_rule.egress_deny_all.priority
    error_message = "App subnet must have an outbound Allow on TCP 443 to the private endpoint subnet, with higher precedence than the outbound deny-all."
  }
}

run "M-13_ingress_allows_exactly_configured_cidrs" {
  command = plan

  variables {
    presenter_reviewer_cidrs = ["203.0.113.0/24", "192.0.2.0/24"]
  }

  assert {
    condition     = toset([for r in values(azurerm_network_security_rule.ingress_allow) : r.source_address_prefix]) == toset(["203.0.113.0/24", "192.0.2.0/24"]) && length(azurerm_network_security_rule.ingress_allow) == 2
    error_message = "Inbound allow rules must be exactly the configured presenter/reviewer CIDRs; any other source must be denied."
  }
}

run "M-13_app_subnet_uses_the_nsg" {
  command = plan

  assert {
    condition     = azurerm_subnet_network_security_group_association.app != null && can(regex("(?s)resource \"azurerm_subnet_network_security_group_association\" \"app\" \\{\\s*subnet_id\\s*=\\s*azurerm_subnet\\.app\\.id\\s*network_security_group_id\\s*=\\s*azurerm_network_security_group\\.app\\.id\\s*\\}", file("main.tf")))
    error_message = "The app subnet must be associated with the app NSG (subnet_id = azurerm_subnet.app.id, network_security_group_id = azurerm_network_security_group.app.id)."
  }
}

run "M-13_empty_allowlists_deny_everything" {
  command = plan

  variables {
    presenter_reviewer_cidrs    = []
    egress_allowed_destinations = []
  }

  assert {
    condition     = length(azurerm_network_security_rule.ingress_allow) == 0 && length(azurerm_network_security_rule.egress_allow) == 0
    error_message = "Empty allowlists must create no inbound or outbound allow rules."
  }
  assert {
    condition     = azurerm_network_security_rule.ingress_deny_all.access == "Deny" && azurerm_network_security_rule.ingress_deny_all.direction == "Inbound" && azurerm_network_security_rule.ingress_deny_all.priority == 4096
    error_message = "Empty presenter/reviewer allowlist must still leave the inbound deny-all rule in place."
  }
  assert {
    condition     = azurerm_network_security_rule.egress_deny_all.access == "Deny" && azurerm_network_security_rule.egress_deny_all.direction == "Outbound" && azurerm_network_security_rule.egress_deny_all.priority == 4096
    error_message = "Empty egress allowlist must still leave the outbound deny-all rule in place."
  }
}

run "M-13_data_endpoints_are_private" {
  command = plan

  assert {
    condition     = azurerm_mssql_server.sql.public_network_access_enabled == false && azurerm_storage_account.blob.public_network_access_enabled == false && local.foundry_template.resources[0].properties.publicNetworkAccess == "Disabled" && local.foundry_template.resources[0].properties.disableLocalAuth
    error_message = "SQL, Blob and model public access must be disabled, and model key auth off."
  }
  assert {
    condition     = alltrue([for k in ["sql", "blob"] : contains(keys(azurerm_private_endpoint.demo), k)]) && !contains(keys(local.private_endpoints), "model")
    error_message = "SQL and Blob need private endpoints; model access must use the separately governed Foundry endpoint."
  }
  assert {
    condition     = azurerm_private_endpoint.demo["sql"].private_service_connection[0].subresource_names[0] == "sqlServer"
    error_message = "SQL private endpoint must connect through the sqlServer subresource."
  }
  assert {
    condition     = azurerm_private_endpoint.demo["blob"].private_service_connection[0].subresource_names[0] == "blob"
    error_message = "Blob private endpoint must connect through the blob subresource."
  }
  assert {
    condition     = !contains(keys(azurerm_private_endpoint.demo), "model")
    error_message = "The standalone Azure OpenAI private endpoint must not exist."
  }
  assert {
    condition     = azurerm_subnet.private_endpoints.address_prefixes[0] == "10.60.2.0/24" && length(azurerm_private_endpoint.demo) == 4
    error_message = "Private endpoints must be created for SQL, Blob, Key Vault and ACR in the configured private endpoint subnet."
  }
  assert {
    condition     = azurerm_private_dns_zone.demo["model"].name == "privatelink.openai.azure.com" && azurerm_private_dns_zone_virtual_network_link.demo["model"].private_dns_zone_name == "privatelink.openai.azure.com" && azurerm_private_dns_zone_virtual_network_link.demo["model"].name == "link-model"
    error_message = "The model private DNS zone must be privatelink.openai.azure.com with a VNet link named link-model."
  }
  assert {
    condition     = azurerm_private_dns_zone.demo["model"].name == "privatelink.openai.azure.com" && strcontains(file("foundry.tf"), "azurerm_private_dns_zone.demo[\"model\"].id")
    error_message = "Foundry's account endpoint must register in the existing model DNS namespace."
  }
  assert {
    condition     = !contains(keys(local.private_endpoints), "model") && strcontains(file("foundry.tf"), "subresource_names              = [\"account\"]")
    error_message = "Only Foundry must own the AI account private endpoint."
  }
  assert {
    condition     = local.private_dns_zones.model == "privatelink.openai.azure.com" && can(regex("(?s)resource \"azurerm_private_dns_zone_virtual_network_link\" \"demo\" \\{.*virtual_network_id\\s*=\\s*azurerm_virtual_network\\.demo\\.id", file("main.tf")))
    error_message = "The model privatelink zone must be linked to the demo VNet."
  }
  assert {
    condition     = local.private_dns_zones.model == "privatelink.openai.azure.com" && length(azurerm_subnet.private_endpoints.address_prefixes) == 1
    error_message = "Foundry's OpenAI-compatible model namespace must remain private in the configured endpoint subnet."
  }
  assert {
    condition     = length(local.private_endpoints) == 4 && can(regex("(?s)sql\\s*=\\s*\\{\\s*resource_id\\s*=\\s*azurerm_mssql_server\\.sql\\.id", file("main.tf"))) && can(regex("(?s)blob\\s*=\\s*\\{\\s*resource_id\\s*=\\s*azurerm_storage_account\\.blob\\.id", file("main.tf")))
    error_message = "SQL and Blob private endpoints must target their own resources, with no standalone model endpoint."
  }
  assert {
    condition     = length(azurerm_subnet.private_endpoints.address_prefixes) == 1 && can(regex("(?s)resource \"azurerm_private_endpoint\" \"demo\" \\{.*?subnet_id\\s*=\\s*azurerm_subnet\\.private_endpoints\\.id.*?private_connection_resource_id\\s*=\\s*each\\.value\\.resource_id", file("main.tf")))
    error_message = "Each private endpoint must attach to the private endpoint subnet and connect to its mapped resource."
  }
}

run "egress_and_config_no_environment_defaults" {
  command = plan

  assert {
    condition     = var.subscription_id != "" && alltrue([for n in ["subscription_id", "tenant_id", "presenter_reviewer_cidrs", "budget_amount", "budget_start_date", "budget_contact_emails", "terraform_state_backend", "location"] : !anytrue([for p in split("variable \"", file("variables.tf")) : startswith(p, "${n}\"") && can(regex("(?m)^\\s*default\\s*=", p))])])
    error_message = "Subscription, tenant, location, presenter/reviewer CIDR, budget, and state-backend inputs must not have Terraform defaults. The vnet, subnet, egress and resource-group inputs default or derive from name_prefix (see names.tftest.hcl)."
  }
}

run "backend_identity_and_locking_declared" {
  # Story criterion: Entra-auth azurerm backend with locking; no shared keys or SAS.
  command = plan

  assert {
    condition     = var.terraform_state_backend.use_azuread_auth && can(regex("(?s)backend \"azurerm\" \\{\\s*use_azuread_auth\\s*=\\s*true", file("main.tf")))
    error_message = "The azurerm backend block must declare use_azuread_auth = true (Entra identity)."
  }
  # The azurerm backend always takes a blob lease for state locking; the block must not opt out of it.
  assert {
    condition     = var.terraform_state_backend.locking_enabled && !can(regex("(?i)use_lease\\s*=\\s*false", file("main.tf")))
    error_message = "The azurerm backend must keep state locking (blob lease) enabled."
  }
}

run "backend_declares_no_shared_credentials" {
  command = plan

  assert {
    condition     = var.terraform_state_backend.use_azuread_auth == true && can(regex("(?s)backend \"azurerm\" \\{\\s*use_azuread_auth\\s*=\\s*true\\s*\\}", file("main.tf")))
    error_message = "The azurerm backend block must not declare shared keys, SAS tokens, client secrets, or disable Entra auth."
  }
}

run "M-14_M-18_encryption_transport_and_no_key_outputs" {
  command = plan

  assert {
    condition     = azurerm_storage_account.blob.infrastructure_encryption_enabled == true && azurerm_storage_account.blob.shared_access_key_enabled == false && azurerm_key_vault.kv.purge_protection_enabled == true
    error_message = "Blob needs infrastructure encryption and no shared keys; Key Vault needs purge protection."
  }
  assert {
    condition     = azurerm_key_vault.kv.network_acls[0].default_action == "Deny" && azurerm_key_vault.kv.public_network_access_enabled == false
    error_message = "Key Vault network ACL default action must be Deny with public access disabled."
  }
  assert {
    condition     = azurerm_mssql_server_transparent_data_encryption.sql != null && can(regex("(?s)resource \"azurerm_mssql_server_transparent_data_encryption\" \"sql\" \\{\\s*server_id\\s*=\\s*azurerm_mssql_server\\.sql\\.id", file("main.tf")))
    error_message = "SQL transparent data encryption must be enabled on the SQL server (the TDE resource must exist and target the SQL server)."
  }
  assert {
    condition     = azurerm_mssql_server.sql.minimum_tls_version == "1.2" && azurerm_mssql_server.sql.azuread_administrator[0].azuread_authentication_only == true
    error_message = "SQL must require TLS 1.2 and Entra-only auth."
  }
  assert {
    condition     = output.model_endpoint == "https://apim-demo-test.private.invalid/"
    error_message = "Model endpoint must be the approved subdomain host."
  }
  assert {
    condition     = local.foundry_template.resources[0].properties.disableLocalAuth
    error_message = "Key-based auth must be disabled on the Foundry account."
  }
  assert {
    condition     = var.subscription_id != "" && !can(regex("(?is)output \"[^\"]*\" \\{[^}]*(AccountKey|ConnectionString|primary_access_key|primary_key|secondary_key|client_secret)", file("main.tf")))
    error_message = "No declared output may emit access keys, connection strings or secrets."
  }
}

run "rejects_anonymous_backend" {
  command = plan

  variables {
    terraform_state_backend = {
      storage_account_name = "stdemotfstate"
      container_name       = "tfstate"
      key                  = "demo.tfstate"
      use_azuread_auth     = false
      locking_enabled      = true
    }
  }

  expect_failures = [var.terraform_state_backend]
}

run "rejects_backend_without_locking" {
  command = plan

  variables {
    terraform_state_backend = {
      storage_account_name = "stdemotfstate"
      container_name       = "tfstate"
      key                  = "demo.tfstate"
      use_azuread_auth     = true
      locking_enabled      = false
    }
  }

  expect_failures = [var.terraform_state_backend]
}

run "rejects_backend_without_state_name" {
  command = plan

  variables {
    terraform_state_backend = {
      storage_account_name = ""
      container_name       = "tfstate"
      key                  = "demo.tfstate"
      use_azuread_auth     = true
      locking_enabled      = true
    }
  }

  expect_failures = [var.terraform_state_backend]
}

run "terraform_identity_scoped_to_demo_rg" {
  command = plan

  assert {
    condition     = azurerm_role_assignment.terraform_contributor.scope == "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg-demo-test" && azurerm_role_assignment.terraform_contributor.role_definition_name == "Contributor"
    error_message = "Terraform identity must hold Contributor scoped to the demo resource group only."
  }
  assert {
    condition     = azurerm_role_assignment.terraform_contributor.principal_id == "33333333-3333-3333-3333-333333333333"
    error_message = "Terraform role assignment must target the configured Terraform principal."
  }
}


run "rejects_empty_gateway_endpoint" {
  command = plan
  variables { gateway_endpoint = " " }
  expect_failures = [var.gateway_endpoint]
}

run "rejects_empty_gateway_region" {
  command = plan
  variables { gateway_region = " " }
  expect_failures = [var.gateway_region]
}

run "rejects_empty_gateway_api_management_tier" {
  command = plan
  variables { gateway_api_management_tier = " " }
  expect_failures = [var.gateway_api_management_tier]
}

run "gateway_audience_defaults_to_application_client_id_and_accepts_custom_uri" {
  command = plan

  override_resource {
    target          = azuread_application.gateway[0]
    override_during = plan
    values = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }

  assert {
    condition     = local.gateway_audience == "api://00000000-0000-0000-0000-0000000000c1"
    error_message = "A null audience must resolve to api:// followed by the gateway application's client ID."
  }

  assert {
    condition     = strcontains(local.foundry_gateway_policy, "<audience>api://00000000-0000-0000-0000-0000000000c1</audience>") && length([for env in azurerm_container_app.app[0].template[0].container[0].env : env if env.name == "ModelGateway__Audience" && env.value == local.gateway_audience]) == 1
    error_message = "The default audience must be identical in the JWT policy and Container App setting."
  }
}

run "gateway_audience_accepts_custom_uri" {
  command = plan
  variables { gateway_audience = "api://custom-gateway" }

  override_resource {
    target          = azuread_application.gateway[0]
    override_during = plan
    values = {
      id        = "/applications/00000000-0000-0000-0000-0000000000a1"
      client_id = "00000000-0000-0000-0000-0000000000c1"
    }
  }

  assert {
    condition     = local.gateway_audience == "api://custom-gateway" && strcontains(local.foundry_gateway_policy, "<audience>api://custom-gateway</audience>") && length([for env in azurerm_container_app.app[0].template[0].container[0].env : env if env.name == "ModelGateway__Audience" && env.value == "api://custom-gateway"]) == 1
    error_message = "A custom audience must be used identically by the JWT policy and Container App setting."
  }
}

run "rejects_invalid_gateway_audience" {
  command = plan
  variables { gateway_audience = "bad value" }
  expect_failures = [var.gateway_audience]
}
