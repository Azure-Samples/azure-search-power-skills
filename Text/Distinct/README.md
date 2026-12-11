---
page_type: sample
languages:
- csharp
products:
- azure
- azure-cognitive-search
name: Distinct sample skill for Foundry IQ (Azure AI Search)
description: This custom skill removes duplicates from a list of terms.
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Text/Distinct/azuredeploy.json
---

# Distinct

This custom skill removes duplicates from a list of terms for Foundry IQ (Azure AI Search).

Terms are considered the same if they only differ by casing, separators such as spaces, or punctuation, or if they have a common entry in the thesaurus.

## Requirements

This skill uses .NET 10 on the Azure Functions v4 isolated worker. See the [Hello World requirements](../../Template/HelloWorld/README.md#requirements) for tooling and local setup.

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FText%2FDistinct%2Fazuredeploy.json)

The button creates a Flex Consumption function app with managed identity for host storage and Functions host telemetry. Use the `functionAppName` deployment output to publish the code from this directory:

```bash
func azure functionapp publish <function-app-name>
```

In Azure, include a function key when calling `/api/distinct`.

## Settings

This function uses a JSON file called [`thesaurus.json`](./thesaurus.json) that can be found at the root of this project, and that will be deployed with the function. This file contains a simple list of lists of synonyms. For each list of synonyms, the first is considered the canonical form. Please replace this file with your own data.

## Sample input

```json
{
    "values": [
        {
            "recordId": "foobar2",
            "data":
            {
                "words": [
                    "MSFT",
                    "U.S.A",
                    "word",
                    "United states",
                    "WOrD",
                    "Microsoft Corp."
                ]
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
            "recordId": "foobar2",
            "data": {
                "distinct": [
                    "Microsoft",
                    "USA",
                    "word"
                ]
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
    "description": "Distinct entities",
    "uri": "[AzureFunctionEndpointUrl]/api/distinct",
    "httpHeaders": { "x-functions-key": "[FunctionKey]" },
    "batchSize": 1,
    "context": "/document/merged_content",
    "inputs": [
        {
            "name": "words",
            "source": "/document/merged_content/organizations"
        }
    ],
    "outputs": [
        {
            "name": "distinct",
            "targetName": "distinct_organizations"
        }
    ]
}
```
