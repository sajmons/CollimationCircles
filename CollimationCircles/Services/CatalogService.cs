using CollimationCircles.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace CollimationCircles.Services
{
    public interface ICatalogService
    {
        /// <summary>Checks the remote manifests and downloads the catalogs that are newer than the local ones.</summary>
        /// <returns>The catalogs that were replaced by a newer version.</returns>
        Task<IReadOnlyList<CatalogKind>> UpdateAsync(CancellationToken cancellationToken = default);

        IReadOnlyList<TelescopeCatalogEntry> LoadTelescopes();

        IReadOnlyList<CameraCatalogEntry> LoadCameras();
    }

    public sealed class CatalogService(HttpClient http, string directory, Func<string, Stream?> openBundled, string baseUrl = CatalogService.DefaultBaseUrl)
        : ICatalogService
    {
        public const string DefaultBaseUrl =
            "https://raw.githubusercontent.com/sajmons/CollimationCircles/refs/heads/main/CollimationCircles/data/";

        private const string manifestFile = "latest.json";

        private static readonly NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();

        private sealed record CatalogSource(CatalogManifest Manifest, JArray Items);

        private static string Folder(CatalogKind kind) => kind == CatalogKind.Telescopes ? "telescopes" : "cameras";

        private string LocalDataPath(CatalogKind kind) => Path.Combine(directory, $"{Folder(kind)}.json");

        private string LocalManifestPath(CatalogKind kind) => Path.Combine(directory, $"{Folder(kind)}.latest.json");

        public IReadOnlyList<TelescopeCatalogEntry> LoadTelescopes() => Load<TelescopeCatalogEntry>(CatalogKind.Telescopes);

        public IReadOnlyList<CameraCatalogEntry> LoadCameras() => Load<CameraCatalogEntry>(CatalogKind.Cameras);

        private List<T> Load<T>(CatalogKind kind) where T : CatalogEntry
        {
            var source = SelectSource(kind);

            if (source is null)
            {
                return [];
            }

            var entries = new List<T>();

            foreach (var item in source.Items)
            {
                try
                {
                    var entry = item.ToObject<T>();

                    if (entry is not null && !string.IsNullOrWhiteSpace(entry.Model))
                    {
                        entries.Add(entry);
                    }
                }
                catch (JsonException exc)
                {
                    logger.Warn(exc, $"Skipping invalid {Folder(kind)} catalog record");
                }
            }

            return entries;
        }

        // The downloaded copy wins unless the catalog shipped with a newer app version is more recent.
        private CatalogSource? SelectSource(CatalogKind kind)
        {
            var local = ReadLocal(kind);
            var bundled = ReadBundled(kind);

            if (local is null)
            {
                return bundled;
            }

            return bundled is not null && bundled.Manifest.Version > local.Manifest.Version ? bundled : local;
        }

        private CatalogSource? ReadLocal(CatalogKind kind)
        {
            try
            {
                if (!File.Exists(LocalDataPath(kind)))
                {
                    return null;
                }

                var manifest = File.Exists(LocalManifestPath(kind))
                    ? ParseManifest(File.ReadAllText(LocalManifestPath(kind)))
                    : null;

                var items = ParseItems(File.ReadAllText(LocalDataPath(kind)), kind);

                return items is null ? null : new CatalogSource(manifest ?? new CatalogManifest(), items);
            }
            catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.Warn(exc, $"Unable to read local {Folder(kind)} catalog");
                return null;
            }
        }

        private CatalogSource? ReadBundled(CatalogKind kind)
        {
            try
            {
                var manifest = ParseManifest(ReadBundledText($"{Folder(kind)}/{manifestFile}"));

                if (manifest is null)
                {
                    return null;
                }

                var items = ParseItems(ReadBundledText($"{Folder(kind)}/{manifest.Url}"), kind);

                return items is null ? null : new CatalogSource(manifest, items);
            }
            catch (Exception exc) when (exc is IOException or JsonException or ArgumentException)
            {
                logger.Warn(exc, $"Unable to read bundled {Folder(kind)} catalog");
                return null;
            }
        }

        private string? ReadBundledText(string relativePath)
        {
            using var stream = openBundled(relativePath);

            if (stream is null)
            {
                return null;
            }

            using var reader = new StreamReader(stream);

            return reader.ReadToEnd();
        }

        public async Task<IReadOnlyList<CatalogKind>> UpdateAsync(CancellationToken cancellationToken = default)
        {
            var updated = new List<CatalogKind>();

            foreach (var kind in Enum.GetValues<CatalogKind>())
            {
                if (await TryUpdateAsync(kind, cancellationToken))
                {
                    updated.Add(kind);
                }
            }

            return updated;
        }

        private async Task<bool> TryUpdateAsync(CatalogKind kind, CancellationToken cancellationToken)
        {
            try
            {
                var manifestUri = new Uri(new Uri(baseUrl), $"{Folder(kind)}/{manifestFile}");

                var remote = ParseManifest(await http.GetStringAsync(manifestUri, cancellationToken));

                if (remote is null)
                {
                    logger.Warn($"Remote {Folder(kind)} manifest is invalid");
                    return false;
                }

                var current = SelectSource(kind)?.Manifest.Version ?? 0;

                if (remote.Version <= current)
                {
                    logger.Info($"The {Folder(kind)} catalog is up to date (version {current})");
                    return false;
                }

                var dataUri = new Uri(manifestUri, remote.Url);

                // The manifest may only point to files hosted next to it.
                if (dataUri.Scheme != manifestUri.Scheme || dataUri.Host != manifestUri.Host)
                {
                    logger.Warn($"Ignoring {Folder(kind)} catalog update, the data file is hosted elsewhere");
                    return false;
                }

                var json = await http.GetStringAsync(dataUri, cancellationToken);

                if (ParseItems(json, kind) is null)
                {
                    logger.Warn($"Downloaded {Folder(kind)} catalog is invalid and was ignored");
                    return false;
                }

                Directory.CreateDirectory(directory);
                WriteAtomically(LocalDataPath(kind), json);
                WriteAtomically(LocalManifestPath(kind), JsonConvert.SerializeObject(remote, Formatting.Indented));

                logger.Info($"Updated {Folder(kind)} catalog from version {current} to {remote.Version}");

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exc)
            {
                logger.Warn(exc, $"Unable to update the {Folder(kind)} catalog, using the existing copy");
                return false;
            }
        }

        private static void WriteAtomically(string path, string content)
        {
            var temp = path + ".tmp";

            File.WriteAllText(temp, content, new System.Text.UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }

        private static CatalogManifest? ParseManifest(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var manifest = JsonConvert.DeserializeObject<CatalogManifest>(json);

            return manifest is { Version: > 0 } && !string.IsNullOrWhiteSpace(manifest.Url) ? manifest : null;
        }

        private static JArray? ParseItems(string? json, CatalogKind kind)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var items = JObject.Parse(json)[Folder(kind)] as JArray;

            return items is { Count: > 0 } ? items : null;
        }

        public static Stream? OpenBundledAsset(string relativePath)
        {
            var uri = new Uri($"avares://CollimationCircles/data/{relativePath}");

            return Avalonia.Platform.AssetLoader.Exists(uri) ? Avalonia.Platform.AssetLoader.Open(uri) : null;
        }
    }
}
