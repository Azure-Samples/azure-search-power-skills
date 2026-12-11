---
page_type: sample
languages:
- csharp
products:
- azure
- azure-cognitive-search
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Template/HelloWorld/azuredeploy.json
name: "Hello World sample skill for Foundry IQ (Azure AI Search)"
description: "This Hello World custom skill can be used as a template to create your own skills."
---

# Hello World (template)

This "Hello World" custom skill can be used as a template to create your own skills for Foundry IQ (Azure AI Search). It's an Azure Function that runs on .NET 10 with the [isolated worker model](https://learn.microsoft.com/azure/azure-functions/dotnet-isolated-process-guide) and is hosted on the [Flex Consumption plan](https://learn.microsoft.com/azure/azure-functions/flex-consumption-plan).

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- [Azure Functions Core Tools](https://learn.microsoft.com/azure/azure-functions/functions-run-local) v4, to run locally and to publish
- [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli), to deploy the infrastructure
- [Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite), to run locally

## Settings

This function doesn't require any skill-specific application settings.

The deployment template doesn't use keys or connection strings for the function app's dependencies:

- The function app has a system-assigned managed identity.
- The host storage account has shared key access disabled. The identity has the **Storage Blob Data Owner** role, which it uses for `AzureWebJobsStorage` and for the deployment package container.
- Application Insights has local authentication disabled. The identity has the **Monitoring Metrics Publisher** role and sends telemetry with Microsoft Entra ID (`APPLICATIONINSIGHTS_AUTHENTICATION_STRING=Authorization=AAD`).
- Basic authentication for FTP and SCM publishing is disabled.

## Run locally

Start Azurite, and then run the function from this folder:

```bash
func start
```

Send the [sample input](#sample-input) to `http://localhost:7071/api/hello-world`.

## Deployment

Deploying this skill is a two-step process: create the infrastructure, and then publish the code.

1. Create the infrastructure by selecting **Deploy to Azure**, or by running the Azure CLI. The template creates a Flex Consumption function app, a storage account, Application Insights, and the role assignments. Choose a region that [supports the Flex Consumption plan](https://learn.microsoft.com/azure/azure-functions/flex-consumption-how-to#view-currently-supported-regions).

   [![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FTemplate%2FHelloWorld%2Fazuredeploy.json)

   ```bash
   az group create --name <resource-group> --location <region>
   az deployment group create --resource-group <resource-group> --template-file azuredeploy.json --query properties.outputs
   ```

2. Publish the code from this folder, using the `functionAppName` output from the deployment:

   ```bash
   func azure functionapp publish <function-app-name>
   ```

3. Get the function key that the skillset uses to call the function:

   ```bash
   az functionapp function keys list --resource-group <resource-group> --name <function-app-name> --function-name hello-world --query default --output tsv
   ```

## hello-world

### Sample input

```json
{
    "values": [
        {
            "recordId": "r1",
            "data":
            {
                "name": "World"
            }
        }
    ]
}
```

### Sample output

```json
{
    "values": [
        {
            "recordId": "r1",
            "data": {
                "greeting": "Hello, World"
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

## Sample skillset integration

In order to use this skill in a Foundry IQ (Azure AI Search) pipeline, you'll need to add a skill definition to your skillset.
Here's a sample skill definition for this example (inputs and outputs should be updated to reflect your particular scenario and skillset environment):

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "description": "Hello world",
    "uri": "https://[function-app-name].azurewebsites.net/api/hello-world?code=[function-key]",
    "batchSize": 1,
    "context": "/document/merged_content/people/*",
    "inputs": [
        {
            "name": "name",
            "source": "/document/merged_content/people/*"
        }
    ],
    "outputs": [
        {
            "name": "greeting",
            "targetName": "greeting"
        }
    ]
}
```