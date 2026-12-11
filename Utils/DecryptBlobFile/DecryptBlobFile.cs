// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure;
using Azure.Identity;
using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AzureCognitiveSearch.PowerSkills.Utils.DecryptBlobFile
{
    public class DecryptBlobFile(EncryptedBlobReader reader, ILogger<DecryptBlobFile> logger)
    {
        private const string SkillName = "decrypt-blob-file";

        [Function(SkillName)]
        public async Task<IActionResult> RunDecryptBlobFile(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req)
        {
            IEnumerable<WebApiRequestRecord>? records;
            try
            {
                records = await WebApiSkillHelpers.GetRequestRecordsAsync(req);
            }
            catch (JsonException)
            {
                records = null;
            }
            if (records == null || records.Any(record => record == null))
            {
                logger.LogWarning("Invalid request record array.");
                return new BadRequestObjectResult($"{SkillName} - Invalid request record array.");
            }

            var response = await WebApiSkillHelpers.ProcessRequestRecordsAsync(SkillName, records, async (input, output) =>
            {
                if (input.Data?.ContainsKey("sasToken") == true)
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Remove 'sasToken'. This skill uses managed identity." });
                    return output;
                }

                var blobUrl = input.Data?.GetValueOrDefault("blobUrl") as string;
                try
                {
                    var content = await reader.ReadAsync(blobUrl, req.HttpContext.RequestAborted);
                    output.Data["decrypted_file_data"] = new Dictionary<string, string>
                    {
                        ["$type"] = "file",
                        ["data"] = Convert.ToBase64String(content.ToMemory().Span)
                    };
                }
                catch (ArgumentException error)
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = error.Message });
                }
                catch (InvalidDataException error)
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = error.Message });
                }
                catch (RequestFailedException error)
                {
                    logger.LogWarning("Blob download or key unwrap failed: status {Status}, error code {ErrorCode}.",
                        error.Status, error.ErrorCode);
                    output.Errors.Add(new WebApiErrorWarningContract
                    {
                        Message = $"Could not download or decrypt the blob (status {error.Status}). Check the blob, Key Vault key, and identity permissions."
                    });
                }
                catch (AuthenticationFailedException)
                {
                    logger.LogWarning("Could not authenticate to Azure Blob Storage or Key Vault.");
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Could not authenticate to Azure Blob Storage or Key Vault." });
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    logger.LogWarning("Blob decryption failed.");
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Could not decrypt the blob. Check the encrypted data and key." });
                }

                return output;
            });

            return new OkObjectResult(response);
        }
    }
}
