using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Nibbler.Utils
{
    public static class ImageHelper
    {
        public static string GetImageName(string image)
        {
            var tmpUri = new Uri($"https://{image}");
            var path = tmpUri.PathAndQuery;
            if (path.StartsWith("/"))
            {
                path = path.Substring(1);
            }

            int end = path.IndexOfAny([':', '@']);
            return end < 0 ? path : path[..end];
        }

        public static string GetImageReference(string image)
        {
            var tmpUri = new Uri($"https://{image}");
            var path = tmpUri.PathAndQuery;
            int pin = path.IndexOf('@');
            if (pin >= 0)
            {
                string digest = path[(pin + 1)..];
                DescriptorVerifier.Validate(digest);
                return digest;
            }
            int tag = path.IndexOf(':');
            return tag < 0 ? null : path[(tag + 1)..];
        }

        public static string GetRegistryName(string image)
        {
            var imageUri = new Uri($"https://{image}");
            return imageUri.Authority;
        }

        public static Uri GetRegistryBaseUrl(string image, bool insecure)
        {
            return new Uri($"{(insecure ? "http" : "https")}://{GetRegistryName(image)}");
        }
    }
}
