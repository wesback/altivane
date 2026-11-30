variable "foundry_connected_models_enabled" {
  description = "Create the identity-restricted APIM model route and Foundry project connections"
  type        = bool
  default     = false

  validation {
    condition = !var.foundry_connected_models_enabled || (
      var.foundry_enabled && (var.gateway_private_link_enabled || var.gateway_api_management_tier == "Developer")
    )
    error_message = "Connected models require Foundry and either the internal Developer candidate or the Standard v2 private-link gateway."
  }
}

variable "foundry_byom_connections_enabled" {
  description = "Create Foundry BYOM project connections (gateway-runtime/gateway-judge) routing Foundry internal inference back through APIM. Disable when APIM publicNetworkAccess is Disabled because Foundry ModelGateway egresses from a service IP outside the customer VNet."
  type        = bool
  default     = true
  nullable    = false
}

locals {
  foundry_model_gateway_enabled = var.foundry_connected_models_enabled && local.foundry_state_count > 0
  foundry_byom_enabled          = local.foundry_model_gateway_enabled && var.foundry_byom_connections_enabled
  foundry_model_connections = {
    runtime = { connection = "gateway-runtime" }
    judge   = { connection = "gateway-judge" }
  }
  foundry_model_gateway_operations = {
    runtime = { path = "/openai/v1/responses", model = "runtime" }
    judge   = { path = "/openai/v1/chat/completions", model = "judge" }
  }
  foundry_model_gateway_policy = templatefile("${path.module}/foundry-model-gateway.xml.tftpl", {
    tenant_id                = var.tenant_id
    audience                 = local.gateway_audience
    client_id                = local.gateway_app_client_id
    principal_id             = local.foundry_principal_id
    application_principal_id = local.gateway_approved_application_identity
    account_name             = local.foundry_account_name
    tokens_per_minute        = var.gateway_foundry_tokens_per_minute
  })
}

resource "azuread_app_role_assignment" "foundry_model_gateway" {
  count               = local.foundry_model_gateway_enabled && local.gateway_manage_entra_app ? 1 : 0
  app_role_id         = local.gateway_invoke_role_id
  principal_object_id = local.foundry_principal_id
  resource_object_id  = azuread_service_principal.gateway[0].object_id

  lifecycle {
    precondition {
      condition     = local.foundry_identity_valid && lower(local.foundry_principal_id) != lower(local.gateway_approved_application_identity)
      error_message = "Model gateway access requires the exact Foundry project identity, distinct from the application identity."
    }
  }
}

resource "azurerm_api_management_api" "foundry_models" {
  count                 = local.foundry_model_gateway_enabled ? 1 : 0
  name                  = "foundry-connected-models"
  resource_group_name   = azurerm_resource_group.demo.name
  api_management_name   = azurerm_api_management.gateway.name
  revision              = "1"
  display_name          = "Foundry connected models"
  path                  = "models"
  protocols             = ["https"]
  subscription_required = false
  service_url           = "https://${local.foundry_account_name}.services.ai.azure.com"
}

resource "azurerm_api_management_api_policy" "foundry_models" {
  count               = local.foundry_model_gateway_enabled ? 1 : 0
  api_name            = azurerm_api_management_api.foundry_models[0].name
  api_management_name = azurerm_api_management.gateway.name
  resource_group_name = azurerm_resource_group.demo.name
  xml_content         = local.foundry_model_gateway_policy
  depends_on          = [azurerm_resource_group_template_deployment.foundry_model_gateway_diagnostic]
}

resource "azurerm_resource_group_template_deployment" "foundry_model_gateway_diagnostic" {
  count               = local.foundry_model_gateway_enabled ? 1 : 0
  name                = "foundry-model-gateway-diagnostic"
  resource_group_name = azurerm_resource_group.demo.name
  deployment_mode     = "Incremental"
  debug_level         = "none"
  template_content = jsonencode({
    "$schema"      = "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"
    contentVersion = "1.0.0.0"
    parameters = {
      serviceName = { type = "string" }
      apiName     = { type = "string" }
      loggerId    = { type = "string" }
    }
    resources = [{
      type       = "Microsoft.ApiManagement/service/apis/diagnostics"
      apiVersion = "2024-05-01"
      name       = "[format('{0}/{1}/applicationinsights', parameters('serviceName'), parameters('apiName'))]"
      properties = merge(local.foundry_gateway_diagnostic, { loggerId = "[parameters('loggerId')]" })
    }]
  })
  parameters_content = jsonencode({
    serviceName = { value = azurerm_api_management.gateway.name }
    apiName     = { value = azurerm_api_management_api.foundry_models[0].name }
    loggerId    = { value = azurerm_api_management_logger.foundry_gateway[0].id }
  })

  depends_on = [
    azurerm_api_management_logger.foundry_gateway,
    azurerm_api_management_api.foundry_models,
  ]
}

resource "azurerm_api_management_api_operation" "foundry_models" {
  for_each            = local.foundry_model_gateway_enabled ? local.foundry_model_gateway_operations : {}
  operation_id        = each.key
  api_name            = azurerm_api_management_api.foundry_models[0].name
  api_management_name = azurerm_api_management.gateway.name
  resource_group_name = azurerm_resource_group.demo.name
  display_name        = each.key
  method              = "POST"
  url_template        = each.value.path

  depends_on = [azurerm_api_management_api_policy.foundry_models]
}

resource "azurerm_resource_group_template_deployment" "foundry_model_connections" {
  count               = local.foundry_byom_enabled ? 1 : 0
  name                = "foundry-model-gateway-connections"
  resource_group_name = azurerm_resource_group.demo.name
  deployment_mode     = "Incremental"
  debug_level         = "none"
  template_content = jsonencode({
    "$schema"      = "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"
    contentVersion = "1.0.0.0"
    resources = [for key, connection in local.foundry_model_connections : {
      type       = "Microsoft.CognitiveServices/accounts/projects/connections"
      apiVersion = "2025-04-01-preview"
      name       = "${local.foundry_account_name}/${local.foundry_project_name}/${connection.connection}"
      properties = {
        category      = "ApiManagement"
        target        = "${trimsuffix(azurerm_api_management.gateway.gateway_url, "/")}/models/openai/v1"
        authType      = "ProjectManagedIdentity"
        audience      = local.gateway_audience
        isSharedToAll = false
        metadata = merge({
          deploymentInPath = "false"
          customHeaders    = jsonencode({ "x-ms-foundry-models" = "byom" })
          models = "[${jsonencode([{
            name       = key
            properties = { model = { format = "OpenAI", name = var.foundry_model_profile[key].name, version = var.foundry_model_profile[key].version } }
          }])}"
        }, key == "runtime" ? { upstreamSurface = "responses" } : {})
      }
    }]
  })

  depends_on = [
    azuread_app_role_assignment.foundry_model_gateway,
    azurerm_api_management_api_operation.foundry_models,
    azurerm_cognitive_deployment.foundry,
    azurerm_private_endpoint.foundry,
    azurerm_role_assignment.gateway_cognitive_services
  ]
}
