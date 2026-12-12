---
topic: sample
languages:
- csharp
products:
- azure-cognitive-search
- azure-functions
name: Get File Extension sample skill for Foundry IQ (Azure AI Search)
description: This custom skill returns the document's extension and file name without extension.
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Utils/GetFileExtension/azuredeploy.json
---

# GetFileExtension

This custom skill returns the document's file extension and the file name without the extension for indexing in Foundry IQ (Azure AI Search).

## Requirements

This skill uses .NET 10 on the Azure Functions v4 isolated worker. See the [Hello World requirements](../../Template/HelloWorld/README.md#requirements) for tooling and local setup.

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FUtils%2FGetFileExtension%2Fazuredeploy.json)

The button creates a Flex Consumption function app with managed identity for host storage and Functions host telemetry. Use the `functionAppName` deployment output to publish the code from this directory:

```bash
func azure functionapp publish <function-app-name>
```

In Azure, `/api/get-file-extension` now requires a function key. Update callers that previously used anonymous access.

## Sample input

```json
{
    "values": [
        {
            "recordId": "1",
            "data":
            {
                "documentName": "2020_quarterly_earnings.docx"
            }
        },
        {
            "recordId": "foo1",
            "data":
            {
                "documentName": "IMPORTANT_COMPANY_ANNOUNCEMENT.eml"
            }
        }
    ]
}
```

## Sample output

```json
{
    "values": [
        {
            "recordId": "1",
            "data": {
                "extension" : ".docx",
                "fileName" : "2020_quarterly_earnings"
            },
            "errors": [],
            "warnings": []
        },
        {
            "recordId": "foo1",
            "data": {
                "extension" : ".eml",
                "fileName" : "IMPORTANT_COMPANY_ANNOUNCEMENT"
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

## Sample skillset integration

Add a custom Web API skill to your Foundry IQ skillset. Adjust the input and output paths to match your data.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "description": "Our Custom Get File Extension custom skill",
    "context": "/document",
    "uri": "[AzureFunctionEndpointUrl]/api/get-file-extension",
    "httpHeaders": { "x-functions-key": "[FunctionKey]" },
    "batchSize": 1,
    "inputs": [
        {
            "name": "documentName",
            "source": "/document/metadata_storage_name"
        }
    ],
    "outputs": [
        {
            "name": "extension",
            "targetName": "extension"
        },
        {
            "name": "fileName",
            "targetName": "fileName"
        }
    ]
}
```
