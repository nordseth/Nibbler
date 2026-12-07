using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Nibbler.Models;
using Nibbler.Utils;

namespace Nibbler
{
    public class Registry
    {
        public Uri BaseUri => HttpClient.BaseAddress;
        public HttpClient HttpClient { get; }

        private readonly ILogger _logger;

        public Registry(ILogger logger, HttpClient httpClient)
        {
            HttpClient = httpClient;
            _logger = logger;
        }

        public Task<HttpContent> GetManifest(string name, string reference) =>
            GetManifest(name, reference, reference?.Contains(':') == true ? reference : null, null);

        private async Task<HttpContent> GetManifest(string name, string reference, string digest, long? size)
        {
            if (digest != null)
                DescriptorVerifier.Validate(digest, size);
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v2/{name}/manifests/{reference}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ManifestV2.MimeType));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ManifestV2.AltMimeType));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(IndexV1.MimeType));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(IndexV1.AltMimeType));

            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Diagnostics.CheckResponse(response);

            if (size.HasValue)
                await BufferDescriptor(response.Content, digest, size.Value);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            DescriptorVerifier.CheckSize(digest ?? reference, size ?? response.Content.Headers.ContentLength, bytes.LongLength);
            if (digest != null || response.Headers.Contains("Docker-Content-Digest"))
            {
                var actual = bytes.Digest();
                if (digest != null)
                    DescriptorVerifier.CheckDigest(digest, actual);
                CheckDigestHeader(response, actual);
            }

            if (response.Content.Headers.ContentType?.MediaType == IndexV1.MimeType
                || response.Content.Headers.ContentType?.MediaType == IndexV1.AltMimeType)
            {
                return await GetManifestForIndex(name, bytes);
            }
            else
            {
                return CopyMetadataContent(response.Content, bytes);
            }
        }

        private async Task<HttpContent> GetManifestForIndex(string name, byte[] bytes)
        {
            var index = JsonSerializer.Deserialize(bytes, JsonContext.Default.IndexV1);

            // prioritize linux and amd64. 
            // todo: create arguments for specifying this
            var m = index.manifests?
                .Where(m => m.mediaType == ManifestV2.MimeType || m.mediaType == ManifestV2.AltMimeType)
                .OrderByDescending(m => m.platform?.os == IndexV1Platform.DefaultOS)
                .ThenByDescending(m => m.platform?.architecture == IndexV1Platform.DefaultArch)
                .FirstOrDefault();

            if (m != null)
            {
                _logger.LogWarning($"Found Image Index, using {m.platform?.os} {m.platform?.architecture}: {m.digest}");
                DescriptorVerifier.Validate(m.digest, m.size);
                return await GetManifest(name, m.digest, m.digest, m.size);
            }
            else
            {
                _logger.LogWarning($"Found Image Index without any manifests, aborting");
                throw new Exception($"Found Image Index without any manifests, aborting");
            }
        }

        public async Task<HttpContent> GetImageConfig(string name, string digest)
        {
            using var response = await GetImageConfigResponse(name, digest);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            DescriptorVerifier.Verify(bytes, digest, response.Content.Headers.ContentLength);
            return CopyMetadataContent(response.Content, bytes);
        }

        internal async Task<byte[]> GetImageConfig(string name, string digest, long size)
        {
            using var response = await GetImageConfigResponse(name, digest);
            await BufferDescriptor(response.Content, digest, size);
            return await response.Content.ReadAsByteArrayAsync();
        }

        private async Task<HttpResponseMessage> GetImageConfigResponse(string name, string digest)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v2/{name}/blobs/{digest}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ImageV1.MimeType));

            var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            try
            {
                Diagnostics.CheckResponse(response);
            }
            catch
            {
                response.Dispose();
                throw;
            }
            return response;
        }

        private static HttpContent CopyMetadataContent(HttpContent original, byte[] bytes)
        {
            var content = new ByteArrayContent(bytes);
            foreach (var header in original.Headers)
                content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            return content;
        }

        private static async Task BufferDescriptor(HttpContent content, string digest, long size)
        {
            if (content.Headers.ContentLength is long length)
                DescriptorVerifier.CheckSize(digest, size, length);
            await content.LoadIntoBufferAsync(Math.Min(size, int.MaxValue));
        }

        public async Task<string> StartUpload(string name)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/v2/{name}/blobs/uploads/");
            var response = await HttpClient.SendAsync(request);
            Diagnostics.CheckResponse(response);
            return new Uri(response.RequestMessage?.RequestUri ?? request.RequestUri, response.Headers.Location).AbsoluteUri;
        }

        public async Task<long?> BlobExists(string name, string digest)
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"/v2/{name}/blobs/{digest}");
            using var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.IsSuccessStatusCode)
            {
                CheckDigestHeader(response, digest);
                return response.Content.Headers.Contains("Content-Length")
                    ? response.Content.Headers.ContentLength : null;
            }
            else
            {
                return null;
            }
        }

        public async Task<Stream> DownloadBlob(string name, string digest)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v2/{name}/blobs/{digest}");
            var response = await HttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Diagnostics.CheckResponse(response);
            return await response.Content.ReadAsStreamAsync();
        }

        public async Task MountBlob(string name, string digest, string fromName)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/v2/{name}/blobs/uploads/?mount={digest}&from={fromName}");
            var response = await HttpClient.SendAsync(request);
            Diagnostics.CheckResponse(response);
        }

        public async Task UploadBlob(string uploadUrl, string digest, Stream stream, long lenght)
        {
            DescriptorVerifier.Validate(digest, lenght);
            var target = new Uri(BaseUri, AddUploadQuery(uploadUrl, $"digest={digest}"));
            if (target.UserInfo.Length != 0 || (target.Scheme != Uri.UriSchemeHttps &&
                !(target.Scheme == Uri.UriSchemeHttp && target.GetLeftPart(UriPartial.Authority) == BaseUri.GetLeftPart(UriPartial.Authority))))
                throw new HttpRequestException("Upload location must use HTTPS or the configured HTTP registry origin.");

            using var request = new HttpRequestMessage(HttpMethod.Put, target);
            var content = new VerifiedBlobContent(stream, digest, lenght);
            request.Content = content;
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var response = await HttpClient.SendAsync(request);
            Diagnostics.CheckResponse(response);
            if (!content.Verified)
                throw new InvalidDataException($"Upload completed without verifying {digest}");
        }

        private static void CheckDigestHeader(HttpResponseMessage response, string digest)
        {
            if (response.Headers.TryGetValues("Docker-Content-Digest", out var values))
                foreach (var value in values)
                    DescriptorVerifier.CheckDigest(digest, value);
        }

        public async Task UploadManifest(string name, string reference, ManifestV2 manifest)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToJson()));
            await UploadManifest(name, reference, manifest.mediaType, stream);
        }

        public async Task UploadManifest(string name, string reference, string mediaType, Stream manifest)
        {
            var request = new HttpRequestMessage(HttpMethod.Put, $"/v2/{name}/manifests/{reference}");
            if (reference?.Contains(':') == true)
            {
                using var buffer = new MemoryStream();
                await manifest.CopyToAsync(buffer);
                var bytes = buffer.ToArray();
                DescriptorVerifier.Verify(bytes, reference);
                request.Content = new ByteArrayContent(bytes);
            }
            else
                request.Content = new StreamContent(manifest);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            var response = await HttpClient.SendAsync(request);
            Diagnostics.CheckResponse(response);
        }

        private string AddUploadQuery(string uploadUrl, string query)
        {
            if (uploadUrl.Contains("?"))
            {
                return $"{uploadUrl}&{query}";
            }
            else
            {
                return $"{uploadUrl}?{query}";
            }
        }
    }
}
