// Copyright (c) Microsoft. All rights reserved.  
// Licensed under the MIT License. See LICENSE file in the project root for full license information.  

using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AzureCognitiveSearch.PowerSkills.Text.Distinct
{
    public class Distinct(Thesaurus thesaurus, ILogger<Distinct> logger)
    {
        private const string SkillName = "distinct";

        [Function(SkillName)]
        public async Task<IActionResult> RunDistinct(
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
                if (input.Data?.TryGetValue("words", out var value) != true
                    || value is not JArray words || words.Any(word => word.Type != JTokenType.String))
                {
                    output.Errors.Add(new WebApiErrorWarningContract
                    {
                        Message = "Input data must contain a 'words' array of strings."
                    });
                    return output;
                }

                output.Data["distinct"] = thesaurus.Dedupe(words.Select(word => (string)word!));
                return output;
            });

            return new OkObjectResult(response);
        }
    }
}
