using System.Text;
using Wea.App;
using Wea.Core;
using Wea.MqttBus;

int checks = 0;
void Check(bool value, string name)
{
    checks++;
    if (!value) throw new InvalidOperationException("FAIL " + name);
    Console.WriteLine("PASS " + name);
}

var now = new MutableTimeProvider(DateTimeOffset.Parse("2026-12-05T00:00:00Z"));
var deviceA = Guid.NewGuid();
var deviceB = Guid.NewGuid();
const string transport = "adb-transport-a";
var identities = Identities(deviceA, transport);
var partialMetadata = new Dictionary<string, AppMetadata>(StringComparer.Ordinal)
{
    ["com.example.good"] = Metadata("Good app", true),
    ["com.example.no-launcher"] = Metadata("No launcher", false)
};
var partialProvider = new DelegateProvider((_, _, _) => throw new AppMetadataPartialFailureException(
    partialMetadata, AppMetadataFailure.Offline, failedBatchCount: 1, successfulBatchCount: 1, new IOException("offline after first batch")));
var cache = new AppMetadataCache(now, TimeSpan.FromHours(1));
using (var coordinator = new AppMetadataCoordinator(partialProvider, cache))
{
    var loaded = await coordinator.LoadAsync(identities, transport,
        new[] { "com.example.good", "com.example.no-launcher", "com.example.missing" }, CancellationToken.None);
    Check(loaded is not null && loaded.HasPartialFailure && loaded.FailedBatchCount == 1 && loaded.Failure == AppMetadataFailure.Offline,
        "partial batch error is reported without discarding completed batches");
    Check(loaded!.Metadata.ContainsKey("com.example.good") && loaded.Metadata["com.example.no-launcher"].HasLauncher == false,
        "successful metadata and explicit non-launchable result survive partial failure");
    Check(loaded.MissingMetadataCount == 1 && loaded.Labels["com.example.missing"] == "com.example.missing",
        "unreturned package remains unknown with package-name fallback");
    Check(AppVisibility.Show("com.example.missing", null, hideSystem: false) &&
          AppVisibility.Show("com.example.missing", null, hideSystem: true) &&
          !AppVisibility.Show("com.example.no-launcher", loaded.Metadata["com.example.no-launcher"], hideSystem: false),
        "unknown entries stay visible under filters while explicit non-launchable entries are filtered");
    Check(!AppVisibility.Show("org.wea.companion", null, hideSystem: false) &&
          !AppVisibility.Show("org.wea.companion.mqttdebug", null, hideSystem: false),
        "normal app catalog hides both release and debug companion packages");
}

var cached = cache.Get(deviceA, new[] { "com.example.good", "com.example.no-launcher" });
Check(cached?.Count == 2 && cached["com.example.good"].Label == "Good app",
    "completed partial results are merged into the confirmed device cache");

var emptyProvider = new DelegateProvider((_, _, _) => throw new InvalidOperationException("empty directory must not query metadata"));
using (var coordinator = new AppMetadataCoordinator(emptyProvider, new AppMetadataCache(now)))
{
    var empty = await coordinator.LoadAsync(identities, transport, Array.Empty<string>(), CancellationToken.None);
    Check(empty is not null && empty.Metadata.Count == 0 && empty.Labels.Count == 0 && empty.Failure == AppMetadataFailure.None && !empty.ProviderQueried,
        "a genuinely empty installed-package list is a successful empty result");
}

var expiringCache = new AppMetadataCache(now, TimeSpan.FromMinutes(5));
expiringCache.Put(deviceA, new Dictionary<string, AppMetadata> { ["com.example.cached"] = Metadata("Cached label", true) });
now.Advance(TimeSpan.FromMinutes(6));
var offlineProvider = new DelegateProvider((_, _, _) => throw new IOException("broker unavailable"));
using (var coordinator = new AppMetadataCoordinator(offlineProvider, expiringCache))
{
    var offline = await coordinator.LoadAsync(identities, transport, new[] { "com.example.cached" }, CancellationToken.None);
    Check(offline is not null && offline.Failure == AppMetadataFailure.Offline && offline.IsOffline && offline.HasStaleCache && offline.UsedCache,
        "offline lookup reports an expired cache instead of presenting it as current");
    Check(offline!.Metadata["com.example.cached"].Label == "Cached label" && offline.MissingMetadataCount == 0,
        "expired device-specific cache remains available as a labeled fallback");
}

var isolationCache = new AppMetadataCache(now);
isolationCache.Put(deviceA, new Dictionary<string, AppMetadata> { ["com.example.shared-name"] = Metadata("Device A", true) });
var isolationProvider = new DelegateProvider((_, _, _) => throw new IOException("offline"));
var identitiesB = Identities(deviceB, "adb-transport-b");
using (var coordinator = new AppMetadataCoordinator(isolationProvider, isolationCache))
{
    var resultB = await coordinator.LoadAsync(identitiesB, "adb-transport-b", new[] { "com.example.shared-name" }, CancellationToken.None);
    Check(!resultB!.Metadata.ContainsKey("com.example.shared-name") && resultB.Labels["com.example.shared-name"] == "com.example.shared-name",
        "device B never receives device A metadata when offline");
}
Check(isolationCache.Get(deviceA, new[] { "com.example.shared-name" })!["com.example.shared-name"].Label == "Device A" &&
      (isolationCache.Get(deviceB, new[] { "com.example.shared-name" })?.Count ?? 0) == 0,
    "cache entries remain isolated by logical device");

var falseResponse = CatalogMessage("""{"type":"app-catalog-response","version":1,"apps":[{"package":"com.example.hidden","label":"Hidden","system":false,"hasLauncher":false,"iconPngBase64":null}]}""");
var falseCatalog = MqttAppCatalogProtocol.ReadResponse(falseResponse, new[] { "com.example.hidden" });
Check(falseCatalog.Metadata["com.example.hidden"].HasLauncher == false,
    "MQTT protocol preserves explicit non-launchable classification");

var unknownResponse = CatalogMessage("""{"type":"app-catalog-response","version":1,"apps":[{"package":"com.example.unknown","label":"Unknown","system":false,"hasLauncher":null,"iconPngBase64":null}]}""");
var unknownCatalog = MqttAppCatalogProtocol.ReadResponse(unknownResponse, new[] { "com.example.unknown" });
Check(unknownCatalog.Metadata["com.example.unknown"].HasLauncher is null && AppVisibility.Show("com.example.unknown", unknownCatalog.Metadata["com.example.unknown"], false),
    "MQTT protocol preserves unknown launch classification for package fallback");

bool omitted = false;
var omittedCatalog = MqttAppCatalogProtocol.ReadResponse(CatalogMessage("""{"type":"app-catalog-response","version":1,"apps":[]}"""), new[] { "com.example.omitted" });
omitted = omittedCatalog.Metadata.Count == 0;
Check(omitted, "a requested package omitted by Android remains unreturned rather than classified as non-launchable");

bool serviceError = false;
try { MqttAppCatalogProtocol.ReadResponse(CatalogMessage("""{"type":"app-catalog-error","version":1,"code":"metadata-unavailable"}"""), new[] { "com.example.error" }); }
catch (AppMetadataProtocolException) { serviceError = true; }
Check(serviceError, "Android catalog service errors remain distinguishable from an empty response");

var candidateResponse = MqttAppCatalogProtocol.ReadLaunchableCandidatesResponse(CatalogMessage("""{"type":"app-catalog-response","version":1,"apps":[{"package":"com.example.launcher","label":"Launcher","system":true,"hasLauncher":true}]}"""));
Check(candidateResponse.Packages.SequenceEqual(new[] { "com.example.launcher" }) &&
      candidateResponse.Metadata["com.example.launcher"].Label == "Launcher" &&
      candidateResponse.Metadata["com.example.launcher"].IconPng is null,
    "lightweight launcher candidate response includes a name without an icon payload");
bool invalidCandidate = false;
try { MqttAppCatalogProtocol.ReadLaunchableCandidatesResponse(CatalogMessage("""{"type":"app-catalog-response","version":1,"apps":[{"package":"com.example.not-launchable","system":false,"hasLauncher":false}]}""")); }
catch (AppMetadataProtocolException) { invalidCandidate = true; }
Check(invalidCandidate, "candidate protocol rejects entries without confirmed launcher classification");

var catalogPackages = new[] { "com.example.launcher" };
var catalogProvider = new DelegateProvider(
    (_, packages, _) => Task.FromResult<IDictionary<string, AppMetadata>>(packages.ToDictionary(package => package, _ => Metadata("Launcher", true), StringComparer.Ordinal)),
    (_, _) => Task.FromResult(new AppCatalog(catalogPackages, new Dictionary<string, AppMetadata> { [catalogPackages[0]] = Metadata("launcher", true) })));
using (var coordinator = new AppMetadataCoordinator(catalogProvider, new AppMetadataCache(now)))
{
    var catalog = await coordinator.LoadCatalogAsync(identities, transport, CancellationToken.None);
    Check(catalog is { IsAvailable: true, IsCached: false } && catalog.Packages.SequenceEqual(catalogPackages),
        "fresh authoritative candidate catalog becomes the normal application list");
    Check(catalog!.Metadata[catalogPackages[0]].HasLauncher == true && catalog.MetadataResult?.ProviderQueried == true,
        "candidate metadata is enriched through the existing package batches");
}

var candidateCache = new AppMetadataCache(now);
candidateCache.PutCandidateCatalog(deviceA, Array.Empty<string>());
var offlineCatalogProvider = new DelegateProvider((_, _, _) => throw new IOException("offline"));
using (var coordinator = new AppMetadataCoordinator(offlineCatalogProvider, candidateCache))
{
    var cachedEmpty = await coordinator.LoadCatalogAsync(identities, transport, CancellationToken.None);
    Check(cachedEmpty is { IsAvailable: true, IsCached: true, Packages.Count: 0 },
        "a cached empty launcher catalog remains distinct from missing or failed catalog data");
    var resultB = await coordinator.LoadCatalogAsync(identitiesB, "adb-transport-b", CancellationToken.None);
    Check(resultB is { IsAvailable: false, Packages.Count: 0 },
        "an offline device without its own candidate snapshot has no ADB all-package fallback");
}

var namedCandidateCache = new AppMetadataCache(now);
namedCandidateCache.PutCandidateCatalog(deviceA, new[] { "com.example.launcher" },
    new Dictionary<string, AppMetadata> { ["com.example.launcher"] = Metadata("Cached launcher", true) });
using (var coordinator = new AppMetadataCoordinator(offlineCatalogProvider, namedCandidateCache))
{
    var cachedCatalog = await coordinator.LoadCatalogAsync(identities, transport, CancellationToken.None);
    Check(cachedCatalog is { IsAvailable: true, IsCached: true } &&
          cachedCatalog.Metadata["com.example.launcher"].Label == "Cached launcher" &&
          cachedCatalog.Metadata["com.example.launcher"].HasLauncher == true,
        "cached launcher candidate retains its name and safe start classification when offline");
}

var invalidCandidateProvider = new DelegateProvider((_, _, _) => throw new IOException("metadata is not requested"),
    (_, _) => Task.FromResult(new AppCatalog(new[] { "com.example.unclassified" },
        new Dictionary<string, AppMetadata> { ["com.example.unclassified"] = Metadata("Unknown", false) })));
using (var coordinator = new AppMetadataCoordinator(invalidCandidateProvider, new AppMetadataCache(now)))
{
    var invalid = await coordinator.LoadCatalogAsync(identities, transport, CancellationToken.None);
    Check(invalid is { IsAvailable: false, Failure: AppMetadataFailure.Protocol },
        "candidate catalog rejects non-launchable classifications rather than importing ADB packages");
}

var appearancePath = Path.Combine(Path.GetTempPath(), "wea-app-appearance-test-" + Guid.NewGuid().ToString("N"));
try
{
    var owner = Guid.NewGuid();
    var other = Guid.NewGuid();
    const string package = "org.example.demo";
    var icon = new byte[32]; icon[0] = 137;
    var disk = new AppAppearanceStore(appearancePath);
    disk.Save(owner, new Dictionary<string, AppMetadata>
    {
        [package] = new() { Label = "Demo", IconPng = icon, HasLauncher = true, IsSystem = true }
    });
    var restarted = new AppAppearanceStore(appearancePath);
    var restored = restarted.Get(owner, package);
    Check(restored.Label == "Demo" && restored.IconPng.SequenceEqual(icon), "appearance survives process restart without provider");
    Check(restored.HasLauncher is null && restored.IsSystem is null && restarted.Get(other, package).Label is null,
        "disk appearance never confers launcher or classification and is device scoped");
    restarted.Save(owner, new Dictionary<string, AppMetadata> { [package] = new() { Label = package, HasLauncher = false } });
    var newer = restarted.Get(owner, package, new() { Label = "Renamed", HasLauncher = false });
    Check(newer.Label == "Renamed" && newer.IconPng.SequenceEqual(icon) && newer.HasLauncher == false &&
        new AppAppearanceStore(appearancePath).Get(owner, package).Label == "Demo",
        "fresh label wins, partial replies do not erase stored appearance");
    File.WriteAllText(Path.Combine(appearancePath, owner.ToString("N") + ".json"), "{broken");
    Check(new AppAppearanceStore(appearancePath).Get(owner, package).Label is null, "bad cache file fails closed to default appearance");
}
finally
{
    if (Directory.Exists(appearancePath))
    {
        foreach (var file in Directory.GetFiles(appearancePath)) File.Delete(file);
        Directory.Delete(appearancePath);
    }
}

Console.WriteLine($"Passed {checks} focused app metadata checks");

static AppMetadata Metadata(string label, bool hasLauncher) => new() { Label = label, IsSystem = false, HasLauncher = hasLauncher };

static DeviceIdentityRegistry Identities(Guid identity, string selectedTransport)
{
    var identities = new DeviceIdentityRegistry();
    identities.RestoreDevice(identity);
    identities.BindConfirmed(selectedTransport, identity);
    return identities;
}

static MqttBusMessage CatalogMessage(string json) => new(
    "wea/bus/replies/wea-host/test",
    Encoding.UTF8.GetBytes(json),
    null,
    null,
    "catalog-test",
    DateTimeOffset.UtcNow.AddSeconds(30),
    null);

sealed class DelegateProvider(Func<Guid, IList<string>, CancellationToken, Task<IDictionary<string, AppMetadata>>> query,
    Func<Guid, CancellationToken, Task<AppCatalog>> candidates = null) : IAppMetadataProvider
{
    public Task<AppCatalog> GetLaunchableCandidatesAsync(Guid identity, CancellationToken cancellationToken) =>
        candidates is null ? Task.FromException<AppCatalog>(new IOException("Candidate catalog unavailable.")) : candidates(identity, cancellationToken);
    public Task<IDictionary<string, AppMetadata>> GetAsync(Guid identity, IList<string> packages, CancellationToken cancellationToken) => query(identity, packages, cancellationToken);
}

sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
{
    private DateTimeOffset now = initial;
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan elapsed) => now += elapsed;
}
