using Nibbler.Models;
using Nibbler.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nibbler
{
    public class Image
    {
        public byte[] ManifestBytes { get; private set; }
        public string ManifestDigest { get; private set; }
        public ManifestV2 Manifest { get; private set; }

        public byte[] ConfigBytes { get; private set; }
        public ImageV1 Config { get; private set; }

        private List<BuilderLayer> _layersAdded = new List<BuilderLayer>();
        public IEnumerable<BuilderLayer> LayersAdded => _layersAdded.AsReadOnly();

        public bool ManifestUpdated { get; set; }

        public static Task<Image> LoadMetadata(IContents manifestContent, Func<string, Task<IContents>> getConfig)
            => LoadMetadata(manifestContent, getConfig, null);

        internal static async Task<Image> LoadMetadata(IContents manifestContent, Func<string, Task<IContents>> getConfig,
            Action<ManifestV2> validateManifest)
        {
            return await LoadMetadata(await manifestContent.ReadBytesAsync(),
                async descriptor => await (await getConfig(descriptor.digest)).ReadBytesAsync(), validateManifest);
        }

        internal static async Task<Image> LoadMetadata(byte[] manifestBytes, Func<ManifestV2Layer, Task<byte[]>> getConfig,
            Action<ManifestV2> validateManifest = null)
        {
            var image = new Image();

            image.ManifestBytes = manifestBytes;
            image.ManifestDigest = FileHelper.Digest(image.ManifestBytes);
            image.Manifest = JsonSerializer.Deserialize(image.ManifestBytes, JsonContext.Default.ManifestV2);
            validateManifest?.Invoke(image.Manifest);
            DescriptorVerifier.Validate(image.Manifest.config.digest, image.Manifest.config.size);
            foreach (var layer in image.Manifest.layers)
                DescriptorVerifier.Validate(layer.digest, layer.size);

            image.ConfigBytes = await getConfig(image.Manifest.config);
            DescriptorVerifier.Verify(image.ConfigBytes, image.Manifest.config.digest, image.Manifest.config.size);
            image.Config = JsonSerializer.Deserialize(image.ConfigBytes, JsonContext.Default.ImageV1);

            image.ManifestUpdated = false;
            return image;
        }

        public void ConfigUpdated()
        {
            var (configBytes, configDigest) = ToBytesWithDiges(Config.ToJson());
            ConfigBytes = configBytes;
            Manifest.config.digest = configDigest;
            Manifest.config.size = configBytes.Length;

            var (manifestBytes, manifestDigest) = ToBytesWithDiges(Manifest.ToJson());
            ManifestDigest = manifestDigest;
            ManifestBytes = manifestBytes;
            ManifestUpdated = true;
        }

        public void AddLayer(BuilderLayer layer)
        {
            _layersAdded.Add(layer);

            Config.rootfs.diff_ids.Add(layer.DiffId);
            Config.history.Add(ImageV1History.Create(layer.Description, null));

            Manifest.layers.Add(new ManifestV2Layer
            {
                digest = layer.Digest,
                size = layer.Size,
            });

            ConfigUpdated();
        }

        public Image Clone()
        {
            return new Image
            {
                ManifestBytes = ManifestBytes,
                ManifestDigest = ManifestDigest,
                Manifest = Manifest.Clone(),
                ConfigBytes = ConfigBytes,
                Config = Config?.Clone(),
                ManifestUpdated = ManifestUpdated,
                _layersAdded = _layersAdded.Select(l => l.Clone()).ToList(),
            };
        }

        private (byte[], string) ToBytesWithDiges(string content)
        {
            var bytes = Encoding.UTF8.GetBytes(content);
            var digest = FileHelper.Digest(bytes);
            return (bytes, digest);
        }
    }
}
