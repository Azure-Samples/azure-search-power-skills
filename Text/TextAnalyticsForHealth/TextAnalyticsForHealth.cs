// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Globalization;
using Azure;
using Azure.Identity;
using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace AzureCognitiveSearch.PowerSkills.Text.TextAnalyticsForHealth
{
    public class TextAnalyticsForHealth(HealthcareEntityAnalyzer analyzer, ILogger<TextAnalyticsForHealth> logger)
    {
        private const string SkillName = "TextAnalyticsForHealth";
        private const int MaxTimeoutSeconds = 230;
        private const int TimeoutBufferSeconds = 5;
        public const int MaxTextElements = 125_000;

        [Function(SkillName)]
        public async Task<IActionResult> Run(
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

            // Return before the skillset's own timeout so that completed records aren't lost.
            if (!int.TryParse(req.Headers["timeout"].ToString(), out var timeoutSeconds))
            {
                timeoutSeconds = MaxTimeoutSeconds;
            }
            timeoutSeconds = Math.Clamp(timeoutSeconds - TimeoutBufferSeconds, 1, MaxTimeoutSeconds - TimeoutBufferSeconds);

            var defaultLanguage = req.Headers["defaultLanguageCode"].ToString();
            if (string.IsNullOrWhiteSpace(defaultLanguage))
            {
                defaultLanguage = "en";
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(req.HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            var outputs = await Task.WhenAll(records.Select(record => ProcessRecordAsync(record, defaultLanguage, timeout.Token)));
            var response = new WebApiSkillResponse();
            response.Values.AddRange(outputs);
            return new OkObjectResult(response);
        }

        private async Task<WebApiResponseRecord> ProcessRecordAsync(WebApiRequestRecord input, string defaultLanguage, CancellationToken cancellationToken)
        {
            var output = new WebApiResponseRecord { RecordId = input.RecordId };
            var text = input.Data?.GetValueOrDefault("text") as string;
            if (string.IsNullOrWhiteSpace(text))
            {
                output.Errors.Add(new WebApiErrorWarningContract { Message = "Input 'text' is required." });
                return output;
            }
            var language = input.Data?.GetValueOrDefault("languageCode") as string;
            if (string.IsNullOrWhiteSpace(language))
            {
                language = defaultLanguage;
            }

            var textInfo = new StringInfo(text);
            if (textInfo.LengthInTextElements > MaxTextElements)
            {
                output.Warnings.Add(new WebApiErrorWarningContract
                {
                    Message = $"The text was longer than {MaxTextElements} text elements and was truncated."
                });
                text = textInfo.SubstringByTextElements(0, MaxTextElements);
            }

            try
            {
                var analysis = await analyzer.AnalyzeAsync(text, language, cancellationToken);
                output.Data["status"] = analysis.Status;
                output.Data["entities"] = analysis.Entities;
                output.Data["relations"] = analysis.Relations;
                output.Errors.AddRange(analysis.Errors.Select(message => new WebApiErrorWarningContract { Message = message }));
                output.Warnings.AddRange(analysis.Warnings.Select(message => new WebApiErrorWarningContract { Message = message }));
            }
            catch (OperationCanceledException)
            {
                output.Errors.Add(new WebApiErrorWarningContract { Message = "The analysis didn't finish before the timeout." });
            }
            catch (InvalidOperationException error)
            {
                output.Errors.Add(new WebApiErrorWarningContract { Message = error.Message });
            }
            catch (RequestFailedException error)
            {
                logger.LogWarning("Text Analytics for health failed: status {Status}, error code {ErrorCode}.", error.Status, error.ErrorCode);
                output.Errors.Add(new WebApiErrorWarningContract
                {
                    Message = $"Text Analytics for health failed (status {error.Status}, error code {error.ErrorCode}). Check the endpoint and the identity's role assignment."
                });
            }
            catch (AuthenticationFailedException)
            {
                logger.LogWarning("Could not authenticate to the Language resource.");
                output.Errors.Add(new WebApiErrorWarningContract { Message = "Could not authenticate to the Language resource." });
            }
            catch (Exception error)
            {
                // Records are analyzed in parallel, so one unexpected failure mustn't fail the whole batch.
                logger.LogError(error, "Unexpected error while analyzing record {RecordId}.", input.RecordId);
                output.Errors.Add(new WebApiErrorWarningContract { Message = "Unexpected error while analyzing the text." });
            }

            return output;
        }
    }
}
