// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AzureCognitiveSearch.PowerSkills.Utils.GetFileExtension
{
    public class GetFileExtension(ILogger<GetFileExtension> logger)
    {
        private const string SkillName = "get-file-extension";

        [Function(SkillName)]
        public async Task<IActionResult> RunGetFileExtension(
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

            var response = WebApiSkillHelpers.ProcessRequestRecords(SkillName, records, (input, output) =>
            {
                if (input.Data?.TryGetValue("documentName", out var value) != true)
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Input data is missing 'documentName'." });
                    return output;
                }

                var name = value as string;
                // Linux doesn't treat a backslash as a path separator.
                name = string.IsNullOrWhiteSpace(name) ? string.Empty : name.Replace('\\', '/');
                output.Data["extension"] = Path.GetExtension(name);
                output.Data["fileName"] = Path.GetFileNameWithoutExtension(name);
                return output;
            });

            return new OkObjectResult(response);
        }
    }
}
