// Copyright (c) Microsoft. All rights reserved.  
// Licensed under the MIT License. See LICENSE file in the project root for full license information.  

using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AzureCognitiveSearch.PowerSkills.Template.HelloWorld
{
    public class HelloWorld(ILogger<HelloWorld> logger)
    {
        private const string SkillName = "hello-world";

        [Function(SkillName)]
        public async Task<IActionResult> RunHelloWorld(
            [HttpTrigger(AuthorizationLevel.Function, "post", Route = null)] HttpRequest req)
        {
            logger.LogInformation("Hello World Custom Skill: C# HTTP trigger function processed a request.");

            IEnumerable<WebApiRequestRecord>? requestRecords;
            try
            {
                requestRecords = await WebApiSkillHelpers.GetRequestRecordsAsync(req);
            }
            catch (JsonException)
            {
                requestRecords = null;
            }
            if (requestRecords == null || requestRecords.Any(record => record == null))
            {
                logger.LogWarning("Invalid request record array.");
                return new BadRequestObjectResult($"{SkillName} - Invalid request record array.");
            }

            WebApiSkillResponse response = WebApiSkillHelpers.ProcessRequestRecords(SkillName, requestRecords,
                (inRecord, outRecord) =>
                {
                    var name = inRecord.Data["name"] as string;
                    outRecord.Data["greeting"] = $"Hello, {name}";
                    return outRecord;
                });

            return new OkObjectResult(response);
        }
    }
}