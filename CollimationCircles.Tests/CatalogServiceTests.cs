using CollimationCircles.Models;
using CollimationCircles.Services;
using CollimationCircles.ViewModels;
using Newtonsoft.Json;
using System.Net;
using System.Net.Http;
using System.Text;

namespace CollimationCircles.Tests;

[Collection("Avalonia application")]
public sealed class CatalogServiceTests : IDisposable
{
    private const string BaseUrl = "https://catalog.test/data/";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "cc-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> requests = [];

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string Manifest(int version, string url) => JsonConvert.SerializeObject(new { version, url });

    private static string Telescopes(params (string Model, double Aperture, double Focal)[] items) =>
        JsonConvert.SerializeObject(new
        {
            telescopes = items.Select(i => new { brand = "Acme", model = i.Model, apertureMm = i.Aperture, focalLengthMm = i.Focal })
        });

    private static string Cameras(params (string Model, double Pixel)[] items) =>
        JsonConvert.SerializeObject(new
        {
            cameras = items.Select(i => new { brand = "Acme", model = i.Model, pixelSizeUm = i.Pixel })
        });

    private static Func<string, Stream?> Bundled(Dictionary<string, string> files) =>
        path => files.TryGetValue(path, out var text) ? new MemoryStream(Encoding.UTF8.GetBytes(text)) : null;

    private Dictionary<string, string> BundledFiles(int telescopeVersion = 1, int cameraVersion = 1) => new()
    {
        ["telescopes/latest.json"] = Manifest(telescopeVersion, "telescopes.json"),
        ["telescopes/telescopes.json"] = Telescopes(("Bundled 100", 100, 500)),
        ["cameras/latest.json"] = Manifest(cameraVersion, "cameras.json"),
        ["cameras/cameras.json"] = Cameras(("Bundled Cam", 3.75)),
    };

    private CatalogService Create(Func<Uri, HttpResponseMessage> respond, Dictionary<string, string>? bundled = null) =>
        new(new HttpClient(new StubHandler(uri =>
        {
            requests.Add(uri.AbsolutePath);
            return respond(uri);
        })), directory, Bundled(bundled ?? BundledFiles()), BaseUrl);

    private static HttpResponseMessage Ok(string content) => new(HttpStatusCode.OK) { Content = new StringContent(content) };

    [Fact]
    public async Task Update_NewerRemoteVersion_DownloadsNextToStateAndLoadsIt()
    {
        var service = Create(uri => uri.AbsolutePath switch
        {
            "/data/telescopes/latest.json" => Ok(Manifest(2, "telescopes.json")),
            "/data/telescopes/telescopes.json" => Ok(Telescopes(("Remote 200", 200, 1000), ("Remote 150", 150, 750))),
            "/data/cameras/latest.json" => Ok(Manifest(1, "cameras.json")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var updated = await service.UpdateAsync();

        Assert.Equal([CatalogKind.Telescopes], updated);
        Assert.True(File.Exists(Path.Combine(directory, "telescopes.json")));
        Assert.True(File.Exists(Path.Combine(directory, "telescopes.latest.json")));
        Assert.False(File.Exists(Path.Combine(directory, "cameras.json")));
        Assert.Equal(["Remote 200", "Remote 150"], service.LoadTelescopes().Select(t => t.Model).ToArray());
        Assert.Equal(1000, service.LoadTelescopes()[0].FocalLengthMm);
    }

    [Fact]
    public async Task Update_SecondRunWithSameRemoteVersion_DoesNotDownloadAgain()
    {
        var remote = (string path) => path switch
        {
            "/data/telescopes/latest.json" => Ok(Manifest(2, "telescopes.json")),
            "/data/telescopes/telescopes.json" => Ok(Telescopes(("Remote 200", 200, 1000))),
            "/data/cameras/latest.json" => Ok(Manifest(1, "cameras.json")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
        var service = Create(uri => remote(uri.AbsolutePath));

        await service.UpdateAsync();
        requests.Clear();
        var second = await service.UpdateAsync();

        Assert.Empty(second);
        Assert.DoesNotContain("/data/telescopes/telescopes.json", requests);
    }

    [Fact]
    public async Task Update_RemoteNotNewerThanBundled_DownloadsNothing()
    {
        var service = Create(uri => uri.AbsolutePath.EndsWith("latest.json")
            ? Ok(Manifest(1, "x.json"))
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var updated = await service.UpdateAsync();

        Assert.Empty(updated);
        Assert.False(Directory.Exists(directory));
        Assert.Equal("Bundled 100", service.LoadTelescopes().Single().Model);
        Assert.Equal(3.75, service.LoadCameras().Single().PixelSizeUm);
    }

    [Fact]
    public async Task Update_InvalidDownload_KeepsTheExistingCatalog()
    {
        var service = Create(uri => uri.AbsolutePath switch
        {
            "/data/telescopes/latest.json" => Ok(Manifest(5, "telescopes.json")),
            "/data/telescopes/telescopes.json" => Ok("<html>not json</html>"),
            "/data/cameras/latest.json" => Ok(Manifest(5, "cameras.json")),
            "/data/cameras/cameras.json" => Ok("""{"cameras":[]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var updated = await service.UpdateAsync();

        Assert.Empty(updated);
        Assert.False(File.Exists(Path.Combine(directory, "telescopes.json")));
        Assert.False(File.Exists(Path.Combine(directory, "cameras.json")));
        Assert.Equal("Bundled 100", service.LoadTelescopes().Single().Model);
    }

    [Fact]
    public async Task Update_Offline_FailsSilentlyAndKeepsTheBundledCatalog()
    {
        var service = Create(_ => throw new HttpRequestException("offline"));

        var updated = await service.UpdateAsync();

        Assert.Empty(updated);
        Assert.Equal("Bundled 100", service.LoadTelescopes().Single().Model);
    }

    [Fact]
    public async Task Update_DataFileOnAnotherHost_IsRejected()
    {
        var service = Create(uri => uri.AbsolutePath switch
        {
            "/data/telescopes/latest.json" => Ok(Manifest(3, "https://evil.test/telescopes.json")),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });

        var updated = await service.UpdateAsync();

        Assert.Empty(updated);
        Assert.DoesNotContain(requests, path => path == "/telescopes.json");
    }

    [Fact]
    public void Load_NewerBundledCatalogWinsOverStaleDownloadedCopy()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "telescopes.json"), Telescopes(("Stale", 80, 400)));
        File.WriteAllText(Path.Combine(directory, "telescopes.latest.json"), Manifest(1, "telescopes.json"));

        var service = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound), BundledFiles(telescopeVersion: 2));

        Assert.Equal("Bundled 100", service.LoadTelescopes().Single().Model);
    }

    [Fact]
    public void Load_DownloadedCatalogWinsWhenItIsNotOlderThanTheBundledOne()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "telescopes.json"), Telescopes(("Downloaded", 80, 400)));
        File.WriteAllText(Path.Combine(directory, "telescopes.latest.json"), Manifest(1, "telescopes.json"));

        var service = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Equal("Downloaded", service.LoadTelescopes().Single().Model);
    }

    [Fact]
    public void Load_WithoutAnyCatalog_ReturnsEmptyLists()
    {
        var service = Create(_ => new HttpResponseMessage(HttpStatusCode.NotFound), []);

        Assert.Empty(service.LoadTelescopes());
        Assert.Empty(service.LoadCameras());
    }

    [Fact]
    public async Task ShippedCatalogs_AreEmbeddedAndParse()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var service = new CatalogService(new HttpClient(), directory, CatalogService.OpenBundledAsset, BaseUrl);

            var telescopes = service.LoadTelescopes();
            var cameras = service.LoadCameras();

            Assert.True(telescopes.Count > 200);
            Assert.All(telescopes, t => Assert.True(t.ApertureMm > 0 && t.FocalLengthMm > 0, t.DisplayName));
            Assert.True(cameras.Count > 50);
            Assert.All(cameras, c => Assert.True(c.PixelSizeUm > 0, c.DisplayName));
            Assert.Contains(cameras, c => c.DisplayName.Contains("IMX477") && c.PixelSizeUm == 1.55);
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("sky 200", true)]
    [InlineData("EXPLORER", true)]
    [InlineData("200p sky", true)]
    [InlineData("celestron", false)]
    public void Search_RequiresEveryWordToOccurInTheName(string search, bool expected)
    {
        Assert.Equal(expected, CatalogSearch.Matches(search, "Sky-Watcher Explorer 200P"));
    }

    [Fact]
    public async Task SelectingCatalogTelescope_FillsApertureAndFocalLengthOnly_WhenProvided()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = new SettingsViewModel { CameraPixelSizeUm = 2.5, TelescopeFocalLengthMm = 700 };

            settings.SelectedCatalogTelescope = new TelescopeCatalogEntry { Brand = "Acme", Model = "Z", ApertureMm = 200, FocalLengthMm = 0 };

            Assert.Equal(200, settings.TelescopeApertureMm);
            Assert.Equal(700, settings.TelescopeFocalLengthMm);
            Assert.Equal(2.5, settings.CameraPixelSizeUm);

            settings.SelectedCatalogTelescope = new TelescopeCatalogEntry { Brand = "Acme", Model = "Y", ApertureMm = 150, FocalLengthMm = 750 };

            Assert.Equal((150, 750), (settings.TelescopeApertureMm, settings.TelescopeFocalLengthMm));
        }, CancellationToken.None);
    }

    [Fact]
    public async Task SelectingCatalogCamera_FillsPixelSize()
    {
        _ = ProfileCompatibilityTests.ServicesConfigured.Value;
        await ProfileCompatibilityTests.Session.Dispatch(() =>
        {
            var settings = new SettingsViewModel { TelescopeApertureMm = 100 };

            settings.SelectedCatalogCamera = new CameraCatalogEntry { Brand = "Acme", Model = "Cam", PixelSizeUm = 1.55 };

            Assert.Equal(1.55, settings.CameraPixelSizeUm);
            Assert.Equal(100, settings.TelescopeApertureMm);
        }, CancellationToken.None);
    }

    private sealed class StubHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }
}
