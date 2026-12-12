---
page_type: sample
languages:
- python
products:
- azure
- azure-cognitive-search
- azure-openai
- azure-functions
name: Chat completion sample skill for Foundry IQ (Azure AI Search)
description: "This custom skill calls a chat model deployed in Azure OpenAI or Microsoft Foundry to summarize text, extract entities, or caption images."
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/ChatCompletionCustomSkill/azuredeploy.json
---

# Chat completion custom skill

This Python custom skill calls a chat model deployed in Azure OpenAI or Microsoft Foundry during Foundry IQ (Azure AI Search) indexing. It supports three scenarios, selected by the `scenario` HTTP header:

| Scenario | Input | Output |
|---|---|---|
| `summarization` | `text` | `generative-summary` (string) |
| `entity-recognition` | `text` | `entities` (array of strings) |
| `image-captioning` | `image` (a normalized image with `data` and `contentType`) | `generative-caption` (string) |

The function calls the model through the [OpenAI v1 API](https://learn.microsoft.com/azure/ai-foundry/openai/api-version-lifecycle) with Microsoft Entra ID authentication. It doesn't store a model API key.

> [!TIP]
> Foundry IQ has a built-in [GenAI Prompt skill](https://learn.microsoft.com/azure/search/cognitive-search-skill-genai-prompt) that calls a chat model without a function app. Use the built-in skill when it supports your model and prompt. Use this sample when you need custom request handling, prompt logic, or output parsing.

> [!NOTE]
> Earlier versions of this sample used the `azure-ai-inference` package with the `AZURE_INFERENCE_CREDENTIAL` and `AZURE_CHAT_COMPLETION_ENDPOINT` settings. This version:
>
> - Uses `AZURE_OPENAI_ENDPOINT` and `AZURE_OPENAI_DEPLOYMENT` with managed identity instead of an API key.
> - Requires a function key to call `/api/custom_skill`.
> - Returns record errors as `{ "message": "..." }` objects, as the custom skill interface expects.
> - Asks the model for JSON in the `entity-recognition` scenario and returns `entities` as an array instead of a model-formatted string.

## Requirements

- Python 3.13 and Azure Functions v4 (Python v2 programming model). For local runs, install [Azure Functions Core Tools](https://learn.microsoft.com/azure/azure-functions/functions-run-local).
- An Azure OpenAI or Microsoft Foundry resource with a chat model deployment. As of December 11, 2026, `gpt-6.2-sol` (version `2026-11-17`) is generally available, supports Chat Completions and text and image inputs, and isn't deprecated. The model metadata in the test subscription lists an inference deprecation date of November 17, 2027. Lifecycle and regional availability can change; check the [model retirement schedule](https://learn.microsoft.com/azure/foundry/openai/concepts/model-retirement-schedule) and [model availability](https://learn.microsoft.com/azure/foundry/foundry-models/concepts/models-sold-directly-by-azure-region-availability) before deployment. For image captioning, choose a model that supports image input.
- Permission to assign Azure roles on that resource. The function calls the model by using its system-assigned managed identity.

## Settings

Set these function app settings. For local development, copy `local.settings.json.example` to `local.settings.json`, set the values, and sign in with `az login`. Grant your development identity the same role as the deployed function.

| Setting | Value |
|---|---|
| `AZURE_OPENAI_ENDPOINT` | HTTPS endpoint of the resource, such as `https://<resource-name>.openai.azure.com`. Don't include `/openai/v1`. |
| `AZURE_OPENAI_DEPLOYMENT` | Name of the chat model deployment. |
| `MAX_COMPLETION_TOKENS` | Optional. Maximum tokens per completion. Defaults to `1024`. Reasoning models count reasoning tokens toward this limit. |
| `MODEL_TIMEOUT_SECONDS` | Optional. Timeout for each model call. Defaults to `60`. |

The prompts are in [custom_prompts.json](custom_prompts.json). Edit them to change the model's instructions. If you change the entity-recognition prompt, keep asking for a JSON object with an `entities` array.

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FChatCompletionCustomSkill%2Fazuredeploy.json)

1. Deploy the Flex Consumption infrastructure (Python 3.13). The template creates the function app and its host storage, but doesn't create or grant access to a model deployment.
2. Grant the function app's system-assigned identity the **Cognitive Services OpenAI User** role on the Azure OpenAI or Foundry resource:

   ```bash
   az role assignment create \
     --assignee <function-app-principal-id> \
     --role "Cognitive Services OpenAI User" \
     --scope <openai-or-foundry-resource-id>
   ```

3. Configure the [app settings](#settings), then publish the code from this directory. Use the `functionAppName` deployment output. Flex Consumption installs `requirements.txt` with a remote build.

   ```bash
   func azure functionapp publish <function-app-name>
   ```

4. Call `/api/custom_skill` with a function key and a `scenario` header. [api-test.http](api-test.http) has sample requests for each scenario. `/api/health` doesn't need a key.

Role assignments can take a few minutes to take effect. Until then, records return an error that mentions status `401` or `403`.

## Sample input

```json
{
    "values": [
        {
            "recordId": "0",
            "data": {
                "text": "Michael Jordan played 15 seasons in the NBA for the Chicago Bulls and Washington Wizards."
            }
        }
    ]
}
```

## Sample output

With the `scenario: entity-recognition` header, the model returns an array of entity strings. Exact results vary by model:

```json
{
    "values": [
        {
            "recordId": "0",
            "data": {
                "entities": [
                    "Michael Jordan",
                    "NBA",
                    "Chicago Bulls",
                    "Washington Wizards"
                ]
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

If a record fails, its `data` is empty and `errors` contains a message. A completion with no visible text or one truncated by the completion token limit is a record error, not a successful enrichment. Entity-recognition responses must contain an `entities` array of strings; other item types are rejected rather than converted to text. For HTTP errors from the model endpoint, the message includes the status code but not the response body.

## Sample skillset integration

Add a custom Web API skill to your Foundry IQ skillset. The function key authenticates calls to the function. The function authenticates to the model with its managed identity.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "name": "chat-summarization",
    "description": "Summarize each document with a chat model",
    "uri": "[AzureFunctionEndpointUrl]/api/custom_skill",
    "httpHeaders": {
        "x-functions-key": "[FunctionKey]",
        "scenario": "summarization"
    },
    "httpMethod": "POST",
    "timeout": "PT230S",
    "context": "/document",
    "batchSize": 4,
    "degreeOfParallelism": 1,
    "inputs": [
        {
            "name": "text",
            "source": "/document/content"
        }
    ],
    "outputs": [
        {
            "name": "generative-summary",
            "targetName": "summary"
        }
    ]
}
```

For image captioning, set `"scenario": "image-captioning"`, set the indexer's `imageAction` to `generateNormalizedImages`, use `/document/normalized_images/*` as the context, and map the `image` input from `/document/normalized_images/*`.

The function processes up to eight records in a batch at the same time. Keep `batchSize` and `degreeOfParallelism` low enough for the deployment's tokens-per-minute quota. Rate-limited records return an error that mentions status `429`.
