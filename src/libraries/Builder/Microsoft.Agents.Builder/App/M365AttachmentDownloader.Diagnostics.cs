// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Agents.Builder.Errors;
using Microsoft.Agents.Builder.Properties;
using Microsoft.Agents.Core.Errors;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Microsoft.Agents.Builder.App
{
    public partial class M365AttachmentDownloader
    {
        private enum DownloadKind { Generic, BotFile, Graph, InlineImage, AgenticInlineImage }

        private void LogFileFailure(AgentErrorDefinition error, string errorName, params object[] arguments)
            => _logger.LogWarning(new EventId(error.code, errorName), "{Message}", FormatDiagnostic(error.description, arguments));

        private static string FormatDiagnostic(string template, params object[] arguments)
            => string.Format(CultureInfo.CurrentCulture, template, arguments);

        private void LogDownloadFailure(HttpResponseMessage response, Uri downloadUri, bool hasBearerToken, DownloadKind kind)
        {
            bool unauthorized = response.StatusCode == HttpStatusCode.Unauthorized;
            bool forbidden = response.StatusCode == HttpStatusCode.Forbidden;
            bool inline = kind == DownloadKind.InlineImage || kind == DownloadKind.AgenticInlineImage;
            string actor = kind == DownloadKind.AgenticInlineImage ? Resources.FileActorAgenticUser : Resources.FileActorApp;
            int status = (int)response.StatusCode;

            if (kind == DownloadKind.Graph && (unauthorized || forbidden))
            {
                LogFileFailure(ErrorHelper.FileAccessException, nameof(ErrorHelper.FileAccessException),
                    unauthorized ? Resources.FileGraphTokenRejected : Resources.FileGraphAccessDenied);
            }
            else if (inline && (unauthorized || forbidden))
            {
                LogFileFailure(ErrorHelper.InlineImageAccessException, nameof(ErrorHelper.InlineImageAccessException),
                    FormatDiagnostic(unauthorized ? Resources.InlineImageTokenRejected : Resources.InlineImageAccessDenied, actor));
            }
            else if (inline && response.StatusCode == HttpStatusCode.UnsupportedMediaType)
            {
                LogFileFailure(ErrorHelper.InlineImageTransformationException, nameof(ErrorHelper.InlineImageTransformationException));
            }
            else if (kind == DownloadKind.BotFile && (unauthorized || forbidden))
            {
                // Expiry is untrusted diagnostic evidence only; it never gates the download request.
                bool? expired = IsDownloadUrlExpired(downloadUri);
                if (expired == true || (expired == null && !hasBearerToken))
                {
                    LogFileFailure(ErrorHelper.FileUrlExpiredException, nameof(ErrorHelper.FileUrlExpiredException));
                }
                else
                {
                    LogFileFailure(ErrorHelper.FileAccessException, nameof(ErrorHelper.FileAccessException),
                        FormatDiagnostic(Resources.FileSharePointAccessDenied, status,
                            expired == false ? Resources.FileUrlFresh : Resources.FileUrlExpiryUnknown));
                }
            }
            else if (kind == DownloadKind.Graph || inline)
            {
                LogFileFailure(ErrorHelper.HttpRequestException, nameof(ErrorHelper.HttpRequestException),
                    kind == DownloadKind.Graph
                        ? FormatDiagnostic(Resources.FileGraphHttpFailure, status)
                        : FormatDiagnostic(Resources.InlineImageHttpFailure, actor, status));
            }
            else
            {
                string message;
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    message = FormatDiagnostic(Resources.FileDownloadNotFound, status);
                }
                else if (status == 429 || (response.StatusCode == HttpStatusCode.ServiceUnavailable && response.Headers.RetryAfter != null))
                {
                    var retryAfter = response.Headers.RetryAfter;
                    string guidance = retryAfter?.Delta is TimeSpan delay
                        ? FormatDiagnostic(Resources.FileRetryAfterSeconds, delay.TotalSeconds.ToString(CultureInfo.InvariantCulture))
                        : retryAfter?.Date is DateTimeOffset date
                            ? FormatDiagnostic(Resources.FileRetryAfter, date.ToString("r", CultureInfo.InvariantCulture))
                            : Resources.FileRetryLater;
                    message = FormatDiagnostic(Resources.FileDownloadThrottled, status, guidance);
                }
                else
                {
                    message = FormatDiagnostic(Resources.FileDownloadFailed, status);
                }
                LogFileFailure(ErrorHelper.FileDownloadException, nameof(ErrorHelper.FileDownloadException), message);
            }
        }

        private static bool? IsDownloadUrlExpired(Uri uri)
        {
            // Bound parsing of attacker-controlled grants, including JSON depth.
            const int maxGrantLength = 16 * 1024;
            if (uri.Query.Length > maxGrantLength)
            {
                return null;
            }

            foreach (string parameter in uri.Query.TrimStart('?').Split('&'))
            {
                int separator = parameter.IndexOf('=');
                string key = separator < 0 ? parameter : parameter.Substring(0, separator);
                if (!string.Equals(Uri.UnescapeDataString(key.Replace('+', ' ')), "tempauth", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string grant = separator < 0 ? string.Empty
                    : Uri.UnescapeDataString(parameter.Substring(separator + 1).Replace('+', ' '));
                foreach (string segment in grant.Split('.'))
                {
                    string payload = segment.Replace(' ', '+').Replace('-', '+').Replace('_', '/');
                    payload = payload.PadRight(payload.Length + ((4 - payload.Length % 4) % 4), '=');
                    try
                    {
                        using var document = JsonDocument.Parse(Convert.FromBase64String(payload), new JsonDocumentOptions { MaxDepth = 8 });
                        if (document.RootElement.ValueKind != JsonValueKind.Object
                            || !document.RootElement.TryGetProperty("exp", out var exp))
                        {
                            continue;
                        }

                        double seconds;
                        if (exp.ValueKind == JsonValueKind.Number && exp.TryGetDouble(out seconds))
                        {
                            return !double.IsNaN(seconds) && !double.IsInfinity(seconds)
                                ? seconds * 1000 <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : null;
                        }
                        if (exp.ValueKind == JsonValueKind.String)
                        {
                            string value = exp.GetString();
                            if (value.Length > 0 && value.All(character => character >= '0' && character <= '9')
                                && double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                                && !double.IsInfinity(seconds))
                            {
                                return seconds * 1000 <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            }
                        }
                        return null;
                    }
                    catch (FormatException)
                    {
                    }
                    catch (JsonException)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                        return null;
                    }
                }
                return null;
            }
            return null;
        }
    }
}
