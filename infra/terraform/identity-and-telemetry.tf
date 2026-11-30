# Workload identities, diagnostics and security alert routing (M-07, M-08, M-14, M-15).
# Business audit stays in the SQL audit tables; diagnostics carry no business content.

resource "azurerm_user_assigned_identity" "app" {
  name                = "id-airline-app"
  location            = azurerm_resource_group.demo.location
  resource_group_name = azurerm_resource_group.demo.name
}

resource "azurerm_user_assigned_identity" "migration" {
  name                = "id-airline-migration"
  location            = azurerm_resource_group.demo.location
  resource_group_name = azurerm_resource_group.demo.name
}

resource "azurerm_storage_container" "evidence" {
  name                  = "evidence"
  storage_account_id    = azurerm_storage_account.blob.id
  container_access_type = "private"
  depends_on = [
    azurerm_private_endpoint.demo,
    azurerm_private_dns_zone_virtual_network_link.executor,
    azurerm_virtual_network_peering.app_to_executor,
    azurerm_virtual_network_peering.executor_to_app,
  ]
}

resource "azurerm_storage_container" "assurance" {
  name                  = "assurance"
  storage_account_id    = azurerm_storage_account.blob.id
  container_access_type = "private"
  depends_on = [
    azurerm_private_endpoint.demo,
    azurerm_private_dns_zone_virtual_network_link.executor,
    azurerm_virtual_network_peering.app_to_executor,
    azurerm_virtual_network_peering.executor_to_app,
  ]
}

# App identity: gateway invocation, evidence container, and telemetry publishing.
# SQL data-plane grants (no DDL, no audit UPDATE/DELETE) are exported as output `app_sql_grant_statements`.
resource "azurerm_role_assignment" "app_evidence" {
  scope                = azurerm_storage_container.evidence.id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = azurerm_user_assigned_identity.app.principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_role_assignment" "app_assurance" {
  scope                = azurerm_storage_container.assurance.id
  role_definition_name = "Storage Blob Data Reader"
  principal_id         = azurerm_user_assigned_identity.app.principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_role_assignment" "executor_assurance" {
  count                = local.executor_assurance_writer_count
  scope                = azurerm_storage_container.assurance.id
  role_definition_name = "Storage Blob Data Contributor"
  principal_id         = var.deployment_executor.principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_role_assignment" "app_telemetry" {
  scope                = azurerm_application_insights.app.id
  role_definition_name = "Monitoring Metrics Publisher"
  principal_id         = azurerm_user_assigned_identity.app.principal_id
  principal_type       = "ServicePrincipal"
}

# Data-plane SQL contract for the app identity. ARM cannot grant SQL database permissions, so the exact
# T-SQL is exported as output `app_sql_grant_statements` for the migration identity to run.
# Audit tables are append-only: deny mutation, not CONTROL (which also denies SELECT/INSERT).
locals {
  app_sql_grants = {
    operational = ["SELECT", "INSERT", "UPDATE"]
    source_read = ["SELECT", "INSERT", "UPDATE"]
    audit       = ["SELECT", "INSERT"]
  }
  # Case tables the app may read and write. The SQL adapter story (#179) owns the schema and keeps this list in step.
  app_case_tables = ["cases", "case_documents", "case_decisions", "case_work_items", "case_pack_request_windows", "managed_workflow_runs"]
  app_append_only_tables = [
    "investigation_traces", "investigation_trace_steps", "case_assessments",
    "case_request_receipts", "case_journey_events", "case_pack_reset_receipts",
  ]
  # Shared ledger keeps source-read limits atomic across app instances.
  app_source_read_table = "dbo.source_read_windows"
  # The one audit table the app may append to and read. Never the whole audit schema.
  app_audit_table = "audit.case_events"
  app_sql_user    = azurerm_user_assigned_identity.app.name
  app_sql_grant_statements = concat(
    ["IF DATABASE_PRINCIPAL_ID('${local.app_sql_user}') IS NULL CREATE USER [${local.app_sql_user}] FROM EXTERNAL PROVIDER;"],
    flatten([for t in local.app_case_tables : [for p in local.app_sql_grants.operational : "GRANT ${p} ON OBJECT::dbo.${t} TO [${local.app_sql_user}];"]]),
    flatten([for t in local.app_append_only_tables : [for p in local.app_sql_grants.audit : "GRANT ${p} ON OBJECT::dbo.${t} TO [${local.app_sql_user}];"]]),
    [for p in local.app_sql_grants.source_read : "GRANT ${p} ON OBJECT::${local.app_source_read_table} TO [${local.app_sql_user}];"],
    ["REVOKE CONTROL ON OBJECT::${local.app_audit_table} FROM [${local.app_sql_user}];"],
    [for p in local.app_sql_grants.audit : "GRANT ${p} ON OBJECT::${local.app_audit_table} TO [${local.app_sql_user}];"],
    [for p in ["UPDATE", "DELETE", "ALTER"] : "DENY ${p} ON OBJECT::${local.app_audit_table} TO [${local.app_sql_user}];"],
    ["DENY ALTER ON SCHEMA::dbo TO [${local.app_sql_user}];"],
  )
}

# Terraform does not execute these statements. The migration step of the SQL adapter story (#179) runs them under
# the migration identity, so Terraform needs no SQL data-plane authority.
output "app_sql_grant_statements" {
  description = "T-SQL the migration identity runs to grant the app identity its exact SQL data-plane rights."
  value       = local.app_sql_grant_statements
}

# Migration identity runs the schema-change grants. It is the only identity granted schema ALTER.
locals {
  migration_sql_user = azurerm_user_assigned_identity.migration.name
  migration_sql_grant_statements = [
    "IF DATABASE_PRINCIPAL_ID('${local.migration_sql_user}') IS NULL CREATE USER [${local.migration_sql_user}] FROM EXTERNAL PROVIDER;",
    "GRANT ALTER ON SCHEMA::dbo TO [${local.migration_sql_user}];",
    "GRANT ALTER ON SCHEMA::audit TO [${local.migration_sql_user}];",
    "GRANT CREATE TABLE TO [${local.migration_sql_user}];",
    "GRANT SELECT, INSERT ON OBJECT::dbo.__EFMigrationsHistory TO [${local.migration_sql_user}];",
  ]
}

output "migration_sql_grant_statements" {
  description = "T-SQL the migration identity runs to hold schema-change rights; no other identity receives them."
  value       = local.migration_sql_grant_statements
}

# Migration identity: management-plane SQL scope only.
resource "azurerm_role_assignment" "migration_sql" {
  scope                = azurerm_mssql_server.sql.id
  role_definition_name = "SQL DB Contributor"
  principal_id         = azurerm_user_assigned_identity.migration.principal_id
  principal_type       = "ServicePrincipal"
}

resource "azurerm_log_analytics_workspace" "telemetry" {
  name                         = "log-airline-telemetry"
  location                     = azurerm_resource_group.demo.location
  resource_group_name          = azurerm_resource_group.demo.name
  sku                          = "PerGB2018"
  retention_in_days            = 30
  internet_ingestion_enabled   = false
  internet_query_enabled       = false
  local_authentication_enabled = false
}

resource "azurerm_application_insights" "app" {
  name                         = "appi-airline-telemetry"
  location                     = azurerm_resource_group.demo.location
  resource_group_name          = azurerm_resource_group.demo.name
  application_type             = "web"
  workspace_id                 = azurerm_log_analytics_workspace.telemetry.id
  retention_in_days            = 30
  internet_ingestion_enabled   = false
  internet_query_enabled       = false
  local_authentication_enabled = false
}

resource "azurerm_monitor_diagnostic_setting" "sql_database" {
  name                       = "diag-sql-airlinedemo"
  target_resource_id         = azurerm_mssql_database.airline.id
  log_analytics_workspace_id = azurerm_log_analytics_workspace.telemetry.id

  enabled_log {
    category_group = "allLogs"
  }

  enabled_metric {
    category = "AllMetrics"
  }
}

resource "azurerm_monitor_diagnostic_setting" "key_vault" {
  name                       = "diag-key-vault"
  target_resource_id         = azurerm_key_vault.kv.id
  log_analytics_workspace_id = azurerm_log_analytics_workspace.telemetry.id

  enabled_log {
    category_group = "audit"
  }

  enabled_metric {
    category = "AllMetrics"
  }
}

resource "azurerm_monitor_diagnostic_setting" "blob_service" {
  name                       = "diag-storage-blob"
  target_resource_id         = "${azurerm_storage_account.blob.id}/blobServices/default"
  log_analytics_workspace_id = azurerm_log_analytics_workspace.telemetry.id

  enabled_log {
    category_group = "allLogs"
  }

  enabled_metric {
    category = "AllMetrics"
  }
}

resource "azurerm_monitor_diagnostic_setting" "container_registry" {
  name                       = "diag-container-registry"
  target_resource_id         = azurerm_container_registry.acr.id
  log_analytics_workspace_id = azurerm_log_analytics_workspace.telemetry.id

  enabled_log {
    category_group = "allLogs"
  }

  enabled_metric {
    category = "AllMetrics"
  }
}

resource "azurerm_monitor_diagnostic_setting" "api_management" {
  name                       = "diag-api-management"
  target_resource_id         = azurerm_api_management.gateway.id
  log_analytics_workspace_id = azurerm_log_analytics_workspace.telemetry.id

  enabled_log {
    category_group = "allLogs"
  }

  enabled_metric {
    category = "AllMetrics"
  }
}

# Internet ingestion and query are disabled above, so telemetry reaches the workspace through an
# Azure Monitor Private Link Scope that only accepts traffic from its private endpoint.
locals {
  monitor_private_dns_zones = {
    monitor  = "privatelink.monitor.azure.com"
    oms      = "privatelink.oms.opinsights.azure.com"
    ods      = "privatelink.ods.opinsights.azure.com"
    agentsvc = "privatelink.agentsvc.azure-automation.net"
  }
}

resource "azurerm_monitor_private_link_scope" "telemetry" {
  name                  = "ampls-airline-telemetry"
  resource_group_name   = azurerm_resource_group.demo.name
  ingestion_access_mode = "PrivateOnly"
  query_access_mode     = "PrivateOnly"
}

resource "azurerm_monitor_private_link_scoped_service" "workspace" {
  name                = "amplsrs-workspace"
  resource_group_name = azurerm_resource_group.demo.name
  scope_name          = azurerm_monitor_private_link_scope.telemetry.name
  linked_resource_id  = azurerm_log_analytics_workspace.telemetry.id
}

resource "azurerm_monitor_private_link_scoped_service" "app_insights" {
  name                = "amplsrs-app-insights"
  resource_group_name = azurerm_resource_group.demo.name
  scope_name          = azurerm_monitor_private_link_scope.telemetry.name
  linked_resource_id  = azurerm_application_insights.app.id
}

resource "azurerm_private_dns_zone" "monitor" {
  for_each            = local.monitor_private_dns_zones
  name                = each.value
  resource_group_name = azurerm_resource_group.demo.name
}

resource "azurerm_private_dns_zone_virtual_network_link" "monitor" {
  for_each              = local.monitor_private_dns_zones
  name                  = "link-${each.key}"
  resource_group_name   = azurerm_resource_group.demo.name
  private_dns_zone_name = azurerm_private_dns_zone.monitor[each.key].name
  virtual_network_id    = azurerm_virtual_network.demo.id
}

resource "azurerm_private_endpoint" "monitor" {
  name                = "pe-monitor"
  resource_group_name = azurerm_resource_group.demo.name
  location            = azurerm_resource_group.demo.location
  subnet_id           = azurerm_subnet.private_endpoints.id

  private_service_connection {
    name                           = "psc-monitor"
    private_connection_resource_id = azurerm_monitor_private_link_scope.telemetry.id
    subresource_names              = ["azuremonitor"]
    is_manual_connection           = false
  }

  # Azure Monitor also registers its agent storage endpoints in the blob zone the storage endpoint uses.
  private_dns_zone_group {
    name = "dzg-monitor"
    private_dns_zone_ids = concat(
      [for k in sort(keys(local.monitor_private_dns_zones)) : azurerm_private_dns_zone.monitor[k].id],
      [local.blob_dns_zone_id],
    )
  }

  # Scoped resources must be linked first so their workspace-specific records are written to the zones.
  depends_on = [
    azurerm_monitor_private_link_scoped_service.workspace,
    azurerm_monitor_private_link_scoped_service.app_insights,
  ]
}

resource "azurerm_role_assignment" "telemetry_reader" {
  scope                = azurerm_log_analytics_workspace.telemetry.id
  role_definition_name = "Log Analytics Reader"
  principal_id         = var.telemetry_reader_group_id
  principal_type       = var.telemetry_reader_principal_type
}

resource "azurerm_monitor_action_group" "security_owner" {
  name                = "ag-security-owner"
  short_name          = "secowner"
  resource_group_name = azurerm_resource_group.demo.name

  email_receiver {
    name                    = "response-owner"
    email_address           = var.security_response_owner.email
    use_common_alert_schema = true
  }
}

locals {
  security_alerts = {
    auth_scope_failures          = { event = "security.auth_scope_failure", description = "Repeated authentication or scope failures" }
    integrity_signature_failures = { event = "security.integrity_signature_failure", description = "Integrity or signature verification failures" }
    budget_exhausted             = { event = "security.budget_exhausted", description = "Exhausted investigation or model budget" }
  }
}

resource "azurerm_monitor_scheduled_query_rules_alert_v2" "security" {
  for_each             = local.security_alerts
  name                 = "alert-security-${replace(each.key, "_", "-")}"
  resource_group_name  = azurerm_resource_group.demo.name
  location             = azurerm_resource_group.demo.location
  description          = each.value.description
  scopes               = [azurerm_log_analytics_workspace.telemetry.id]
  severity             = 1
  evaluation_frequency = "PT${var.security_alert_settings.evaluation_frequency_minutes}M"
  window_duration      = "PT${var.security_alert_settings.window_minutes}M"

  criteria {
    # One row per matching event; the Count aggregation counts rows, so repeats reach the threshold.
    query                   = "AppTraces | where TimeGenerated > ago(${var.security_alert_settings.window_minutes}m) | where tostring(Properties[\"event.name\"]) == \"${each.value.event}\" | project TimeGenerated"
    time_aggregation_method = "Count"
    operator                = "GreaterThanOrEqual"
    threshold               = var.security_alert_settings.failure_threshold

    failing_periods {
      minimum_failing_periods_to_trigger_alert = 1
      number_of_evaluation_periods             = 1
    }
  }

  action {
    action_groups = [azurerm_monitor_action_group.security_owner.id]
  }
}
