// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    public sealed record VideoSubmission(string SourceVideoUrl, string? VideoId, DateTimeOffset CreatedOn);

    public static class VideoSubmissionToken
    {
        public const string QueryParameterName = "callbackToken";

        public static string Create()
            => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');

        public static bool TryHash(string? token, out string hash)
        {
            hash = string.Empty;
            if (token is not { Length: 43 }
                || token.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-' && character != '_'))
            {
                return false;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=");
            }
            catch (FormatException)
            {
                return false;
            }
            if (bytes.Length != 32
                || !string.Equals(
                    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
                    token,
                    StringComparison.Ordinal))
            {
                return false;
            }
            hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return true;
        }
    }

    // Subset of the Video Indexer "Get Video Index" response that this skill reads.
    public record VideoIndex(string? Id, string? Name, string? State, SummarizedInsights? SummarizedInsights, VideoIndexVideo[]? Videos);

    public record VideoIndexVideo(string? ExternalId, VideoIndexVideoInsights? Insights);

    public record VideoIndexVideoInsights(NamedItem[]? Transcript);

    public record SummarizedInsights(
        string? ThumbnailId,
        NamedItem[]? Faces,
        NamedItem[]? NamedPeople,
        NamedItem[]? Brands,
        NamedItem[]? NamedLocations,
        NamedItem[]? Keywords,
        NamedItem[]? Labels,
        NamedItem[]? Topics,
        NamedItem[]? Sentiments,
        NamedItem[]? Emotions);

    // Video Indexer uses "name" for most insights, "text" for transcript lines,
    // "sentimentKey" for sentiments, and "type" for emotions.
    public record NamedItem(string? Name, string? Text, string? SentimentKey, string? Type);

    public record SimplifiedVideoInsights(
        string Content,
        string[] KeyPhrases,
        string[] Organizations,
        string[] Persons,
        string[] Locations,
        string? IndexedVideoId,
        string? ThumbnailId,
        string? OriginalVideoPath,
        string? OriginalVideoName)
    {
        public static SimplifiedVideoInsights FromIndex(VideoIndex index)
        {
            var summary = index.SummarizedInsights;
            static IEnumerable<string> Names(IEnumerable<string?>? values)
                => (values ?? []).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!);

            return new SimplifiedVideoInsights(
                Content: string.Join(" ", Names((index.Videos ?? []).SelectMany(video => video.Insights?.Transcript ?? []).Select(line => line.Text))),
                KeyPhrases: Names(summary?.Keywords?.Select(item => item.Name))
                    .Concat(Names(summary?.Labels?.Select(item => item.Name)))
                    .Concat(Names(summary?.Topics?.Select(item => item.Name)))
                    .Concat(Names(summary?.Sentiments?.Select(item => item.SentimentKey)))
                    .Concat(Names(summary?.Emotions?.Select(item => item.Type)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                Organizations: Names(summary?.Brands?.Select(item => item.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                // Unrecognized faces are named "Unknown #1", "Unknown #2", and so on.
                Persons: Names(summary?.NamedPeople?.Select(item => item.Name))
                    .Concat(Names(summary?.Faces?.Select(item => item.Name)).Where(name => !name.StartsWith("Unknown #", StringComparison.Ordinal)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray(),
                Locations: Names(summary?.NamedLocations?.Select(item => item.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                IndexedVideoId: index.Id,
                ThumbnailId: summary?.ThumbnailId,
                OriginalVideoPath: index.Videos?.Select(video => video.ExternalId).FirstOrDefault(id => !string.IsNullOrEmpty(id)),
                OriginalVideoName: index.Name);
        }
    }
}