using System.Net;
using NonSteamLauncher.Sync;
using NonSteamLauncher.Sync.Steam;
using Xunit;

namespace NonSteamLauncher.Tests;

public sealed class ArtworkPolicyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("nsl-policy-");
    private readonly InstalledGame _game = new() { Title = "Example", AppId = 42, LaunchUri = @"C:\Games\Example.exe" };
    private readonly SteamShortcut _shortcut = new() { AppName = "Example", AppId = 42, Icon = "original" };
    private const string Url = "https://example.invalid/art.png";
    private static readonly byte[] Image = Enumerable.Repeat((byte)123, 128).ToArray();
    private string Grid => Path.Combine(_root.FullName, "grid");
    private string LocalPath => Path.Combine(_root.FullName, "host.json");
    private string ExternalPath => Path.Combine(_root.FullName, "standalone.json");

    private sealed class Transport(Func<CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken token)
        {
            Count++;
            return respond(token);
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(Send(request, token));
    }

    private GameArtworkSelection Selection(ArtworkPieceType piece = ArtworkPieceType.Poster, string extension = ".png")
    {
        var selection = new GameArtworkSelection { Game = _game, AppId = 42 };
        selection.SelectedPieces[piece] = new ArtworkCandidate(piece, Url, Url, extension, 0, 0, 0, null, null, "fixture");
        return selection;
    }

    private static HttpResponseMessage Ok() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(Image) };
    private static string Forbidden() => throw new InvalidOperationException("Unexpected external profile access.");

    [Fact]
    public void ExternalAccessDisabled_SkipsAllFallbacksEvenWithoutCustomPath()
    {
        Assert.Null(AppSettings.Load(null, false, Forbidden, Forbidden, Forbidden).SteamGridDbApiKey);
        Assert.Null(AppSettings.Load(LocalPath, false, Forbidden, Forbidden, Forbidden).SteamGridDbApiKey);
        File.WriteAllText(LocalPath, "{malformed");
        Assert.Null(AppSettings.Load(LocalPath, false, Forbidden, Forbidden, Forbidden).SteamGridDbApiKey);
        new AppSettings { SteamGridDbApiKey = "host", DownloadArtwork = false }.Save(LocalPath);
        var settings = AppSettings.Load(LocalPath, false, Forbidden, Forbidden, Forbidden);
        Assert.Equal("host", settings.SteamGridDbApiKey);
        Assert.False(settings.DownloadArtwork);
    }

    [Fact]
    public void ExplicitOptIn_RecoversKeyOnlyAndPrefersHost()
    {
        new AppSettings { SteamGridDbApiKey = "legacy", Language = "en", DownloadArtwork = false }.Save(ExternalPath);
        var settings = AppSettings.Load(LocalPath, true, () => ExternalPath, Forbidden, Forbidden);
        Assert.Equal("legacy", settings.SteamGridDbApiKey);
        Assert.Equal("es", settings.Language);
        Assert.True(settings.DownloadArtwork);
        Assert.False(File.Exists(LocalPath));
        new AppSettings { SteamGridDbApiKey = "host" }.Save(LocalPath);
        Assert.Equal("host", AppSettings.Load(LocalPath, true, Forbidden, Forbidden, Forbidden).SteamGridDbApiKey);
    }

    [Fact]
    public void Standalone_DefaultProfileThenEnvironmentThenBoilr()
    {
        Assert.True(new Options().AllowExternalSettings);
        Assert.Equal("env", AppSettings.Load(null, true, () => ExternalPath, () => " env ", Forbidden).SteamGridDbApiKey);
        Assert.Equal("boilr", AppSettings.Load(null, true, () => ExternalPath, () => " ", () => "boilr").SteamGridDbApiKey);
        new AppSettings { SteamGridDbApiKey = "saved", DownloadArtwork = false }.Save(ExternalPath);
        Assert.Equal("saved", AppSettings.Load(null, true, () => ExternalPath, Forbidden, Forbidden).SteamGridDbApiKey);
    }

    [Fact]
    public void DisabledArtworkHasNoNetworkOrFilesystemSideEffects()
    {
        var handler = new Transport(_ => Ok());
        using var client = new HttpClient(handler);
        var service = new SteamArtworkService(new Logger(false), client, () => false);
        Assert.Null(service.DownloadImageBytes(Url));
        Assert.False(service.FetchArtworkOptionsForGame(_game, 42, "key", Grid).HasAnyOptions);
        Assert.Equal(0, service.EnsureArtworkForShortcut(Grid, _shortcut, _game, "key").ImagesDownloadedCount);
        Assert.Equal(0, service.ApplySelectedArtworkForShortcut(Grid, _shortcut, _game, Selection()).ImagesDownloadedCount);
        Assert.Equal(0, handler.Count);
        Assert.False(Directory.Exists(Grid));
        Assert.Equal("original", _shortcut.Icon);
    }

    [Fact]
    public void RevocationDuringRequest_DiscardsResponseAndStopsFallbacks()
    {
        bool allowed = true;
        var handler = new Transport(_ => { allowed = false; return Ok(); });
        using var client = new HttpClient(handler);
        var service = new SteamArtworkService(new Logger(false), client, () => allowed);
        Assert.Equal(0, service.EnsureArtworkForShortcut(Grid, _shortcut, _game, "key").ImagesDownloadedCount);
        Assert.Equal(1, handler.Count);
        Assert.Empty(Directory.EnumerateFiles(Grid));
        Assert.Null(service.DownloadImageBytes(Url));
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public void InFlightCancellation_ReachesTransportAndDoesNotReplaceOldImage()
    {
        using var session = new CancellationTokenSource();
        bool cancelled = false;
        var handler = new Transport(token =>
        {
            session.Cancel();
            cancelled = token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
            return Ok();
        });
        using var client = new HttpClient(handler);
        var service = new SteamArtworkService(new Logger(false), client, cancellationToken: session.Token);
        Directory.CreateDirectory(Grid);
        var old = Path.Combine(Grid, "42p.jpg");
        File.WriteAllText(old, "old");
        var selection = Selection();
        selection.SelectedPieces[ArtworkPieceType.Icon] = Selection(ArtworkPieceType.Icon).SelectedPieces[ArtworkPieceType.Icon];
        var result = service.ApplySelectedArtworkForShortcut(Grid, _shortcut, _game, selection);
        Assert.True(cancelled);
        Assert.Equal(1, handler.Count);
        Assert.Equal(0, result.ImagesDownloadedCount);
        Assert.Equal("old", File.ReadAllText(old));
        Assert.Equal("original", _shortcut.Icon);
        Assert.Single(Directory.EnumerateFiles(Grid));
    }

    [Theory]
    [InlineData(ArtworkPieceType.Poster, "42p", ".PNG", ".jpg", ".png")]
    [InlineData(ArtworkPieceType.Wide, "42", ".jpeg", ".png", ".jpg")]
    [InlineData(ArtworkPieceType.Hero, "42_hero", ".jpg", ".jpeg", ".jpg")]
    [InlineData(ArtworkPieceType.Icon, "42_icon", ".ico", ".png", ".ico")]
    public void ReplacementKeepsNewImageAndDeletesOnlyObsoleteVariants(
        ArtworkPieceType piece, string stem, string requested, string oldExt, string expected)
    {
        using var client = new HttpClient(new Transport(_ => Ok()));
        var service = new SteamArtworkService(new Logger(false), client);
        Directory.CreateDirectory(Grid);
        var old = Path.Combine(Grid, stem + oldExt);
        var target = Path.Combine(Grid, stem + expected);
        File.WriteAllText(old, "obsolete");
        File.WriteAllText(target, "previous");
        File.WriteAllText(Path.Combine(Grid, "99.png"), "other");
        var result = service.ApplySelectedArtworkForShortcut(Grid, _shortcut, _game, Selection(piece, requested));
        Assert.Equal(1, result.ImagesDownloadedCount);
        Assert.Equal(Image, File.ReadAllBytes(target));
        Assert.False(File.Exists(old));
        Assert.Equal("other", File.ReadAllText(Path.Combine(Grid, "99.png")));
        Assert.Equal(2, Directory.GetFiles(Grid).Length);
        if (piece == ArtworkPieceType.Icon) Assert.Equal(target, _shortcut.Icon);
    }

    [Fact]
    public void FailedReplacementPreservesPreviousVariantAndCleansStagingFile()
    {
        using var client = new HttpClient(new Transport(_ => Ok()));
        var service = new SteamArtworkService(new Logger(false), client);
        Directory.CreateDirectory(Path.Combine(Grid, "42p.png"));
        var old = Path.Combine(Grid, "42p.jpg");
        File.WriteAllText(old, "keep");
        var result = service.ApplySelectedArtworkForShortcut(Grid, _shortcut, _game, Selection());
        Assert.Equal(0, result.ImagesDownloadedCount);
        Assert.Equal("keep", File.ReadAllText(old));
        Assert.Single(Directory.EnumerateFiles(Grid));
    }

    [Fact]
    public void SkipArtworkPreventsExplicitSelectionsFromWritingShortcutsOrImages()
    {
        var vdf = Path.Combine(_root.FullName, "userdata", "12", "config", "shortcuts.vdf");
        ShortcutsVdfStore.Save(vdf, [_shortcut], null);
        var before = File.ReadAllBytes(vdf);
        var handler = new Transport(_ => Ok());
        using var client = new HttpClient(handler);
        var logger = new Logger(false);
        var sync = new SteamSyncService(new GameDetector([]), new SteamLocator(activeProfile: () => 12),
            logger, new SteamArtworkService(logger, client));
        var options = new Options { SteamPath = _root.FullName, AllowExternalSettings = false, SkipArtwork = true };
        var result = sync.ApplyArtworkSelections(options, [Selection(ArtworkPieceType.Icon)]);
        Assert.Equal(0, result.ArtworkImagesDownloadedCount);
        Assert.Equal(0, handler.Count);
        Assert.Equal(before, File.ReadAllBytes(vdf));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
