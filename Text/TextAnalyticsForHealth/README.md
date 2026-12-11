---
page_type: sample
languages:
- csharp
products:
- azure
- azure-cognitive-search
- ai-services
name: Text Analytics for health custom skill for Foundry IQ (Azure AI Search)
description: This custom skill uses Text Analytics for health in Azure Language to identify healthcare entities and relations.
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Text/TextAnalyticsForHealth/azuredeploy.json
---

# TextAnalyticsForHealth

This custom skill uses [Text Analytics for health](https://learn.microsoft.com/azure/ai-services/language-service/text-analytics-for-health/overview) in Azure Language to extract healthcare entities, assertions, linked data sources, and relations from text in a Foundry IQ (Azure AI Search) enrichment pipeline.

The function calls Azure Language with Microsoft Entra ID authentication through its system-assigned managed identity. It doesn't use a Language resource key.

> [!NOTE]
> Earlier versions of this sample used a `TEXT_ANALYTICS_API_KEY` setting, and their ARM template created a keyed Language resource. This version is keyless and doesn't create the Language resource. Also, `relationType` is now a string such as `"DosageOfMedication"` instead of an empty object, and assertion values use the service's camelCase values, such as `"negative"`.

## Requirements

- .NET 10 and Azure Functions v4 isolated worker. See the [Hello World requirements](../../Template/HelloWorld/README.md#requirements) for tooling and local setup.
- An [Azure Language resource](https://learn.microsoft.com/azure/ai-services/language-service/overview) with a **custom subdomain** endpoint, such as `https://<resource-name>.cognitiveservices.azure.com/`. Microsoft Entra authentication doesn't work with regional endpoints. You can [disable local (key) authentication](https://learn.microsoft.com/azure/ai-services/disable-local-auth) on the resource.
- Permission to assign Azure roles on the Language resource.

## Settings

Set these function app settings. For local development, set them under `Values` in `local.settings.json`, sign in with `az login`, and grant your development identity the same role as the deployed function.

| Setting | Value |
|---|---|
| `TEXT_ANALYTICS_API_ENDPOINT` | Custom subdomain endpoint of the Language resource, for example `https://<resource-name>.cognitiveservices.azure.com/`. |

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FText%2FTextAnalyticsForHealth%2Fazuredeploy.json)

1. Deploy the Flex Consumption infrastructure. The template creates the function app and its host storage, but doesn't create or grant access to a Language resource.
2. Grant the function app's system-assigned identity the **Cognitive Services Language Reader** role on the Language resource:

   ```bash
   az role assignment create \
     --assignee <function-app-principal-id> \
     --role "Cognitive Services Language Reader" \
     --scope <language-resource-id>
   ```

3. Configure the [app settings](#settings), then publish the code from this directory. Use the `functionAppName` deployment output:

   ```bash
   func azure functionapp publish <function-app-name>
   ```

4. Call `/api/TextAnalyticsForHealth` with a function key and the sample request below.

Role assignments can take a few minutes to take effect. Until then, the skill returns a `401` or `403` status in the record error.

## Inputs and request headers

Each record accepts `text` (required) and `languageCode` (optional). Records in a request are analyzed in parallel, one Text Analytics for health job per record. Text longer than 125,000 text elements is truncated and the record gets a warning.

| Header | Description | Default |
|---|---|---|
| `timeout` | Seconds the function can spend before it returns. The function stops waiting 5 seconds before this value, and records that haven't finished get an error. The effective wait is capped at 225 seconds. | `230` |
| `defaultLanguageCode` | Language used for records that don't provide `languageCode`. | `en` |

The `timeout` header differs from the skill's `timeout` property. If a call exceeds the skill's `timeout`, the indexer drops the whole response. The header makes the function return partial results before that happens, so set it to the skill `timeout` or lower.

## Sample input

```json
{
    "values": [
        {
            "recordId": "record1",
            "data": { "text": "Patient was prescribed 100mg ibuprofen twice daily. No signs of fever." }
        }
    ]
}
```

## Sample output

The response can contain many entities and data-source entries. This excerpt shows the `100mg` dosage entity from a successful analysis; the full response also includes the medication, frequency, symptom, and relation results.

```json
{
    "values": [
        {
            "recordId": "health1",
            "data": {
                "status": "succeeded",
                "entities": [
                    {
                        "text": "100mg",
                        "category": "Dosage",
                        "subCategory": null,
                        "confidenceScore": 1,
                        "offset": 23,
                        "length": 5,
                        "normalizedText": null,
                        "assertion": null,
                        "dataSources": []
                    }
                ]
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

## Sample skillset integration

Add a custom Web API skill to your Foundry IQ skillset. Inputs and outputs should reflect your enrichment tree. The function key authenticates calls to the function, not to Azure Language.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "name": "textanalyticsforhealth",
    "description": "Text Analytics for health",
    "uri": "[AzureFunctionEndpointUrl]/api/TextAnalyticsForHealth",
    "httpHeaders": {
        "x-functions-key": "[FunctionKey]",
        "timeout": "220",
        "defaultLanguageCode": "en"
    },
    "httpMethod": "POST",
    "timeout": "PT230S",
    "context": "/document",
    "batchSize": 1,
    "inputs": [
        {
            "name": "text",
            "source": "/document/content"
        }
    ],
    "outputs": [
        {
            "name": "entities",
            "targetName": "healthEntities"
        },
        {
            "name": "relations",
            "targetName": "healthRelations"
        }
    ]
}
```