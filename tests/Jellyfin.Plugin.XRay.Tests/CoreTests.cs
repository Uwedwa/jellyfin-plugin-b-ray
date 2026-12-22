using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.XRay.Configuration;
using Jellyfin.Plugin.XRay.Models;
using Jellyfin.Plugin.XRay.Services;
using Xunit;

namespace Jellyfin.Plugin.XRay.Tests;

public sealed class SidecarStoreTests : IDisposable
{
    private readonly string _tempDir;

    public SidecarStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "bray_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
        }
        catch { }
    }

    [Fact]
    public async Task SaveScene_MergesFaceAndMusicFields_AcrossConcurrentUpdates()
    {
        var store = new SidecarStore(maxMemoryCacheItems: 5);
        var path = Path.Combine(_tempDir, "movie.xray.json");

        await store.SaveSceneByPathAsync("k1", "Movie", path, new XRaySceneEntry
        {
            BucketSeconds = 10,
            FaceChecked = true,
            Actors = new List<XRayActor> { new() { Id = "a1", Name = "Actor One" } },
            MusicChecked = false
        }, "json", CancellationToken.None, flushToDisk: false);

        await store.SaveSceneByPathAsync("k1", "Movie", path, new XRaySceneEntry
        {
            BucketSeconds = 10,
            FaceChecked = false,
            Actors = new List<XRayActor>(),
            MusicChecked = true,
            Music = new XRayMusic { Title = "Theme Song", Artist = "Composer" }
        }, "json", CancellationToken.None, flushToDisk: true);

        var loaded = await store.LoadByPathAsync("k1", "Movie", path, "json", CancellationToken.None);
        var scene = Assert.Single(loaded.Scenes);
        Assert.True(scene.FaceChecked);
        Assert.Single(scene.Actors);
        Assert.Equal("Actor One", scene.Actors[0].Name);
        Assert.True(scene.MusicChecked);
        Assert.NotNull(scene.Music);
        Assert.Equal("Theme Song", scene.Music!.Title);
    }

    [Fact]
    public async Task LruEviction_FlushesDirtyRecordToDisk()
    {
        var store = new SidecarStore(maxMemoryCacheItems: 2);
        var p1 = Path.Combine(_tempDir, "one.xray.json");
        var p2 = Path.Combine(_tempDir, "two.xray.json");
        var p3 = Path.Combine(_tempDir, "three.xray.json");

        await store.SaveSceneByPathAsync("1", "One", p1, new XRaySceneEntry
        {
            BucketSeconds = 5,
            FaceChecked = true
        }, "json", CancellationToken.None, flushToDisk: false);
        Assert.False(File.Exists(p1));
        Assert.True(store.IsDirty("1"));

        await store.LoadByPathAsync("2", "Two", p2, "json", CancellationToken.None);
        // Loading 3rd item exceeds capacity (2), evicting LRU item "1" and flushing it to disk
        await store.LoadByPathAsync("3", "Three", p3, "json", CancellationToken.None);

        Assert.True(File.Exists(p1));
        var buckets = await store.GetExistingBucketsByPathAsync("1", p1, CancellationToken.None);
        Assert.Contains(5, buckets);
    }
}

public sealed class WorkerPoolTests
{
    private sealed class DummyFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public void CircuitBreaker_OpensAfterTwoFailures_AndClosesOnSuccess()
    {
        var pool = new WorkerPool(new DummyFactory());
        var node = new WorkerNodeConfig
        {
            Id = "n1",
            Name = "Test Node",
            Url = "https://worker.example.com",
            Workers = 2,
            Role = "all"
        };

        var rt = pool.GetOrUpdateRuntime(node);
        Assert.False(pool.IsCircuitOpen(rt, DateTime.UtcNow.Ticks));

        pool.RecordFailure(rt, new InvalidOperationException("boom 1"));
        Assert.False(pool.IsCircuitOpen(rt, DateTime.UtcNow.Ticks));

        pool.RecordFailure(rt, new InvalidOperationException("boom 2"));
        Assert.True(pool.IsCircuitOpen(rt, DateTime.UtcNow.Ticks));

        pool.RecordSuccess(rt);
        Assert.False(pool.IsCircuitOpen(rt, DateTime.UtcNow.Ticks));
    }

    [Theory]
    [InlineData("http://192.168.1.50:8790", true)]
    [InlineData("http://10.0.0.2:8790", true)]
    [InlineData("http://127.0.0.1:8790", false)]
    [InlineData("http://[::1]:8790", false)]
    [InlineData("http://localhost:8790", false)]
    [InlineData("https://192.168.1.50:8790", false)]
    [InlineData("https://worker.example.com", false)]
    public void IsUnencryptedRemoteUrl_DetectsPlainHttpRemoteOnly(string url, bool expected)
    {
        Assert.Equal(expected, WorkerPool.IsUnencryptedRemoteUrl(url));
    }

    [Fact]
    public void GetPreScanConcurrency_ReservesOneSlotForLive_WhenSharedNodeHasMultipleWorkers()
    {
        var cfg = new PluginConfiguration
        {
            EnableLocalNode = true,
            LocalNodeUrl = "http://127.0.0.1:8790",
            LocalNodeWorkers = 4,
            LocalNodeRole = "all"
        };
        Assert.Equal(3, WorkerPool.GetPreScanConcurrency(cfg));
    }
}

public sealed class PortraitCacheSsrfTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("192.0.2.1", true)]
    [InlineData("198.18.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("13.225.4.1", false)]
    public void IsBlockedIpAddress_BlocksPrivateLoopbackAndCgnat(string ipStr, bool expectedBlocked)
    {
        var ip = IPAddress.Parse(ipStr);
        Assert.Equal(expectedBlocked, PortraitCache.IsBlockedIpAddress(ip));
    }
}

public sealed class BuiltInWebInjectionFilterTests
{
    [Fact]
    public void InjectClientScript_InsertsTagOnceBeforeClosingBody()
    {
        var html = "<html><body><div>Hello</div></body></html>";
        var once = BuiltInWebInjectionFilter.InjectClientScript(html);
        Assert.Contains(BuiltInWebInjectionFilter.ClientScriptTag + "</body>", once);

        var twice = BuiltInWebInjectionFilter.InjectClientScript(once);
        Assert.Equal(once, twice);
    }

    [Theory]
    [InlineData("/", true)]
    [InlineData("/web", true)]
    [InlineData("/web/", true)]
    [InlineData("/web/index.html", true)]
    [InlineData("/web/main.js", false)]
    [InlineData("/XRay/Analyze", false)]
    public void IsTargetWebIndexPath_MatchesOnlyWebIndex(string path, bool expected)
    {
        Assert.Equal(expected, BuiltInWebInjectionFilter.IsTargetWebIndexPath(path));
    }
}
