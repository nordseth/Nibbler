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

    internal static string Error(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status} ({status})",
        HttpRequestException http => $"HTTP request failed ({http.HttpRequestError})",
        JsonException => "Invalid JSON data.",
        _ => error.Message
    };
}
