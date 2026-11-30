locals {
  metadata_workbook = jsonencode({
    version = "Notebook/1.0"
    fallbackResourceIds = [
      azurerm_application_insights.app.id,
      azurerm_log_analytics_workspace.telemetry.id
    ]
    items = [
      {
        type = 1
        content = {
          json = "Metadata-only Foundry assurance. A blank interval is unavailable, not zero. These charts do not measure internal Foundry inference, complete billing, or response content."
        }
      },
      {
        type = 3
        content = {
          version      = "KqlItem/1.0"
          query        = <<-KQL
            AppMetrics
            | where TimeGenerated > ago(24h)
            | where Name == "gen_ai.client.token.usage"
            | extend tokenType = coalesce(tostring(parse_json(Properties)["gen_ai.token.type"]), "unknown")
            | summarize tokens = sum(Sum), sampleAt = max(TimeGenerated) by tokenType, bin(TimeGenerated, 15m)
            | project TimeGenerated, tokenType, tokens, sampleAt
            | order by TimeGenerated asc
          KQL
          size         = 0
          title        = "Application token usage (observed)"
          queryType    = 0
          resourceType = "microsoft.insights/components"
          crossComponentResources = [
            azurerm_application_insights.app.id
          ]
          timeContext = {
            durationMs = 86400000
          }
          visualization = "timechart"
        }
      },
      {
        type = 3
        content = {
          version      = "KqlItem/1.0"
          query        = <<-KQL
            AppMetrics
            | where TimeGenerated > ago(24h)
            | where Name == "gen_ai.client.operation.duration"
            | summarize meanSeconds = avg(Sum / ItemCount), sampleAt = max(TimeGenerated) by bin(TimeGenerated, 15m)
            | project TimeGenerated, meanSeconds, sampleAt
            | order by TimeGenerated asc
          KQL
          size         = 0
          title        = "Application managed-operation duration (observed)"
          queryType    = 0
          resourceType = "microsoft.insights/components"
          crossComponentResources = [
            azurerm_application_insights.app.id
          ]
          timeContext = {
            durationMs = 86400000
          }
          visualization = "timechart"
        }
      },
      {
        type = 3
        content = {
          version      = "KqlItem/1.0"
          query        = <<-KQL
            AppMetrics
            | where TimeGenerated > ago(24h)
            | extend propertiesText = tostring(Properties)
            | where propertiesText has "API ID" and propertiesText has "Operation ID" and propertiesText has "Model configuration"
            | summarize tokens = sum(Sum), samples = sum(ItemCount), sampleAt = max(TimeGenerated) by Name
            | project Name, tokens, samples, sampleAt
            | order by sampleAt desc
          KQL
          size         = 0
          title        = "APIM LLM token metrics (aggregate; caller omitted)"
          queryType    = 0
          resourceType = "microsoft.insights/components"
          crossComponentResources = [
            azurerm_application_insights.app.id
          ]
          timeContext = {
            durationMs = 86400000
          }
          visualization = "table"
        }
      }
    ]
  })
}

resource "azurerm_application_insights_workbook" "foundry_metadata" {
  name                = uuidv5("url", "${azurerm_application_insights.app.id}/foundry-metadata")
  resource_group_name = azurerm_resource_group.demo.name
  location            = azurerm_resource_group.demo.location
  display_name        = "Foundry metadata assurance"
  description         = "Private metadata-only token, duration and sample-time views; no prompts or inference claims."
  category            = "workbook"
  source_id           = lower(azurerm_application_insights.app.id)
  data_json           = local.metadata_workbook
}

output "foundry_metadata_workbook_id" {
  description = "Private Application Insights workbook for bounded metadata-only Foundry assurance"
  value       = azurerm_application_insights_workbook.foundry_metadata.id
}
