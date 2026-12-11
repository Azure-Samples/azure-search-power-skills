---
page_type: sample
languages:
- csharp
products:
- azure
- azure-cognitive-search
- azure-key-vault
- azure-storage
name: Decrypt blob file sample skill for Foundry IQ (Azure AI Search)
urlFragment: azure-decryptblob-sample
description: This custom skill downloads and decrypts a client-side-encrypted blob and returns it for indexing.
azureDeploy: https://raw.githubusercontent.com/Azure-Samples/azure-search-power-skills/main/Utils/DecryptBlobFile/azuredeploy.json
---

# DecryptBlobFile

This custom skill decrypts a client-side-encrypted file from Azure Blob Storage and returns a file reference for the [Document Extraction skill](https://learn.microsoft.com/azure/search/cognitive-search-skill-document-extraction) in Foundry IQ (Azure AI Search).

## Requirements

- .NET 10 and Azure Functions v4 isolated worker. See the [Hello World requirements](../../Template/HelloWorld/README.md#requirements) for tooling and local setup.
- A source container with blobs encrypted using [version 2.0 client-side encryption and an Azure Key Vault key](https://learn.microsoft.com/azure/storage/blobs/storage-encrypt-decrypt-blobs-key-vault). This sample requires a specific key version. If you have version 1 blobs, [re-encrypt them](https://learn.microsoft.com/azure/storage/blobs/client-side-encryption#mitigate-the-security-vulnerability-in-your-applications) before switching.
- Permission to assign Azure roles on the source container and key. The function downloads blobs and unwraps their content keys by using its system-assigned managed identity.

## Settings

Set these function app settings. For local development, set them under `Values` in `local.settings.json` and sign in with `az login`. Grant your development identity the same data permissions as the deployed function.

| Setting | Value |
|---|---|
| `BLOB_CONTAINER_URL` | HTTPS URL of the source container, for example `https://<account>.blob.core.windows.net/<container>`. Don't include a SAS token. |
| `KEY_VAULT_KEY_URL` | Exact versioned Key Vault key ID used to encrypt the blobs, for example `https://<vault>.vault.azure.net/keys/<key>/<version>`. |

## Deployment

[![Deploy to Azure](https://aka.ms/deploytoazurebutton)](https://portal.azure.com/#create/Microsoft.Template/uri/https%3A%2F%2Fraw.githubusercontent.com%2FAzure-Samples%2Fazure-search-power-skills%2Fmain%2FUtils%2FDecryptBlobFile%2Fazuredeploy.json)

1. Deploy the Flex Consumption infrastructure. The template creates host storage, but doesn't create or grant access to the source container or key.
2. Grant the function app's system-assigned identity **Storage Blob Data Reader** on the source container and **Key Vault Crypto Service Encryption User** on the key in an RBAC-enabled vault. For a vault that still uses access policies, grant the identity the `Get` and `Unwrap Key` permissions.
3. Configure both [app settings](#settings), then publish the code from this directory. Use the `functionAppName` deployment output:

   ```bash
   func azure functionapp publish <function-app-name>
   ```

4. Call `/api/decrypt-blob-file` with a function key and the sample request below. Substitute the URL of a version 2.0 encrypted blob in the configured container.

> [!IMPORTANT]
> The response contains plaintext encoded in Base64, not ciphertext. Restrict access to the function and to any index that stores the extracted content. Use a batch size of `1` and keep blobs small enough to fit in memory: the function buffers each file before returning it.

## Sample input

```json
{
    "values": [
        {
            "recordId": "record1",
            "data": {
                "blobUrl": "https://example.blob.core.windows.net/encrypted/myencryptedfile"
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
            "recordId": "record1",
            "data": {
                "decrypted_file_data": {
                    "$type": "file",
                    "data": "<base64 encoded decrypted file data>"
                }
            },
            "errors": [],
            "warnings": []
        }
    ]
}
```

## Sample skillset integration

Add a custom Web API skill to your Foundry IQ skillset. When upgrading an existing skillset, remove the `sasToken` input. The app rejects both that input and SAS tokens embedded in `blobUrl`. The function key below authenticates calls to the function, not access to Blob Storage or Key Vault.

```json
{
    "@odata.type": "#Microsoft.Skills.Custom.WebApiSkill",
    "name": "decryptblobfile",
    "description": "Downloads and decrypts a file that was encrypted in Azure Blob Storage",
    "uri": "[AzureFunctionEndpointUrl]/api/decrypt-blob-file",
    "httpHeaders": { "x-functions-key": "[FunctionKey]" },
    "httpMethod": "POST",
    "timeout": "PT30S",
    "context": "/document",
    "batchSize": 1,
    "inputs": [
        {
            "name": "blobUrl",
            "source": "/document/metadata_storage_path"
        }
    ],
    "outputs": [
        {
            "name": "decrypted_file_data",
            "targetName": "decrypted_file_data"
        }
    ]
}
```

It is suggested to follow up this custom skill with a DocumentExtractionSkill that looks like the following:

```json
{
    "@odata.type": "#Microsoft.Skills.Util.DocumentExtractionSkill",
    "parsingMode": "default",
    "dataToExtract": "contentAndMetadata",
    "context": "/document",
    "inputs": [
        {
            "name": "file_data",
            "source": "/document/decrypted_file_data"
        }
    ],
    "outputs": [
        {
            "name": "content",
            "targetName": "extracted_content"
        }
    ]
}
```

It is also suggested to add the [configuration parameter](https://docs.microsoft.com/rest/api/searchservice/create-indexer#parameters) `"dataToExtract": "storageMetadata"` to your indexer definition when running an indexer with this skill. This ensures that the indexer does not fail before the skillset is given a chance to execute, and the content and metadata that would normally be extracted with the default `dataToExtract` option `contentAndMetadata` will be extracted instead by the DocumentExtractionSkill.
