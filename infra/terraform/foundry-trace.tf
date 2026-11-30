variable "foundry_trace_capture_enabled" {
  description = "Opt in to Foundry Application Insights trace capture for synthetic demo environments. Connects the Foundry project to the private Application Insights component using Entra authentication."
  type        = bool
  default     = false
  nullable    = false
}

locals {
  foundry_trace_connection_disabled = !var.foundry_trace_capture_enabled
  foundry_trace_capture_count       = local.foundry_state_count > 0 && var.foundry_trace_capture_enabled ? 1 : 0
}

resource "azurerm_role_assignment" "foundry_trace_telemetry" {
  count                = local.foundry_trace_capture_count
  scope                = azurerm_application_insights.app.id
  role_definition_name = "Monitoring Metrics Publisher"
  principal_id         = local.foundry_principal_id
  principal_type       = "ServicePrincipal"

  lifecycle {
    precondition {
      condition     = local.foundry_identity_valid
      error_message = "Foundry trace telemetry grant requires the exact service-generated principal GUID and 32-hex project internal ID."
    }
  }
}

resource "azurerm_resource_group_template_deployment" "foundry_app_insights" {
  count               = local.foundry_trace_capture_count
  name                = "foundry-app-insights-connection"
  resource_group_name = azurerm_resource_group.demo.name
  deployment_mode     = "Incremental"
  debug_level         = "none"
  template_content = jsonencode({
    "$schema"      = "https://schema.management.azure.com/schemas/2019-04-01/deploymentTemplate.json#"
    contentVersion = "1.0.0.0"
    parameters = {
      connectionString = { type = "securestring" }
    }
    resources = [{
      type       = "Microsoft.CognitiveServices/accounts/projects/connections"
      apiVersion = "2025-04-01-preview"
      name       = "${local.foundry_account_name}/${local.foundry_project_name}/appi-airline-telemetry"
      properties = {
        category      = "AppInsights"
        target        = azurerm_application_insights.app.id
        authType      = "ProjectManagedIdentity"
        isSharedToAll = true
        metadata = {
          ApiType                             = "Azure"
          ResourceId                          = azurerm_application_insights.app.id
          ApplicationInsightsConnectionString = "[parameters('connectionString')]"
        }
      }
    }]
  })
  parameters_content = jsonencode({
    connectionString = { value = azurerm_application_insights.app.connection_string }
  })

  depends_on = [
    azurerm_role_assignment.foundry_trace_telemetry,
    azurerm_resource_group_template_deployment.foundry,
    azurerm_private_endpoint.monitor,
  ]
}
