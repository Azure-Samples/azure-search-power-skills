---
page_type: sample
languages:
- csharp
products:
- azure
- azure-cognitive-search
- azure-maps
name: Get geo-point from name sample skill for Foundry IQ (Azure AI Search)
description: "This custom skill takes a string that represents a location (city, country, address, or point of interest) and returns a geo-point from Azure Maps."
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Geo/GeoPointFromName/azuredeploy.json
---

# GeoPointFromName

This custom skill takes a string that represents a location, such as a city, country, address, or point of interest, and returns a geo-point for it. You can map the geo-point to an `Edm.GeographyPoint` field in a Foundry IQ (Azure AI Search) index.

The skill calls the [Azure Maps Get Geocoding API](https://learn.microsoft.com/rest/api/maps/search/get-geocoding) (`2026-01-01`) with Microsoft Entra ID authentication. It doesn't use an Azure Maps shared key.

> [!NOTE]
> Earlier versions of this sample called the Bing Maps Locations API with an `AZUREMAPS_APP_KEY` setting. Bing Maps for Enterprise is being retired, so this version uses Azure Maps. The `mainGeoPoint` output now always uses GeoJSON `[longitude, latitude]` order, and each item in `results` has the shape shown in the [sample output](#sample-output).

## Requirements

- .NET 10 and Azure Functions v4 isolated worker. See the [Hello World requirements](../../Template/HelloWorld/README.md#requirements) for tooling and local setup.
- An [Azure Maps account](https://learn.microsoft.com/azure/azure-maps/how-to-manage-account-keys) (Gen2 pricing tier).
- Permission to assign Azure roles on the Azure Maps account. The function calls Azure Maps by using its system-assigned managed identity.

## Settings

Set these function app settings. For local development, set them under `Values` in `local.settings.json` and sign in with `az login`. Grant your development identity the same role as the deployed function.

| Setting | Value |
|---|---|
| `AZURE_MAPS_CLIENT_ID` | Client ID of the Azure Maps account. In the Azure portal, find it under **Settings** > **Authentication**, or run `az maps account show --name <account> --resource-group <group> --query properties.uniqueId -o tsv`. The client ID isn't a secret. |
| `AZURE_MAPS_ENDPOINT` | Optional. Defaults to `https://atlas.microsoft.com`. To keep requests in a [geographic scope](https://learn.microsoft.com/azure/azure-maps/geographic-scope), use `https://us.atlas.microsoft.com` or `https://eu.atlas.microsoft.com`. |

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FGeo%2FGeoPointFromName%2Fazuredeploy.json)

1. Deploy the Flex Consumption infrastructure. The template creates the function app and its host storage, but doesn't create or grant access to an Azure Maps account.
2. Grant the function app's system-assigned identity the **Azure Maps Search and Render Data Reader** role on the Azure Maps account:

   ```bash
   az role assignment create \
     --assignee <function-app-principal-id> \
     --role "Azure Maps Search and Render Data Reader" \
     --scope <azure-maps-account-resource-id>
   ```

3. Configure the [app settings](#settings), then publish the code from this directory. Use the `functionAppName` deployment output:

   ```bash
   func azure functionapp publish <function-app-name>
   ```

4. Call `/api/geo-point-from-name` with a function key and the sample request below.

Role assignments can take a few minutes to take effect. Until then, the skill returns a `401` or `403` status in the record error.

## Sample input

```json
{
    "values": [
        {
            "recordId": "record1",
            "data": { "address": "Guatemala City" }
        },
        {
            "recordId": "record2",
            "data": { "address": "15127 NE 24th Street, Redmond, WA" }
        }
    ]
}
```

## Sample output

```json
{
    "values": [
        {
            "recordId": "record1",
            "data": {
                "mainGeoPoint": {
                    "type": "Point",
                    "coordinates": [ -90.51323699951172, 14.641980171203613 ]
                },
                "results": [
                    {
                        "type": "PopulatedPlace",
                        "confidence": "High",
                        "formattedAddress": "Guatemala, Guatemala",
                        "coordinates": [ -90.51323699951172, 14.641980171203613 ]
                    }
                ]
            },
            "errors": [],
            "warnings": []
        },
        {
            "recordId": "record2",
            "data": {
                "mainGeoPoint": {
                    "type": "Point",
                    "coordinates": [ -122.138677, 47.630351 ]
                },
                "results": [
                    {
                        "type": "Address",
                        "confidence": "High",
                        "formattedAddress": "15127 NE 24th St, Redmond, WA 98052",
                        "coordinates": [ -122.138677, 47.630351 ]
                    }
                ]
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

When Azure Maps doesn't find a location, `results` is empty, `mainGeoPoint` is omitted, and the record contains a warning.

## Sample skillset integration

Add a custom Web API skill to your Foundry IQ skillset. Inputs and outputs should reflect your enrichment tree. The function key authenticates calls to the function, not to Azure Maps.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "name": "geopointfromname",
    "description": "Geo point from name",
    "uri": "[AzureFunctionEndpointUrl]/api/geo-point-from-name",
    "httpHeaders": { "x-functions-key": "[FunctionKey]" },
    "httpMethod": "POST",
    "timeout": "PT30S",
    "context": "/document/locations/*",
    "batchSize": 10,
    "inputs": [
        {
            "name": "address",
            "source": "/document/locations/*"
        }
    ],
    "outputs": [
        {
            "name": "mainGeoPoint",
            "targetName": "geopoint"
        }
    ]
}
```

To store the first location in an `Edm.GeographyPoint` index field, add an output field mapping such as `{ "sourceFieldName": "/document/locations/0/geopoint", "targetFieldName": "location" }`.