// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure.Core;
using Azure.Security.KeyVault.Keys.Cryptography;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AzureCognitiveSearch.PowerSkills.Utils.DecryptBlobFile
{
    public class EncryptedBlobReader(BlobContainerClient container, string keyId)
    {
        internal static EncryptedBlobReader Create(string? containerUrl, string? keyUrl, TokenCredential credential)
        {
            if (!TryParseHttpsUrl(containerUrl, out var containerUri)
                || containerUri.AbsolutePath.TrimEnd('/').Split('/').Length != 2
                || string.IsNullOrEmpty(new BlobUriBuilder(containerUri).BlobContainerName))
            {
                throw new InvalidOperationException("Set BLOB_CONTAINER_URL to the HTTPS URL of the source container.");
            }

            if (!TryParseHttpsUrl(keyUrl, out var keyUri) || keyUri.Segments.Length != 4
                || keyUri.Segments[1] != "keys/" || keyUri.AbsolutePath.EndsWith('/'))
            {
                throw new InvalidOperationException("Set KEY_VAULT_KEY_URL to the versioned HTTPS key identifier.");
            }

            var options = new SpecializedBlobClientOptions
            {
                ClientSideEncryption = new ClientSideEncryptionOptions(ClientSideEncryptionVersion.V2_0)
                {
                    KeyResolver = new KeyResolver(credential)
                }
            };

            return new EncryptedBlobReader(new BlobContainerClient(containerUri, credential, options), keyUrl!);
        }

        public async Task<BinaryData> ReadAsync(string? blobUrl, CancellationToken cancellationToken)
        {
            if (!TryParseHttpsUrl(blobUrl, out var blobUri)
                || !string.Equals(blobUri.IdnHost, container.Uri.IdnHost, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Supply an HTTPS blob URL in the configured container, without a SAS or other query parameters.");
            }

            var target = new BlobUriBuilder(blobUri);
            if (target.BlobContainerName != container.Name || string.IsNullOrEmpty(target.BlobName))
            {
                throw new ArgumentException("Supply a blob URL in the configured container.");
            }

            var blob = container.GetBlobClient(target.BlobName);
            var properties = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
            if (!properties.Metadata.TryGetValue("encryptiondata", out var encryptionData))
            {
                throw new InvalidDataException("The blob must use version 2.0 client-side encryption.");
            }

            JObject metadata;
            try
            {
                metadata = JObject.Parse(encryptionData, new JsonLoadSettings
                {
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                });
            }
            catch (JsonException)
            {
                throw new InvalidDataException("The blob has invalid client-side encryption metadata.");
            }

            static void RejectAmbiguousProperties(JToken token)
            {
                if (token is JObject obj && obj.Properties()
                    .GroupBy(property => property.Name, StringComparer.InvariantCultureIgnoreCase)
                    .Any(group => group.Skip(1).Any()))
                {
                    throw new InvalidDataException("The blob has ambiguous client-side encryption metadata.");
                }
                foreach (var child in token.Children())
                {
                    RejectAmbiguousProperties(child);
                }
            }
            RejectAmbiguousProperties(metadata);

            if (metadata.SelectToken("EncryptionAgent.Protocol") is not JValue { Value: "2.0" })
            {
                throw new InvalidDataException("The blob must use version 2.0 client-side encryption.");
            }
            if (metadata.SelectToken("WrappedContentKey.KeyId") is not JValue { Value: string metadataKeyId }
                || metadataKeyId != keyId)
            {
                throw new InvalidDataException("The blob must be encrypted with the configured Key Vault key version.");
            }

            // Pin the download to the blob whose encryption metadata was just checked.
            var download = await blob.DownloadContentAsync(new BlobDownloadOptions
            {
                Conditions = new BlobRequestConditions { IfMatch = properties.ETag }
            }, cancellationToken);
            return download.Value.Content;
        }

        private static bool TryParseHttpsUrl(string? value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
            Uri.TryCreate(value, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);
    }
}
