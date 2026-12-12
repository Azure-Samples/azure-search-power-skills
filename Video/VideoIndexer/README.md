---
page_type: sample
languages:
- csharp
products:
- azure
- azure-cognitive-search
- azure-video-indexer
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Video/VideoIndexer/azuredeploy.json
name: Video Indexer sample skill for Foundry IQ (Azure AI Search)
description: "This custom skill submits videos to Azure AI Video Indexer and writes a simplified insights document to Blob Storage, which a second indexer can merge into your Foundry IQ index."
---

# Video Indexer

This custom skill submits videos from Blob Storage to [Azure AI Video Indexer](https://learn.microsoft.com/azure/azure-video-indexer/video-indexer-overview). When Video Indexer finishes, a callback function writes a simplified insights document to a blob container. A second indexer then merges those insights into your Foundry IQ (Azure AI Search) index.

The function app is secretless:

- It gets Video Indexer access tokens from Azure Resource Manager ([Generate Access Token](https://learn.microsoft.com/rest/api/videoindexer/generate/access-token), `2025-04-01`) with its system-assigned managed identity. It doesn't use a Video Indexer API key.
- It gives Video Indexer a one-hour, read-only [user delegation SAS](https://learn.microsoft.com/rest/api/storageservices/create-user-delegation-sas) for each video. It doesn't use a storage account key or connection string.
- It writes insights to Blob Storage with its managed identity.

> [!NOTE]
> Earlier versions of this sample used a classic Video Indexer account key, a storage connection string, and a callback function key in the `MediaIndexer_*` app settings. Classic Video Indexer accounts are retired, so this version requires an ARM-based account. Other breaking changes:
>
> - The `metadata_storage_path` input is the raw blob URL from the enrichment tree, not a Base64-encoded value.
> - The insights document has `originalVideoPath` (the raw blob URL) instead of `originalVideoEncodedMetadataPath`. Apply the `base64Encode` mapping function in the insights indexer, as shown in [Index the insights](#index-the-insights).
> - `organizations` now contains the brands that Video Indexer detects, and `persons` excludes unrecognized faces such as `Unknown #1`.

## How it works

1. The `video-indexer` skill validates that each video URL is in the container set by `VIDEO_CONTAINER_URL`, signs a read-only URL, and uploads the video to Video Indexer. The raw blob URL is stored as the video's external ID. The skill returns the Video Indexer `videoId`.
2. Video Indexer downloads and indexes the video asynchronously, then calls `video-indexer-callback`.
3. The callback reads the video index from Video Indexer, simplifies it, and writes `<videoId>.json` to the container set by `INSIGHTS_CONTAINER_URL`.

The callback route is anonymous to Azure Functions so Video Indexer can call it, but each upload has a unique, unguessable callback token. The function stores only a hash of the token and the submitted source URL in a dedicated state container before uploading. The callback must present that token; the function checks that the video ID matches the recorded submission (or, if the callback arrives before the upload response, verifies the Video Indexer index's external ID against the recorded source) before writing insights. Callback tokens are bearer credentials: don't log callback URLs or tokens.

The worker redacts callback tokens from its request and HTTP dependency telemetry. The sample disables host request telemetry (`Host.Results`) because the worker initializer doesn't control host telemetry; this also disables function execution records in Application Insights and the Function Monitor. Protect access to Video Indexer callback URLs and configure any proxies, gateways, diagnostic logs, and other telemetry to avoid recording query strings. Don't enable verbose request logging.

## Requirements

- .NET 10 and Azure Functions v4 isolated worker. See the [Hello World requirements](../../Template/HelloWorld/README.md#requirements) for tooling and local setup.
- An [ARM-based Azure AI Video Indexer account](https://learn.microsoft.com/azure/azure-video-indexer/create-account-portal).
- A storage account with separate containers for videos, insights, and callback state. They can be in the same account. Keep callback state separate from the insights container so submission records aren't indexed as documents.
- Permission to assign Azure roles on the Video Indexer account and the storage account.

## Settings

Set these function app settings. For local development, set them under `Values` in `local.settings.json`, sign in with `az login`, and grant your development identity the same roles as the deployed function.

| Setting | Value |
|---|---|
| `VIDEO_INDEXER_RESOURCE_ID` | Azure resource ID of the Video Indexer account, for example `/subscriptions/<id>/resourceGroups/<group>/providers/Microsoft.VideoIndexer/accounts/<name>`. The function reads the account ID and location from it. |
| `VIDEO_CONTAINER_URL` | URL of the blob container that holds the videos, for example `https://<account>.blob.core.windows.net/videos`. The skill only signs URLs for blobs in this container. |
| `INSIGHTS_CONTAINER_URL` | URL of the blob container for the simplified insights, for example `https://<account>.blob.core.windows.net/video-insights`. |
| `VIDEO_INDEXER_CALLBACK_STATE_CONTAINER_URL` | URL of a dedicated blob container for per-upload callback registrations, for example `https://<account>.blob.core.windows.net/video-callback-state`. It must be different from the insights container. Registrations expire after 14 days; configure a storage lifecycle rule to delete old blobs (for example, after 30 days). |
| `VIDEO_INDEXER_CALLBACK_URL` | Optional. Defaults to `https://<WEBSITE_HOSTNAME>/api/video-indexer-callback` in Azure. When it's empty locally, videos are indexed but no callback is sent. |

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FVideo%2FVideoIndexer%2Fazuredeploy.json)

1. Deploy the Flex Consumption infrastructure. The template creates the function app and its host storage, but doesn't create or grant access to Video Indexer or your video storage.
2. Grant the function app's system-assigned identity these roles:

   | Role | Scope | Why |
   |---|---|---|
   | **Contributor** | Video Indexer account | Generate Video Indexer access tokens through Azure Resource Manager. |
   | **Storage Blob Delegator** | Storage account that holds the videos | Get a user delegation key to sign read URLs. |
   | **Storage Blob Data Reader** | Video container | A user delegation SAS can't grant more access than its signer has. |
   | **Storage Blob Data Contributor** | Insights container | Write the simplified insights. |
   | **Storage Blob Data Contributor** | Callback state container | Store and read per-upload callback registrations. |

   ```bash
   az role assignment create --assignee <function-app-principal-id> --role "Contributor" --scope <video-indexer-resource-id>
   az role assignment create --assignee <function-app-principal-id> --role "Storage Blob Delegator" --scope <storage-account-resource-id>
   az role assignment create --assignee <function-app-principal-id> --role "Storage Blob Data Reader" --scope <storage-account-resource-id>/blobServices/default/containers/<video-container>
   az role assignment create --assignee <function-app-principal-id> --role "Storage Blob Data Contributor" --scope <storage-account-resource-id>/blobServices/default/containers/<insights-container>
   az role assignment create --assignee <function-app-principal-id> --role "Storage Blob Data Contributor" --scope <storage-account-resource-id>/blobServices/default/containers/<callback-state-container>
   ```

3. Configure the [app settings](#settings), then publish the code from this directory. Use the `functionAppName` deployment output:

   ```bash
   func azure functionapp publish <function-app-name>
   ```

Role assignments can take a few minutes to take effect. Until then, the skill returns a `401` or `403` status in the record error.

## Sample input

```json
{
    "values": [
        {
            "recordId": "r1",
            "data": {
                "metadata_storage_path": "https://<account>.blob.core.windows.net/videos/sample.mp4",
                "metadata_storage_name": "sample.mp4"
            }
        }
    ]
}
```

## Sample output

Video indexing is asynchronous, so the skill only returns the Video Indexer ID of the video. The insights are written to the insights container later.

```json
{
    "values": [
        {
            "recordId": "r1",
            "data": {
                "videoId": "VIDEO_ID_PLACEHOLDER"
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

## Sample insights blob

The callback flattens the [video index](https://learn.microsoft.com/azure/azure-video-indexer/video-indexer-output-json-v2) into this structure:

The callback writes a JSON object with this structure. The values depend on the video being indexed:

```json
{
    "content": "A transcript of the video.",
    "keyPhrases": ["example topic", "positive"],
    "organizations": ["Example organization"],
    "persons": ["Example person"],
    "locations": ["Example location"],
    "indexedVideoId": "<video-id>",
    "thumbnailId": "<thumbnail-id>",
    "originalVideoPath": "https://<account>.blob.core.windows.net/videos/sample.mp4",
    "originalVideoName": "sample.mp4"
}
```

| Property | Description |
|---|---|
| `originalVideoPath` | Raw blob URL of the original video. Base64-encode it to match the key of an index built by the blob indexer. |
| `originalVideoName` | Name of the original video. |
| `indexedVideoId` | ID of the video in Video Indexer. Use it to call Video Indexer APIs for playback or detailed insights. |
| `thumbnailId` | ID of the summary thumbnail in Video Indexer. |
| `content` | Full transcript of the video. |
| `keyPhrases` | Keywords, labels, topics, sentiments, and emotions. |
| `organizations` | Detected brands. |
| `persons` | Named people and recognized faces. |
| `locations` | Named locations. |

## Sample skillset integration

Add a custom Web API skill to the skillset of the indexer that reads your videos. Set the indexer's `dataToExtract` to `storageMetadata` so it doesn't try to crack the video files. The function key authenticates calls to the skill, not to Video Indexer.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "name": "videoIndexer",
    "description": "Video Indexer",
    "uri": "[AzureFunctionEndpointUrl]/api/video-indexer",
    "httpHeaders": { "x-functions-key": "[FunctionKey]" },
    "httpMethod": "POST",
    "timeout": "PT90S",
    "batchSize": 1,
    "context": "/document",
    "inputs": [
        {
            "name": "metadata_storage_path",
            "source": "/document/metadata_storage_path"
        },
        {
            "name": "metadata_storage_name",
            "source": "/document/metadata_storage_name"
        }
    ],
    "outputs": [
        {
            "name": "videoId",
            "targetName": "videoId"
        }
    ]
}
```

Every run of the skill submits the video to Video Indexer again. Blob indexers only process new and changed blobs, but resetting the indexer resubmits every video.

## Index the insights

Create a second indexer that reads the insights container with JSON parsing and merges into the same index. The `base64Encode` mapping on `originalVideoPath` produces the same key that the blob indexer generated for the video.

```json
{
    "name": "video-insights-indexer",
    "dataSourceName": "<data-source-for-insights-container>",
    "targetIndexName": "<index-that-holds-the-videos>",
    "parameters": {
        "configuration": {
            "parsingMode": "json"
        }
    },
    "fieldMappings": [
        {
            "sourceFieldName": "originalVideoName",
            "targetFieldName": "metadata_storage_name"
        },
        {
            "sourceFieldName": "originalVideoPath",
            "targetFieldName": "<key-field>",
            "mappingFunction": { "name": "base64Encode" }
        },
        {
            "sourceFieldName": "indexedVideoId",
            "targetFieldName": "indexed_video_id"
        },
        {
            "sourceFieldName": "thumbnailId",
            "targetFieldName": "indexed_video_thumbnail_id"
        }
    ]
}
```

Fields with the same name in the JSON and the index, such as `content`, `keyPhrases`, `persons`, and `locations`, are mapped automatically.