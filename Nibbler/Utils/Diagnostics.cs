using System;
using System.Net.Http;
using System.Text.Json;

namespace Nibbler.Utils;

internal static class Diagnostics
{
    internal static string Endpoint(Uri uri) => uri?.IsAbsoluteUri == true && uri.Scheme is "http" or "https"
        ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
        : "[unknown endpoint]";

    internal static void CheckResponse(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} ({response.StatusCode})", null, response.StatusCode);
        }
    }

    internal static void ReportError(Exception error, ILogger logger)
    {
        Console.Error.WriteLine($"Error: {Error(error)}");
        logger.LogDebug(error, "exception");
    }

    private static string Error(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status} ({status})",
        HttpRequestException http => $"HTTP request failed ({http.HttpRequestError})",
        JsonException => "Invalid JSON data.",
        FormatException => "Invalid data format.",
        // A wrapper (including AggregateException) may copy inner messages into its own.
        { InnerException: not null } => $"Operation failed ({error.GetType().Name}).",
        _ => error.Message
    };
}
