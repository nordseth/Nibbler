using Nibbler.Models;
using Nibbler.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Nibbler
{
    /// <summary>
    /// A folder as destination for a image
    /// Same format as FileImageSource
    ///   manifest.json
    ///   sha265_[digest] (blob)
    ///   
    /// Will always try to add all layers, if folder exists it will fail
    /// </summary>
    public class FileImageDestination : IImageDestination
    {
        public const string ManifestFileName = "manifest.json";

        private readonly string _path;
        private readonly IEnumerable<BuilderLayer> _addedLayers;
        private readonly ILogger _logger;
        private bool _folderChecked;

        public FileImageDestination(string path, IEnumerable<BuilderLayer> addedLayers, ILogger logger)
        {
            _path = Path.GetFullPath(path);
            _addedLayers = addedLayers;
            _logger = logger;
        }

        public Task<bool> CheckConfigExists(ManifestV2 manifest)
        {
            return Task.FromResult(false);
        }

        public Task<IEnumerable<ManifestV2Layer>> FindMissingLayers(ManifestV2 manifest)
        {
            LocalImageFiles.ValidateManifest(manifest);
            var missingLayers = new List<ManifestV2Layer>();
            foreach (var layer in manifest.layers)
            {
                var added = _addedLayers.FirstOrDefault(x => x.Digest.Equals(layer.digest));
                if (added != null)
                    DescriptorVerifier.CheckSize(layer.digest, layer.size, added.Size);
                else
                {
                    missingLayers.Add(layer);
                }
            }

            return Task.FromResult(missingLayers.AsEnumerable());
        }

        public async Task PushManifest(string mediaType, Func<Stream> manifestStream)
        {
            CheckFolder();
            using (var stream = manifestStream())
            using (var manifestFile = File.Open(LocalImageFiles.ManifestPath(_path), FileMode.CreateNew))
            {
                await stream.CopyToAsync(manifestFile);
            }

            _logger.LogDebug($"Wrote {ManifestFileName}");
        }

        public async Task PushConfig(ManifestV2Layer config, Func<Stream> configStream)
        {
            var digest = config?.digest;
            FileHelper.ValidateFileDigest(digest);
            CheckFolder();
            using (var stream = configStream())
            {
                await WriteBlob(stream, config.digest, config.size);
            }

            _logger.LogDebug($"Wrote image config {config.digest}");
        }

        public async Task CopyLayers(IImageSource imageSource, IEnumerable<ManifestV2Layer> missingLayers)
        {
            var layers = missingLayers.ToArray();
            foreach (var layer in layers)
                FileHelper.ValidateFileDigest(layer?.digest);
            CheckFolder();

            foreach (var layer in layers)
            {
                using (var stream = await imageSource.GetBlob(layer.digest))
                {
                    await WriteBlob(stream, layer.digest, layer.size);
                }

                _logger.LogDebug($"Downloaded layer {layer.digest}, {layer.size} bytes.");
            }
        }

        public async Task PushLayers(Func<string, Stream> layerStream)
        {
            var layers = _addedLayers.ToArray();
            foreach (var layer in layers)
                FileHelper.ValidateFileDigest(layer?.Digest);
            CheckFolder();

            foreach (var layer in layers)
            {
                using (var stream = layerStream($"{layer.Name}.tar.gz"))
                {
                    await WriteBlob(stream, layer.Digest, layer.Size);
                }

                _logger.LogDebug($"Wrote layer {layer.Digest}");
            }
        }

        private async Task WriteBlob(Stream stream, string digest, long size)
        {
            DescriptorVerifier.Validate(digest, size);
            string path = LocalImageFiles.BlobPath(_path, digest);
            var file = File.Open(path, FileMode.CreateNew);
            try
            {
                using (file)
                    await DescriptorVerifier.CopyAsync(stream, file, digest, size);
            }
            catch
            {
                File.Delete(LocalImageFiles.BlobPath(_path, digest));
                throw;
            }
        }

        private void CheckFolder()
        {
            LocalImageFiles.CheckPath(_path);
            if (!_folderChecked)
            {
                if (Directory.Exists(_path))
                {
                    throw new Exception($"error {_path} already exists!");
                }

                Directory.CreateDirectory(_path);
                _logger.LogDebug($"Created folder {_path}");
                _folderChecked = true;
            }
        }
    }
}
