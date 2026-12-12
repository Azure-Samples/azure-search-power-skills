// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure.AI.TextAnalytics;
using System.Text.Json;
using Azure.Core;

namespace AzureCognitiveSearch.PowerSkills.Text.TextAnalyticsForHealth
{
    public sealed record HealthcareEntityResult(
        string Text,
        string Category,
        string? SubCategory,
        double ConfidenceScore,
        int Offset,
        int Length,
        string? NormalizedText,
        HealthcareAssertionResult? Assertion,
        IReadOnlyList<HealthcareDataSourceResult> DataSources);

    public sealed record HealthcareAssertionResult(string? Conditionality, string? Certainty, string? Association);

    public sealed record HealthcareDataSourceResult(string Name, string EntityId);

    public sealed record HealthcareRelationResult(string RelationType, double? ConfidenceScore, IReadOnlyList<HealthcareRelationRoleResult> Roles);

    public sealed record HealthcareRelationRoleResult(string Name, HealthcareEntityResult Entity);

    public sealed record HealthcareAnalysis(
        string Status,
        IReadOnlyList<HealthcareEntityResult> Entities,
        IReadOnlyList<HealthcareRelationResult> Relations,
        IReadOnlyList<string> Errors,
        IReadOnlyList<string> Warnings);

    public sealed class HealthcareEntityAnalyzer
    {
        private readonly TextAnalyticsClient? client;

        public HealthcareEntityAnalyzer(string? endpoint, TokenCredential credential, TextAnalyticsClientOptions? options = null)
        {
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var endpointUri) && endpointUri.Scheme == Uri.UriSchemeHttps)
            {
                client = new TextAnalyticsClient(endpointUri, credential, options ?? new TextAnalyticsClientOptions());
            }
        }

        public async Task<HealthcareAnalysis> AnalyzeAsync(string text, string language, CancellationToken cancellationToken)
        {
            if (client == null)
            {
                throw new InvalidOperationException(
                    "Set the TEXT_ANALYTICS_API_ENDPOINT app setting to the HTTPS endpoint of your Language resource, for example https://<resource>.cognitiveservices.azure.com/.");
            }

            var operation = await client.StartAnalyzeHealthcareEntitiesAsync([text], language, cancellationToken: cancellationToken);
            await operation.WaitForCompletionAsync(cancellationToken);

            var entities = new List<HealthcareEntityResult>();
            var relations = new List<HealthcareRelationResult>();
            var errors = new List<string>();
            var warnings = new List<string>();
            if (operation.Status == TextAnalyticsOperationStatus.Succeeded && operation.HasValue)
            {
                await foreach (var page in operation.Value.WithCancellation(cancellationToken))
                {
                    foreach (var document in page)
                    {
                        if (document.HasError)
                        {
                            errors.Add($"{document.Error.ErrorCode}: {document.Error.Message}");
                            continue;
                        }
                        entities.AddRange(document.Entities.Select(ToResult));
                        relations.AddRange(document.EntityRelations.Select(relation => new HealthcareRelationResult(
                            relation.RelationType.ToString(),
                            relation.ConfidenceScore,
                            relation.Roles.Select(role => new HealthcareRelationRoleResult(role.Name, ToResult(role.Entity))).ToList())));
                        warnings.AddRange(document.Warnings.Select(warning => $"{warning.WarningCode}: {warning.Message}"));
                    }
                }
            }
            else
            {
                errors.Add($"The analysis operation finished with status '{operation.Status}'.");
            }

            return new HealthcareAnalysis(operation.Status.ToString(), entities, relations, errors, warnings);
        }

        private static HealthcareEntityResult ToResult(HealthcareEntity entity) => new(
            entity.Text,
            entity.Category.ToString(),
            entity.SubCategory,
            entity.ConfidenceScore,
            entity.Offset,
            entity.Length,
            entity.NormalizedText,
            entity.Assertion == null
                ? null
                : new HealthcareAssertionResult(
                    ToWireValue(entity.Assertion.Conditionality),
                    ToWireValue(entity.Assertion.Certainty),
                    ToWireValue(entity.Assertion.Association)),
            entity.DataSources.Select(source => new HealthcareDataSourceResult(source.Name, source.EntityId)).ToList());

        // The SDK exposes assertions as .NET enums; emit the service's camelCase values instead.
        private static string? ToWireValue<T>(T? value) where T : struct, Enum
            => value.HasValue ? JsonNamingPolicy.CamelCase.ConvertName(value.Value.ToString()) : null;
    }
}
