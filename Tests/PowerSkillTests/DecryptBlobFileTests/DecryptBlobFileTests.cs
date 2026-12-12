// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using AzureCognitiveSearch.PowerSkills.Utils.DecryptBlobFile;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using DecryptBlobSkill = AzureCognitiveSearch.PowerSkills.Utils.DecryptBlobFile.DecryptBlobFile;

namespace AzureCognitiveSearch.PowerSkills.Tests.DecryptBlobFileTests
{
    [TestClass]
    public class DecryptBlobFileTests
    {
        private const string ContainerUrl = "https://example.blob.core.windows.net/encrypted";
        private const string KeyId = "https://example.vault.azure.net/keys/document-key/version";

        [TestMethod]
        public async Task ReturnsFileReferenceFromVersion2BlobAndPinsDownloadToEtag()
        {
            var blob = new TestBlob(EncryptionMetadata("2.0", KeyId));
            var container = new TestContainer(blob);
            var skill = CreateSkill(container);
            var result = await Helpers.QueryFunction(Helpers.BuildPayload(new
            {
                blobUrl = ContainerUrl + "/folder/sample%20file.txt"
            }), skill.RunDecryptBlobFile);

            Assert.AreEqual("folder/sample file.txt", container.RequestedBlobName);
            Assert.AreEqual(TestBlob.CheckedVersion, blob.DownloadIfMatch);
            Helpers.AssertJsonEquals(
                """{"values":[{"recordId":"1","data":{"decrypted_file_data":{"$type":"file","data":"aGVsbG8="}},"errors":[],"warnings":[]}]}""",
                JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        [TestMethod]
        [DataRow("1.0", KeyId, "version 2.0")]
        [DataRow("2.0", KeyId + "-other", "configured Key Vault key")]
        public async Task RejectsLegacyEncryptionAndUnexpectedKeysBeforeDownload(string protocol, string keyId, string expectedMessage)
        {
            var blob = new TestBlob(EncryptionMetadata(protocol, keyId));
            var skill = CreateSkill(new TestContainer(blob));
            var result = await Helpers.QueryFunction(Helpers.BuildPayload(new { blobUrl = ContainerUrl + "/file.txt" }),
                skill.RunDecryptBlobFile);

            StringAssert.Contains(result.Values.Single().Errors.Single().Message, expectedMessage);
            Assert.IsNull(blob.DownloadIfMatch);
        }

        [TestMethod]
        [DataRow("https://example.blob.core.windows.net/other/file.txt")]
        [DataRow("https://other.blob.core.windows.net/encrypted/file.txt")]
        [DataRow(ContainerUrl + "/file.txt?sig=example")]
        public async Task RejectsUrlsOutsideTheConfiguredContainerAndUrlsWithSas(string blobUrl)
        {
            var container = new TestContainer(new TestBlob(EncryptionMetadata("2.0", KeyId)));
            var result = await Helpers.QueryFunction(Helpers.BuildPayload(new { blobUrl }),
                CreateSkill(container).RunDecryptBlobFile);

            Assert.HasCount(1, result.Values.Single().Errors);
            Assert.IsNull(container.RequestedBlobName);
        }

        [TestMethod]
        public async Task RejectsLegacySasTokenInput()
        {
            var container = new TestContainer(new TestBlob(EncryptionMetadata("2.0", KeyId)));
            var result = await Helpers.QueryFunction(Helpers.BuildPayload(new
            {
                blobUrl = ContainerUrl + "/file.txt",
                sasToken = "example"
            }), CreateSkill(container).RunDecryptBlobFile);

            StringAssert.Contains(result.Values.Single().Errors.Single().Message, "Remove 'sasToken'");
            Assert.IsNull(container.RequestedBlobName);
        }

        private static DecryptBlobSkill CreateSkill(BlobContainerClient container) =>
            new(new EncryptedBlobReader(container, KeyId), NullLogger<DecryptBlobSkill>.Instance);

        private static string EncryptionMetadata(string protocol, string keyId) => JsonSerializer.Serialize(new
        {
            EncryptionAgent = new { Protocol = protocol },
            WrappedContentKey = new { KeyId = keyId }
        });

        private sealed class TestContainer(TestBlob blob) : BlobContainerClient(new Uri(ContainerUrl))
        {
            public string RequestedBlobName { get; private set; }

            public override BlobClient GetBlobClient(string blobName)
            {
                RequestedBlobName = blobName;
                return blob;
            }
        }

        private sealed class TestBlob(string encryptionMetadata) : BlobClient
        {
            public static readonly ETag CheckedVersion = new("\"version-1\"");
            public ETag? DownloadIfMatch { get; private set; }

            public override Task<Response<BlobProperties>> GetPropertiesAsync(
                BlobRequestConditions conditions = null, CancellationToken cancellationToken = default)
            {
                var properties = BlobsModelFactory.BlobProperties(eTag: CheckedVersion,
                    metadata: new Dictionary<string, string> { ["encryptiondata"] = encryptionMetadata });
                return Task.FromResult(Response.FromValue(properties, null));
            }

            public override Task<Response<BlobDownloadResult>> DownloadContentAsync(
                BlobDownloadOptions options, CancellationToken cancellationToken = default)
            {
                DownloadIfMatch = options.Conditions.IfMatch;
                var result = BlobsModelFactory.BlobDownloadResult(BinaryData.FromString("hello"));
                return Task.FromResult(Response.FromValue(result, null));
            }
        }
    }
}
