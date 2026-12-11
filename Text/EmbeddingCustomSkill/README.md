# Custom embedding skill for Azure AI Search

Generate text embeddings with a Foundry-hosted Cohere model that isn't available through your Azure AI Search built-in embedding skills. This Python Azure Function does only document embedding: it accepts text, calls the model, and returns a vector using the [Custom Web API skill contract](https://learn.microsoft.com/azure/search/cognitive-search-custom-skill-web-api).

Use **Cohere Embed v5 Fast** as a starting point. The deployment name is configurable, so the same function also supports Embed v5 Pro, Embed v4, or another deployment exposing the same Cohere v2 Embed request and response schema. This isn't a generic adapter for every embedding API.

The model call uses managed identity, not a model API key. Azure AI Search calls the function with a function key. Backup, migration, chunking, chat completion, and query-time vectorization aren't included.

## Prerequisites

- Python 3.12, [Azure Functions Core Tools v4](https://learn.microsoft.com/azure/azure-functions/functions-run-local), and Azure CLI.
- A deployed Cohere embedding model on a Foundry resource with the native provider endpoint and Microsoft Entra authentication enabled.
- [Model inference access](#grant-access-to-the-model) for the function's managed identity in Azure and for your developer account when running locally.
- An Azure AI Search index, indexer, and a vector field with dimensions matching the configured model output.
- For local hosting with the example storage setting, run the [Azurite storage emulator](https://learn.microsoft.com/azure/storage/common/storage-use-azurite).

Select an available model in your region. Cohere documents the current model IDs as `embed-v5.0-fast`, `embed-v5.0-pro`, and `embed-v4.0`; Foundry requests must use **your deployment name**, which can differ from these IDs. See [Cohere model details](https://docs.cohere.com/docs/cohere-embed).

### Grant access to the model

Before calling the skill, assign **Cognitive Services User** on the Foundry resource that hosts the model (`Microsoft.CognitiveServices/accounts`), not on the Foundry project or the Azure AI Search service. Use an account with permission to assign Azure roles on that resource.

1. For an existing function app that doesn't have a managed identity, open the function app in the Azure portal. Under **Identity** > **System assigned**, set **Status** to **On** and select **Save**. The sample deployment template enables this identity for you, but doesn't grant it model access.
2. On the Foundry resource, select **Access control (IAM)** > **Add** > **Add role assignment**. Select **Cognitive Services User**, then select **Next**.
3. On the **Members** tab, select **Managed identity** > **Select members**. Select the function app's system-assigned identity, or the attached user-assigned identity if you set `AZURE_CLIENT_ID`. Finish the assignment with **Review + assign**.

For local testing, assign the same role on the Foundry resource to the developer account you use with `az login`. Allow time for role assignments to propagate. See [configure Microsoft Entra ID for Foundry inference](https://learn.microsoft.com/azure/foundry/foundry-models/how-to/configure-entra-id#configure-microsoft-entra-id-for-inference).

## Configuration

| Setting | Description |
| --- | --- |
| `COHERE_ENDPOINT` | Full native provider URL, such as `https://<resource-name>.services.ai.azure.com/providers/cohere/v2/embed`. Don't include a query string. |
| `COHERE_DEPLOYMENT` | Required deployment name. |
| `COHERE_DIMENSIONS` | Positive output dimension; defaults to `1024`. Must be supported by the model and match the index field. |
| `COHERE_API_VERSION` | API version accepted by your Foundry endpoint; defaults to `2024-05-01-preview`, matching the linked migration sample. |
| `AZURE_CLIENT_ID` | Optional client ID of a user-assigned managed identity attached to the function. Omit for system-assigned identity. |
| `AZURE_FUNCTIONS_ENVIRONMENT` | Core Tools uses `Development` locally. Only this value selects `DefaultAzureCredential`; Azure hosting uses `ManagedIdentityCredential`. Don't set `Development` in Azure. |

Use the Foundry resource's `/providers/cohere/v2/embed` endpoint, not a project URL, `/models/embeddings`, or a legacy serverless `/v1/embed` endpoint. Those routes have different authentication or API contracts.

The function always sends `input_type: search_document`, `embedding_types: ["float"]`, and `truncate: NONE`. Long inputs fail instead of being silently truncated. Split documents upstream, for example with a Text Split skill.

## Run locally

From the repository root, run these PowerShell commands:

```powershell
Set-Location .\Text\EmbeddingCustomSkill
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements.txt
Copy-Item local.settings.json.example local.settings.json
```

In `local.settings.json`, replace the endpoint and deployment placeholders. Then sign in and start the function:

```powershell
az login
.\.venv\Scripts\Activate.ps1
func start
```

Send the request in [api-test.http](api-test.http) using the VS Code REST Client extension, or POST its JSON body to `http://localhost:7071/api/embed`. Core Tools doesn't enforce function keys locally by default.

### Input

```json
{
  "values": [
    {
      "recordId": "1",
      "data": {
        "text": "Text to embed."
      }
    }
  ]
}
```

Each `recordId` must be a nonempty string, unique within the request. Each `data.text` must be a nonempty string. A request accepts 1 through 96 records, matching the [Cohere Embed API text batch limit](https://docs.cohere.com/reference/embed).

### Output

```json
{
  "values": [
    {
      "recordId": "1",
      "data": {
        "vector": [0.1, -0.2, 0.3]
      },
      "errors": null,
      "warnings": null
    }
  ]
}
```

The example vector is abbreviated. Actual vectors contain exactly `COHERE_DIMENSIONS` finite, float32-compatible numbers.

Invalid text produces a record-level `errors: [{"message": "..."}]` with empty `data`; other valid records still run. Invalid JSON, record IDs, or batch sizes produce HTTP 400 before any model call. The function batches all valid texts into one model request and preserves their association with the original record IDs.

Provider throttling returns HTTP 429; provider 5xx, network, and identity failures return HTTP 503. `Retry-After` is forwarded when supplied for throttling or provider 5xx responses. Other provider failures, malformed responses, and dimension mismatches return HTTP 502. Azure AI Search retries HTTP 429, 502, and 503 twice. These are whole-batch failures, not empty-vector successes; provider response bodies aren't returned or logged.

One provider-rejected input can fail the entire model batch. Set `batchSize` to `1` when isolating such failures. Keep chunk sizes within model limits and account for retried calls in model quota and cost estimates.

## Deploy to Azure

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FText%2FEmbeddingCustomSkill%2Fazuredeploy.json)

The [ARM template](azuredeploy.json) provisions a Linux Consumption function app with a system-assigned identity and storage. It doesn't deploy a model, assign model permissions, or publish function code. The function host uses a generated storage connection string; inference uses managed identity.

Alternatively, deploy the local template. From this skill's directory:

```powershell
az deployment group create --resource-group <function-resource-group> --template-file azuredeploy.json --parameters cohereEndpoint="https://<resource-name>.services.ai.azure.com/providers/cohere/v2/embed" cohereDeployment="<deployment-name>" dimensions=1024
```

Use the `functionAppName` and `functionPrincipalId` deployment outputs in the following commands. The Foundry resource ID is the full resource ID of the model-hosting `Microsoft.CognitiveServices/accounts` resource, not the project or model deployment.

```powershell
az role assignment create --assignee-object-id <functionPrincipalId> --assignee-principal-type ServicePrincipal --role "Cognitive Services User" --scope <foundry-resource-id>
func azure functionapp publish <functionAppName> --python
```

Allow time for role assignments to propagate. For an existing function app, [grant model access](#grant-access-to-the-model) and add the configuration settings before publishing. Both the function and your local development machine need network access to the Foundry endpoint.

For production, review network access, quotas, monitoring, and hosting requirements. Protect and rotate the function key; don't commit a populated skillset or local settings file. If you require keyless Search-to-function authentication as well, configure App Service Authentication with Microsoft Entra ID and the skill's `authResourceId` separately. Don't remove function-key protection without configuring and validating that replacement.

## Connect to a skillset

Use [skillset.json](skillset.json) as the starting point. Replace the function URL and key, then create or update the skillset and attach it to your indexer.

The example embeds `/document/content` and writes `/document/content_vector`. Keep `batchSize` at or below `96` (the Search default of `1000` isn't supported). Start with `batchSize: 16` and `degreeOfParallelism: 1`; tune against model quotas.

Add this entry to your indexer's `outputFieldMappings`:

```json
{
  "sourceFieldName": "/document/content_vector",
  "targetFieldName": "content_vector"
}
```

The target index field must be `Collection(Edm.Single)`, be searchable, specify a vector search profile, and have `dimensions` equal to `COHERE_DIMENSIONS`. This skill doesn't create or modify indexes.

For pre-split chunks, change the skill context to `/document/pages/*` and the input source to `/document/pages/*`. The output is then `/document/pages/*/content_vector`; use index projections to store one chunk and vector per search document.

At query time, generate compatible query vectors separately with `input_type: search_query` and the same model and dimensions, then send vector queries to Search. This sample intentionally provides no query endpoint or custom vectorizer.

## Test and verify

Run the isolated unit tests from this skill's directory:

```powershell
.\.venv\Scripts\python.exe -m unittest discover -s tests -p "test_*.py" -v
```

Tests mock the identity and HTTP boundaries; they don't call Azure or consume model quota.

For a live check, send [api-test.http](api-test.http) to your deployed function with its key. Expect HTTP 200, two correlated record IDs, no errors, and a vector of exactly `COHERE_DIMENSIONS` numbers for each record. Then run your indexer and verify that the vector field is populated without skill errors. These live checks are required to validate your deployment's endpoint, API version, identity permissions, model availability, and network access.

## References

- [Embedding model migration sample](https://github.com/Azure-Samples/azure-search-python-samples/tree/main/embedding-model-migration): the broader workflow that motivated this standalone skill.
- [Cohere on Azure](https://docs.cohere.com/docs/cohere-on-microsoft-azure)
- [Custom Web API skill](https://learn.microsoft.com/azure/search/cognitive-search-custom-skill-web-api)
- [Vector index fields](https://learn.microsoft.com/azure/search/vector-search-how-to-create-index)
