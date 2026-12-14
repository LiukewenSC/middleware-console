using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

public class AppStateAndCatalogTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-tests-" + Guid.NewGuid().ToString("N"));

    public AppStateAndCatalogTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private RootContext Root() => new(_dir);

    [Fact]
    public void AppState_RoundTrip_And_CorruptDetection()
    {
        var root = Root();
        root.EnsureLayout();
        var state = new AppState { RootPath = _dir };
        state.Components["mysql"] = new ComponentRegistration { Version = "8.4.13", Source = "download", Verified = true };
        state.Save(root);

        var loaded = AppState.Load(root);
        Assert.False(loaded.IsCorrupt);
        Assert.Equal(_dir, loaded.RootPath);
        Assert.Equal("8.4.13", loaded.Components["mysql"].Version);
        Assert.True(loaded.Components["mysql"].Verified);

        File.WriteAllText(AppState.StateFile(root), "{ this is not json !!!");
        var corrupt = AppState.Load(root);
        Assert.True(corrupt.IsCorrupt);
        Assert.False(string.IsNullOrWhiteSpace(corrupt.CorruptReason));
    }

    [Fact]
    public void Catalog_Default_IsValid_And_MutationsRejected()
    {
        var catalog = Catalog.DefaultCatalog();
        catalog.Validate(); // 不抛即通过
        Assert.Equal(5, catalog.Components.Count);
        Assert.Contains(catalog.Components, c => c.Dependencies.Contains("erlang"));

        var missing = Catalog.DefaultCatalog();
        missing.Components[0].Sha256 = "xyz";
        Assert.ThrowsAny<Exception>(() => missing.Validate());

        var badAction = Catalog.DefaultCatalog();
        badAction.Components[0].PostInstallActions = ["run arbitrary script"];
        Assert.ThrowsAny<Exception>(() => badAction.Validate());

        var http = Catalog.DefaultCatalog();
        http.Components[0].Urls = ["http://example.com/x.zip"];
        Assert.ThrowsAny<Exception>(() => http.Validate());

        var missingUrl = Catalog.DefaultCatalog();
        missingUrl.Components[0].Urls = [];
        Assert.ThrowsAny<Exception>(() => missingUrl.Validate());
    }

    [Fact]
    public void Catalog_LoadOrSeed_WritesFile()
    {
        var root = Root();
        root.EnsureLayout();
        var loaded = Catalog.LoadOrSeed(root);
        Assert.True(File.Exists(Catalog.CatalogFile(root)));
        var reloaded = Catalog.LoadFromFile(Catalog.CatalogFile(root));
        Assert.Equal(loaded.Components.Count, reloaded.Components.Count);
    }
}
