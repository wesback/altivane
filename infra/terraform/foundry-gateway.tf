variable "foundry_runtime_profile" {
  description = "Exact published five-role versions and configuration digests. Null leaves the new runtime gateway deny-only until publication."
  type = map(object({
    name             = string
    version          = string
    configuration_id = string
  }))
  default = null

  validation {
    condition = var.foundry_runtime_profile == null ? true : (
      toset(keys(var.foundry_runtime_profile)) == toset([
        "records-digitisation", "utilisation-reserves", "transition-planning",
        "credit-sanctions-monitoring", "contract-compliance"
      ]) &&
      alltrue([for agent in values(var.foundry_runtime_profile) :
        can(regex("^[A-Za-z][A-Za-z0-9_-]{0,62}$", agent.name)) &&
        can(regex("^[1-9][0-9]{0,9}$", agent.version)) &&
      can(regex("^[a-f0-9]{64}$", agent.configuration_id))]) &&
      length(toset([for agent in values(var.foundry_runtime_profile) : agent.name])) == 5 &&
      length(toset([for agent in values(var.foundry_runtime_profile) : agent.configuration_id])) == 5
    )
    error_message = "Runtime profile requires the five distinct specialist roles, exact names, numeric versions and lowercase SHA-256 configuration identities."
  }
}

locals {
  foundry_gateway_operations = {
    response_create = { method = "POST", path = "/projects/{project}/openai/v1/responses" }
    response_read   = { method = "GET", path = "/projects/{project}/openai/v1/responses/{response}" }
    response_delete = { method = "DELETE", path = "/projects/{project}/openai/v1/responses/{response}" }
  }
  foundry_gateway_routes = merge(local.foundry_gateway_operations, {
    for method in ["GET", "POST", "DELETE", "PUT", "PATCH", "HEAD", "OPTIONS", "TRACE"] :
    "deny_${lower(method)}" => { method = method, path = "/*" }
  })
  foundry_gateway_policy = templatefile("${path.module}/foundry-gateway.xml.tftpl", {
    tenant_id         = var.tenant_id
    audience          = local.gateway_audience
    client_id         = local.gateway_app_client_id
    app_id            = local.gateway_approved_application_identity
    project_name      = local.foundry_project_name
    account_name      = local.foundry_account_name
    operation_ids     = join(", ", [for name in sort(keys(local.foundry_gateway_operations)) : "\"${name}\""])
    configuration_ids = var.foundry_runtime_profile == null ? "" : join(", ", [for agent in values(var.foundry_runtime_profile) : "\"${agent.configuration_id}\""])
    agents = var.foundry_runtime_profile == null ? [] : [
      for agent in values(var.foundry_runtime_profile) :
      "(name == \"${agent.name}\" && version == \"${agent.version}\" && configuration == \"${agent.configuration_id}\")"
    ]
    runtime_ready              = var.foundry_runtime_profile == null ? "false" : "true"
    require_private_link       = var.gateway_private_link_enabled
    tokens_per_minute          = var.gateway_foundry_tokens_per_minute
    token_metric_namespace     = local.foundry_gateway_token_metric_namespace
    retry_count                = var.gateway_foundry_retry_count
    retry_max_interval_seconds = local.foundry_gateway_retry_max_interval_seconds
    retry_min_attempt_seconds  = 5
    retry_budget_seconds       = 25
    requested_wait             = local.foundry_gateway_requested_wait
  })
  foundry_gateway_token_metric_namespace     = "airline-foundry-gateway"
  foundry_gateway_retry_max_interval_seconds = 4
  # C# shared by the retry condition and interval: the wait Foundry asked for in whole seconds, read from
  # retry-after-ms or Retry-After (delta-seconds or HTTP date). 0 means no header; -1 means an unreadable header.
  foundry_gateway_requested_wait = join(" ", [
    "var requested = 0.0; var requestedMs = 0.0; var requestedSeconds = 0; var requestedAt = DateTimeOffset.MinValue;",
    "var retryAfterMs = context.Response.Headers.GetValueOrDefault(\"retry-after-ms\", \"\");",
    "var retryAfter = context.Response.Headers.GetValueOrDefault(\"Retry-After\", \"\");",
    "if (retryAfterMs.Length != 0 && double.TryParse(retryAfterMs, out requestedMs) && requestedMs >= 0) { requested = Math.Ceiling(requestedMs / 1000); }",
    "else if (retryAfter.Length == 0) { requested = 0; }",
    "else if (int.TryParse(retryAfter, out requestedSeconds)) { requested = requestedSeconds < 0 ? -1 : requestedSeconds; }",
    "else if (DateTimeOffset.TryParse(retryAfter, out requestedAt)) { requested = Math.Max(0, Math.Ceiling((requestedAt.UtcDateTime - DateTime.UtcNow).TotalSeconds)); }",
    "else { requested = -1; }",
  ])
  # Request telemetry only: no headers, no bodies, no client IP. Token metrics need `metrics`, which
  # azurerm 4.x cannot set on an API diagnostic, so the diagnostic is deployed as ARM.
  foundry_gateway_diagnostic = {
    alwaysLog               = "allErrors"
    httpCorrelationProtocol = "None"
    logClientIp             = false
    metrics                 = true
    operationNameFormat     = "Name"
    verbosity               = "error"
    sampling                = { samplingType = "fixed", percentage = 100 }
    frontend = {
      request  = { headers = [], body = { bytes = 0 } }
      response = { headers = [], body = { bytes = 0 } }
    }
    backend = {
      request  = { headers = [], body = { bytes = 0 } }
      response = { headers = [], body = { bytes = 0 } }
    }
  }
}

resource "azurerm_api_management_api" "foundry" {
  count                 = local.foundry_state_count
  name                  = "foundry-project-runtime"
  resource_group_name   = azurerm_resource_group.demo.name
  api_management_name   = azurerm_api_management.gateway.name
  revision              = "1"
  display_name          = "Private Foundry project runtime"
  path                  = "foundry"
  protocols             = ["https"]
  subscription_required = false
  service_url           = "https://${local.foundry_account_name}.services.ai.azure.com/api"
}

resource "azurerm_api_management_api_operation" "foundry" {
  for_each            = var.foundry_enabled ? local.foundry_gateway_routes : {}
  operation_id        = each.key
  api_name            = azurerm_api_management_api.foundry[0].name
  api_management_name = azurerm_api_management.gateway.name
  resource_group_name = azurerm_resource_group.demo.name
  display_name        = each.key
  method              = each.value.method
  url_template        = each.value.path

  dynamic "template_parameter" {
    for_each = regexall("\\{([^}]+)\\}", each.value.path)
    content {
      name     = template_parameter.value[0]
      required = true
      type     = "string"
    }
  }

  depends_on = [azurerm_api_management_api_policy.foundry]
}

resource "azurerm_api_management_api_policy" "foundry" {
  count               = local.foundry_state_count
  api_name            = azurerm_api_management_api.foundry[0].name
  api_management_name = azurerm_api_management.gateway.name
  resource_group_name = azurerm_resource_group.demo.name
  xml_content         = local.foundry_gateway_policy
  depends_on          = [azurerm_resource_group_template_deployment.foundry_gateway_diagnostic]
}

# Token metrics from llm-emit-token-metric reach Application Insights through the gateway's managed identity
# and the private link scope; Application Insights accepts no local-key or internet ingestion.
resource "azurerm_role_assignment" "gateway_telemetry" {
  count                = local.foundry_state_count
  scope                = azurerm_application_insights.app.id
  role_definition_name = "Monitoring Metrics Publisher"
  principal_id         = azurerm_api_management.gateway.identity[0].principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_api_management_logger" "foundry_gateway" {
  count               = local.foundry_state_count
  name                = "appi-foundry-gateway"
  api_management_name = azurerm_api_management.gateway.name
  resource_group_name = azurerm_resource_group.demo.name
  resource_id         = azurerm_application_insights.app.id
  description         = "Foundry gateway request telemetry and token metrics through the gateway managed identity."

  application_insights {
    connection_string  = azurerm_application_insights.app.connection_string
    identity_client_id = "SystemAssigned"
  }

  depends_on = [azurerm_role_assignment.gateway_telemetry, azurerm_private_endpoint.monitor]
}

resource "azurerm_resource_group_template_deployment" "foundry_gateway_diagnostic" {
  count               = local.foundry_state_count
  name                = "foundry-gateway-diagnostic"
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
    apiName     = { value = azurerm_api_management_api.foundry[0].name }
    loggerId    = { value = azurerm_api_management_logger.foundry_gateway[0].id }
  })
}

resource "azurerm_role_assignment" "foundry_gateway" {
  count              = local.foundry_state_count
  scope              = local.foundry_project_id
  role_definition_id = "/subscriptions/${var.subscription_id}/providers/Microsoft.Authorization/roleDefinitions/eed3b665-ab3a-47b6-8f48-c9382fb1dad6"
  principal_id       = azurerm_api_management.gateway.identity[0].principal_id
  principal_type     = "ServicePrincipal"
  depends_on         = [azurerm_resource_group_template_deployment.foundry]
}

resource "azurerm_role_definition" "foundry_gateway_runtime" {
  count       = local.foundry_state_count
  name        = "${local.name_prefix}-${local.name_suffix}-foundry-gateway-runtime"
  scope       = azurerm_resource_group.demo.id
  description = "Project Responses runtime for APIM; authoring routes remain denied by gateway policy."

  permissions {
    # Responses use these coarse agent actions, not endpoint interaction.
    data_actions = [
      "Microsoft.CognitiveServices/accounts/AIServices/agents/read",
      "Microsoft.CognitiveServices/accounts/AIServices/agents/write",
      "Microsoft.CognitiveServices/accounts/AIServices/agents/delete"
    ]
  }
  assignable_scopes = [azurerm_resource_group.demo.id]
}

resource "azurerm_role_assignment" "foundry_gateway_runtime" {
  count              = local.foundry_state_count
  scope              = local.foundry_project_id
  role_definition_id = azurerm_role_definition.foundry_gateway_runtime[0].role_definition_resource_id
  principal_id       = azurerm_api_management.gateway.identity[0].principal_id
  principal_type     = "ServicePrincipal"
  depends_on         = [azurerm_resource_group_template_deployment.foundry]
}

output "foundry_gateway_endpoint" {
  description = "Private APIM project endpoint; empty until the candidate is enabled."
  value       = var.foundry_enabled ? "${trimsuffix(local.model_endpoint, "/")}/foundry/projects/${local.foundry_project_name}" : ""
}

output "foundry_agent_setup" {
  description = "Nonsecret project and pinned runtime deployment inputs for the private publisher stage."
  value = var.foundry_enabled ? {
    project_name                     = local.foundry_project_name
    project_endpoint                 = "https://${local.foundry_account_name}.services.ai.azure.com/api/projects/${local.foundry_project_name}"
    account_resource_id              = local.foundry_account_id
    project_resource_id              = local.foundry_project_id
    project_principal_id             = local.foundry_principal_id
    app_insights_resource_id         = azurerm_application_insights.app.id
    assurance_container_uri          = "${trimsuffix(azurerm_storage_account.blob.primary_blob_endpoint, "/")}/assurance"
    foundry_connected_models_enabled = local.foundry_model_gateway_enabled
    store_resource_ids               = local.foundry_stores
    private_endpoint_id              = azurerm_private_endpoint.foundry[0].id
    agent_subnet_resource_id         = azurerm_subnet.foundry_agent[0].id
    publisher_identity_resource_id   = azurerm_user_assigned_identity.foundry_operator["publisher"].id
    evaluator_identity_resource_id   = azurerm_user_assigned_identity.foundry_operator["evaluator"].id
    runtime_identity_resource_id     = azurerm_user_assigned_identity.app.id
    gateway_endpoint                 = local.model_endpoint
    gateway_audience                 = local.gateway_audience
    runtime_application_identity     = local.gateway_approved_application_identity
    runtime_deployment               = local.foundry_byom_enabled ? "${local.foundry_model_connections.runtime.connection}/runtime" : "runtime"
    judge_deployment                 = local.foundry_byom_enabled ? "${local.foundry_model_connections.judge.connection}/judge" : "judge"
    runtime_model_name               = var.foundry_model_profile["runtime"].name
    runtime_model_version            = var.foundry_model_profile["runtime"].version
    filter_policy                    = azurerm_cognitive_account_rai_policy.foundry[0].name
  } : null
}
