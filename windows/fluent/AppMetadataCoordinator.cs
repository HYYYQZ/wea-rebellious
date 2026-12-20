using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Wea.Core;

namespace Wea.App;

// Visibility is presentation only: a filtered list is never an uninstall snapshot.
public static class AppVisibility
{
    public const string CompanionPackage = "org.wea.companion";
    private const string DebugCompanionPackage = "org.wea.companion.mqttdebug";

    public static bool Show(string package, AppMetadata metadata, bool hideSystem)
    {
        if (String.IsNullOrWhiteSpace(package) ||
            String.Equals(package, CompanionPackage, StringComparison.Ordinal) ||
            String.Equals(package, DebugCompanionPackage, StringComparison.Ordinal)) return false;
        if (metadata?.HasLauncher == false) return false;
        // Unknown classification remains visible with package-name/default-icon fallback.
        return !hideSystem || metadata?.IsSystem != true;
    }
}

public interface IAppMetadataProvider
{
    Task<AppCatalog> GetLaunchableCandidatesAsync(Guid deviceIdentity, CancellationToken cancellationToken);
    Task<IDictionary<string, AppMetadata>> GetAsync(Guid deviceIdentity, IList<string> packages, CancellationToken cancellationToken);
}

public sealed class AppMetadataCache
{
    private sealed class Entry { public AppMetadata Value; public DateTimeOffset StoredAt; }
    private sealed record CandidateSnapshot(string[] Packages, IDictionary<string, AppMetadata> Metadata, DateTimeOffset StoredAt);
    private readonly object gate = new();
    private readonly Dictionary<Guid, Dictionary<string, Entry>> entries = new();
    private readonly Dictionary<Guid, CandidateSnapshot> candidateCatalogs = new();
    private readonly Dictionary<Guid, long> revisions = new();
    private readonly TimeProvider clock;
    private readonly TimeSpan maxAge;

    private static AppMetadata Copy(AppMetadata value) => value is null ? null : new AppMetadata
    {
        Label = value.Label,
        IconPng = value.IconPng is null ? null : (byte[])value.IconPng.Clone(),
        IsSystem = value.IsSystem,
        HasLauncher = value.HasLauncher
    };

    public AppMetadataCache(TimeProvider clock = null, TimeSpan? maxAge = null)
    {
        this.clock = clock ?? TimeProvider.System;
        this.maxAge = maxAge ?? TimeSpan.FromHours(24);
        if (this.maxAge <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maxAge));
    }

    public IDictionary<string, AppMetadata> Get(Guid identity, IList<string> packages)
    {
        if (identity == Guid.Empty || packages is null) return null;
        lock (gate)
        {
            if (!entries.TryGetValue(identity, out var saved)) return null;
            var result = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
            foreach (string package in packages)
                if (saved.TryGetValue(package, out var entry) && entry.Value is not null) result[package] = Copy(entry.Value);
            return result;
        }
    }

    public void PutCandidateCatalog(Guid identity, IList<string> packages, IDictionary<string, AppMetadata> metadata = null)
    {
        if (identity == Guid.Empty || packages is null || packages.Count > 2000)
            throw new ArgumentException("Confirmed device identity and a bounded candidate catalog are required.");
        var snapshot = packages.Distinct(StringComparer.Ordinal).ToArray();
        var savedMetadata = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        if (metadata is not null)
            foreach (var pair in metadata)
                if (snapshot.Contains(pair.Key, StringComparer.Ordinal) && pair.Value is not null) savedMetadata[pair.Key] = Copy(pair.Value);
        lock (gate) candidateCatalogs[identity] = new CandidateSnapshot(snapshot, savedMetadata, clock.GetUtcNow());
    }

    public bool TryGetCandidateCatalog(Guid identity, out IReadOnlyList<string> packages, out DateTimeOffset storedAt) =>
        TryGetCandidateCatalog(identity, out packages, out storedAt, out _);

    public bool TryGetCandidateCatalog(Guid identity, out IReadOnlyList<string> packages, out DateTimeOffset storedAt,
        out IDictionary<string, AppMetadata> metadata)
    {
        lock (gate)
        {
            if (identity != Guid.Empty && candidateCatalogs.TryGetValue(identity, out var snapshot))
            {
                packages = Array.AsReadOnly((string[])snapshot.Packages.Clone());
                storedAt = snapshot.StoredAt;
                metadata = snapshot.Metadata.ToDictionary(pair => pair.Key, pair => Copy(pair.Value), StringComparer.Ordinal);
                return true;
            }
        }
        packages = null;
        storedAt = default;
        metadata = null;
        return false;
    }

    private long Revision(Guid identity) => revisions.TryGetValue(identity, out long value) ? value : 0;
    private void Bump(Guid identity) => revisions[identity] = Revision(identity) + 1;
    internal bool IsRevisionCurrent(Guid identity, long revision) { lock (gate) return Revision(identity) == revision; }

    public void Put(Guid identity, IDictionary<string, AppMetadata> values)
    {
        if (identity == Guid.Empty || values is null) throw new ArgumentException("Confirmed device identity and metadata required.");
        lock (gate)
        {
            if (!entries.TryGetValue(identity, out var saved)) entries.Add(identity, saved = new Dictionary<string, Entry>(StringComparer.Ordinal));
            DateTimeOffset now = clock.GetUtcNow();
            foreach (var pair in values) saved[pair.Key] = new Entry { Value = Copy(pair.Value), StoredAt = now };
            Bump(identity);
        }
    }

    internal void ReadForRequest(Guid identity, IList<string> requested, out IDictionary<string, AppMetadata> usable,
        out List<string> refresh, out bool stale, out long revision)
    {
        usable = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        refresh = new List<string>();
        stale = false;
        DateTimeOffset now = clock.GetUtcNow();
        lock (gate)
        {
            revision = Revision(identity);
            entries.TryGetValue(identity, out var saved);
            foreach (string package in requested)
            {
                if (saved is not null && saved.TryGetValue(package, out var entry))
                {
                    usable[package] = Copy(entry.Value);
                    if (now - entry.StoredAt <= maxAge) continue;
                    stale = true;
                }
                refresh.Add(package);
            }
        }
    }

    internal bool Merge(Guid identity, IList<string> requested, IDictionary<string, AppMetadata> returned,
        long expectedRevision, out long committedRevision)
    {
        if (identity == Guid.Empty || requested is null || returned is null)
        {
            committedRevision = expectedRevision;
            return false;
        }
        DateTimeOffset now = clock.GetUtcNow();
        lock (gate)
        {
            if (Revision(identity) != expectedRevision)
            {
                committedRevision = Revision(identity);
                return false;
            }
            if (!entries.TryGetValue(identity, out var saved)) entries.Add(identity, saved = new Dictionary<string, Entry>(StringComparer.Ordinal));
            var allowed = new HashSet<string>(requested, StringComparer.Ordinal);
            bool changed = false;
            foreach (var pair in returned)
            {
                if (!allowed.Contains(pair.Key) || pair.Value is null) continue;
                saved[pair.Key] = new Entry { Value = Copy(pair.Value), StoredAt = now };
                changed = true;
            }
            if (changed) Bump(identity);
            committedRevision = Revision(identity);
            return true;
        }
    }

    public void Invalidate(Guid identity)
    {
        if (identity == Guid.Empty) return;
        lock (gate) { entries.Remove(identity); candidateCatalogs.Remove(identity); Bump(identity); }
    }

    public void Invalidate(Guid identity, string package)
    {
        if (identity == Guid.Empty || String.IsNullOrWhiteSpace(package)) return;
        lock (gate)
        {
            if (entries.TryGetValue(identity, out var saved))
            {
                saved.Remove(package);
                if (saved.Count == 0) entries.Remove(identity);
            }
            if (candidateCatalogs.TryGetValue(identity, out var snapshot))
            {
                var savedMetadata = snapshot.Metadata.Where(pair => !StringComparer.Ordinal.Equals(pair.Key, package))
                    .ToDictionary(pair => pair.Key, pair => Copy(pair.Value), StringComparer.Ordinal);
                candidateCatalogs[identity] = new CandidateSnapshot(snapshot.Packages.Where(item => !StringComparer.Ordinal.Equals(item, package)).ToArray(), savedMetadata, snapshot.StoredAt);
            }
            Bump(identity);
        }
    }
}


// Cosmetic data only; never restores a catalogue, launcher flag, or device authorization.
internal sealed class AppAppearanceStore
{
    public sealed record Appearance(string Label, byte[] IconPng);
    const int Limit = 2 * 1024 * 1024;
    readonly object gate = new();
    readonly string root;
    readonly Dictionary<Guid, Dictionary<string, Appearance>> loaded = new();

    internal AppAppearanceStore(string root) => this.root = root;
    internal static AppAppearanceStore ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WEA", "app-appearance-v1"));

    string CachePath(Guid device) => Path.Combine(root, device.ToString("N") + ".json");

    Dictionary<string, Appearance> Load(Guid device)
    {
        if (loaded.TryGetValue(device, out var entries)) return entries;
        entries = new(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(CachePath(device));
            if (stream.Length > Limit) return entries;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) return entries;
            var saved = JsonSerializer.Deserialize<Dictionary<string, Appearance>>(bytes);
            if (saved is not null && saved.Count <= 2000) entries = new(saved, StringComparer.Ordinal);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return loaded[device] = entries;
    }

    internal AppMetadata Get(Guid device, string package, AppMetadata fresh = null)
    {
        if (device == Guid.Empty || String.IsNullOrEmpty(package)) return fresh;
        lock (gate)
        {
            Load(device).TryGetValue(package, out var saved);
            return new AppMetadata
            {
                Label = UsefulLabel(fresh?.Label, package) ? fresh.Label : saved?.Label,
                IconPng = ValidIcon(fresh?.IconPng) ? fresh.IconPng :
                    ValidIcon(saved?.IconPng) ? (byte[])saved.IconPng.Clone() : null,
                IsSystem = fresh?.IsSystem,
                HasLauncher = fresh?.HasLauncher
            };
        }
    }

    static bool UsefulLabel(string label, string package) =>
        !String.IsNullOrWhiteSpace(label) && label.Length <= 255 && !label.Any(Char.IsControl) && label != package;
    static bool ValidIcon(byte[] icon) => icon is { Length: >= 24 and <= 65536 };

    internal void Save(Guid device, IDictionary<string, AppMetadata> values)
    {
        if (device == Guid.Empty || values is null || values.Count == 0) return;
        lock (gate)
        {
            var entries = Load(device);
            bool changed = false;
            foreach (var pair in values)
            {
                if (String.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 255 || pair.Value is null) continue;
                entries.TryGetValue(pair.Key, out var before);
                string label = UsefulLabel(pair.Value.Label, pair.Key) ? pair.Value.Label : before?.Label;
                byte[] icon = ValidIcon(pair.Value.IconPng) ? pair.Value.IconPng : before?.IconPng;
                if (label is null && icon is null) continue;
                if (before is not null && before.Label == label &&
                    (ReferenceEquals(icon, before.IconPng) || (icon is not null && before.IconPng is not null && icon.AsSpan().SequenceEqual(before.IconPng)))) continue;
                // A full cache trims entries to stay within the disk budget.
                entries.Remove(pair.Key);
                entries[pair.Key] = new(label, icon is null ? null : (byte[])icon.Clone());
                changed = true;
            }
            if (!changed) return;
            // Conservative JSON budget: reserve for escaped package names and labels and base64.
            long budget = entries.Sum(pair => 64L + 6L * (pair.Key.Length + (pair.Value?.Label?.Length ?? 0)) +
                4L * (((pair.Value?.IconPng?.Length ?? 0) + 2) / 3));
            foreach (var key in entries.Keys.ToArray())
            {
                if (entries.Count <= 2000 && budget <= Limit) break;
                var value = entries[key];
                budget -= 64L + 6L * (key.Length + (value?.Label?.Length ?? 0)) + 4L * (((value?.IconPng?.Length ?? 0) + 2) / 3);
                entries.Remove(key);
            }
            var path = CachePath(device);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(root);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
                if (bytes.Length > Limit) return;
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    stream.Write(bytes);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        }
    }
}

public enum AppMetadataFailure { None, Unauthorized, Offline, Timeout, Protocol, Unexpected }

public sealed class AppMetadataProtocolException : Exception
{
    public AppMetadataProtocolException(string message) : base(message) { }
    public AppMetadataProtocolException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Preserves metadata from completed chunks when a later chunk fails.</summary>
public sealed class AppMetadataPartialFailureException : Exception
{
    public IDictionary<string, AppMetadata> PartialMetadata { get; }
    public AppMetadataFailure Failure { get; }
    public int FailedBatchCount { get; }
    public int SuccessfulBatchCount { get; }

    public AppMetadataPartialFailureException(IDictionary<string, AppMetadata> partialMetadata, AppMetadataFailure failure,
        int failedBatchCount, int successfulBatchCount, Exception inner)
        : base("One or more app metadata batches failed.", inner)
    {
        PartialMetadata = partialMetadata ?? new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        Failure = failure == AppMetadataFailure.None ? AppMetadataFailure.Unexpected : failure;
        FailedBatchCount = Math.Max(1, failedBatchCount);
        SuccessfulBatchCount = Math.Max(0, successfulBatchCount);
    }
}

public sealed class AppMetadataResult
{
    public Guid DeviceIdentity { get; internal set; }
    public IDictionary<string, AppMetadata> Metadata { get; internal set; }
    public IDictionary<string, string> Labels { get; internal set; }
    public AppMetadataFailure Failure { get; internal set; }
    public bool IsOffline { get; internal set; }
    public bool HasStaleCache { get; internal set; }
    public bool UsedCache { get; internal set; }
    public bool ProviderQueried { get; internal set; }
    public bool HasPartialFailure { get; internal set; }
    public int FailedBatchCount { get; internal set; }
    public int MissingMetadataCount { get; internal set; }
}

public sealed class AppCatalogLoadResult
{
    public Guid DeviceIdentity { get; internal set; }
    public IReadOnlyList<string> Packages { get; internal set; } = Array.Empty<string>();
    public IDictionary<string, AppMetadata> Metadata { get; internal set; } = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
    public AppMetadataResult MetadataResult { get; internal set; }
    public AppMetadataFailure Failure { get; internal set; }
    public string ErrorMessage { get; internal set; }
    public bool IsAvailable { get; internal set; }
    public bool IsCached { get; internal set; }
    public DateTimeOffset? CatalogStoredAt { get; internal set; }
}

// One active selection per coordinator. Device binding snapshots prevent results crossing a rebind.
public sealed class AppMetadataCoordinator : IDisposable
{
    private readonly IAppMetadataProvider provider;
    private readonly AppMetadataCache cache;
    private readonly object gate = new();
    private CancellationTokenSource active;
    private long generation;
    private bool disposed;

    public AppMetadataCoordinator(IAppMetadataProvider provider, AppMetadataCache cache)
    {
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.cache = cache ?? throw new ArgumentNullException(nameof(cache));
    }

    private static AppMetadataFailure Classify(Exception error) => error.GetBaseException() switch
    {
        UnauthorizedAccessException => AppMetadataFailure.Unauthorized,
        TimeoutException => AppMetadataFailure.Timeout,
        AppMetadataProtocolException => AppMetadataFailure.Protocol,
        System.IO.IOException => AppMetadataFailure.Offline,
        _ => AppMetadataFailure.Unexpected
    };

    public async Task<AppCatalogLoadResult> LoadCatalogAsync(DeviceIdentityRegistry identities, string selectedTransport,
        CancellationToken cancellationToken)
    {
        if (identities is null) throw new ArgumentNullException(nameof(identities));
        if (String.IsNullOrWhiteSpace(selectedTransport)) throw new ArgumentException("Selected transport required.");
        if (!identities.TryResolve(selectedTransport, out Guid identity))
            throw new InvalidOperationException("Transport has no explicitly confirmed logical device identity.");

        AppCatalog candidates;
        try
        {
            candidates = await provider.GetLaunchableCandidatesAsync(identity, cancellationToken)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (candidates?.Packages is null || candidates.Metadata is null || candidates.Packages.Count > 2000 ||
                candidates.Packages.Distinct(StringComparer.Ordinal).Count() != candidates.Packages.Count ||
                candidates.Packages.Any(package => String.IsNullOrWhiteSpace(package) || package.Length > 255) ||
                candidates.Packages.Any(package => !candidates.Metadata.TryGetValue(package, out var value) || value?.HasLauncher != true))
                throw new AppMetadataProtocolException("Android launcher candidate catalog is invalid.");
            cache.PutCandidateCatalog(identity, candidates.Packages.ToList(), candidates.Metadata);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            if (cache.TryGetCandidateCatalog(identity, out var savedPackages, out var savedAt, out var savedCandidateMetadata))
            {
                var savedMetadata = cache.Get(identity, savedPackages.ToList()) ?? new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
                MergeCandidateMetadata(savedPackages, savedCandidateMetadata, savedMetadata);
                return new AppCatalogLoadResult
                {
                    DeviceIdentity = identity,
                    Packages = savedPackages,
                    Metadata = savedMetadata,
                    IsAvailable = true,
                    IsCached = true,
                    CatalogStoredAt = savedAt,
                    Failure = Classify(error),
                    ErrorMessage = error.GetBaseException().Message
                };
            }
            return new AppCatalogLoadResult
            {
                DeviceIdentity = identity,
                IsAvailable = false,
                Failure = Classify(error),
                ErrorMessage = error.GetBaseException().Message
            };
        }

        try
        {
            var details = await LoadAsync(identities, selectedTransport, candidates.Packages.ToList(), cancellationToken).ConfigureAwait(false);
            if (details is null) return null;
            MergeCandidateMetadata(candidates.Packages, candidates.Metadata, details.Metadata);
            cache.TryGetCandidateCatalog(identity, out _, out var storedAt);
            return new AppCatalogLoadResult
            {
                DeviceIdentity = identity,
                Packages = candidates.Packages.ToArray(),
                Metadata = details.Metadata,
                MetadataResult = details,
                IsAvailable = true,
                CatalogStoredAt = storedAt
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            var savedMetadata = cache.Get(identity, candidates.Packages.ToList()) ?? new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
            MergeCandidateMetadata(candidates.Packages, candidates.Metadata, savedMetadata);
            return new AppCatalogLoadResult
            {
                DeviceIdentity = identity,
                Packages = candidates.Packages.ToArray(),
                Metadata = savedMetadata,
                IsAvailable = true,
                Failure = Classify(error),
                ErrorMessage = error.GetBaseException().Message
            };
        }
    }

    private static void MergeCandidateMetadata(IReadOnlyList<string> packages, IDictionary<string, AppMetadata> candidateMetadata,
        IDictionary<string, AppMetadata> metadata)
    {
        foreach (string package in packages)
        {
            candidateMetadata.TryGetValue(package, out var candidate);
            if (!metadata.TryGetValue(package, out var value) || value is null)
                metadata[package] = value = candidate is null
                    ? new AppMetadata { Label = package }
                    : new AppMetadata { Label = candidate.Label, IsSystem = candidate.IsSystem, IconPng = candidate.IconPng is null ? null : (byte[])candidate.IconPng.Clone() };
            else
            {
                if ((String.IsNullOrWhiteSpace(value.Label) || StringComparer.Ordinal.Equals(value.Label, package)) && !String.IsNullOrWhiteSpace(candidate?.Label))
                    value.Label = candidate.Label;
                if (!value.IsSystem.HasValue && candidate?.IsSystem is bool system) value.IsSystem = system;
            }
            value.HasLauncher = true;
        }
    }

    public async Task<AppMetadataResult> LoadAsync(DeviceIdentityRegistry identities, string selectedTransport,
        IList<string> installedPackages, CancellationToken cancellationToken)
    {
        if (identities is null) throw new ArgumentNullException(nameof(identities));
        if (String.IsNullOrWhiteSpace(selectedTransport)) throw new ArgumentException("Selected transport required.");
        if (!identities.TryResolve(selectedTransport, out Guid identity)) throw new InvalidOperationException("Transport has no explicitly confirmed logical device identity.");
        if (installedPackages is null) throw new ArgumentNullException(nameof(installedPackages));

        var packages = installedPackages.Distinct(StringComparer.Ordinal).ToList();
        CancellationTokenSource linked;
        long mine;
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(AppMetadataCoordinator));
            active?.Cancel();
            active?.Dispose();
            linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            active = linked;
            mine = ++generation;
        }

        try
        {
            cache.ReadForRequest(identity, packages, out var values, out var refresh, out bool hadStale, out long cacheRevision);
            bool hadCachedValues = values.Count > 0;
            bool staleLeft = hadStale;
            bool providerReturned = false;
            bool partialFailure = false;
            int failedBatchCount = 0;
            AppMetadataFailure failure = AppMetadataFailure.None;

            if (refresh.Count > 0)
            {
                try
                {
                    var response = await provider.GetAsync(identity, refresh, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
                    if (response is null) throw new AppMetadataProtocolException("Metadata provider returned no response.");
                    providerReturned = true;
                    var accepted = FilterRequested(refresh, response);
                    if (!TryMerge(identity, refresh, accepted, cacheRevision, mine, linked, out cacheRevision)) return null;
                    foreach (var pair in accepted) values[pair.Key] = pair.Value;
                    staleLeft = hadStale && refresh.Any(package => !accepted.ContainsKey(package));
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested) { throw; }
                catch (AppMetadataPartialFailureException error)
                {
                    failure = error.Failure;
                    partialFailure = true;
                    failedBatchCount = error.FailedBatchCount;
                    providerReturned = error.SuccessfulBatchCount > 0;
                    var accepted = FilterRequested(refresh, error.PartialMetadata);
                    if (!TryMerge(identity, refresh, accepted, cacheRevision, mine, linked, out cacheRevision)) return null;
                    foreach (var pair in accepted) values[pair.Key] = pair.Value;
                    staleLeft = hadStale && refresh.Any(package => !accepted.ContainsKey(package));
                }
                catch (UnauthorizedAccessException) { failure = AppMetadataFailure.Unauthorized; }
                catch (TimeoutException) { failure = AppMetadataFailure.Timeout; }
                catch (AppMetadataProtocolException) { failure = AppMetadataFailure.Protocol; }
                catch (System.IO.IOException) { failure = AppMetadataFailure.Offline; }
                catch (Exception) { failure = AppMetadataFailure.Unexpected; }
            }

            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string package in packages)
            {
                values.TryGetValue(package, out var item);
                labels[package] = item is null || String.IsNullOrWhiteSpace(item.Label) ? package : item.Label;
            }
            lock (gate)
                if (disposed || mine != generation || linked.IsCancellationRequested || !cache.IsRevisionCurrent(identity, cacheRevision)) return null;

            return new AppMetadataResult
            {
                DeviceIdentity = identity,
                Metadata = values,
                Labels = labels,
                Failure = failure,
                IsOffline = failure == AppMetadataFailure.Offline,
                HasStaleCache = staleLeft,
                UsedCache = hadCachedValues,
                ProviderQueried = providerReturned,
                HasPartialFailure = partialFailure,
                FailedBatchCount = failedBatchCount,
                MissingMetadataCount = packages.Count(package => !values.ContainsKey(package))
            };
        }
        finally
        {
            lock (gate) if (ReferenceEquals(active, linked)) active = null;
            linked.Dispose();
        }
    }

    private bool TryMerge(Guid identity, IList<string> refresh, IDictionary<string, AppMetadata> accepted,
        long cacheRevision, long mine, CancellationTokenSource linked, out long committedRevision)
    {
        committedRevision = cacheRevision;
        lock (gate)
        {
            if (disposed || mine != generation || linked.IsCancellationRequested ||
                !cache.Merge(identity, refresh, accepted, cacheRevision, out committedRevision)) return false;
            return true;
        }
    }

    private static Dictionary<string, AppMetadata> FilterRequested(IList<string> requested, IDictionary<string, AppMetadata> response)
    {
        var allowed = new HashSet<string>(requested, StringComparer.Ordinal);
        var accepted = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        foreach (var pair in response)
            if (allowed.Contains(pair.Key) && pair.Value is not null) accepted[pair.Key] = pair.Value;
        return accepted;
    }

    public void Invalidate(Guid identity, string package = null)
    {
        if (String.IsNullOrWhiteSpace(package)) cache.Invalidate(identity);
        else cache.Invalidate(identity, package);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            generation++;
            active?.Cancel();
            active?.Dispose();
            active = null;
        }
    }
}

public sealed class SimulatedAppMetadataProvider : IAppMetadataProvider
{
    private readonly IDictionary<string, AppMetadata> sample;
    public SimulatedAppMetadataProvider(IDictionary<string, AppMetadata> sample) => this.sample = sample ?? throw new ArgumentNullException(nameof(sample));
    public Task<AppCatalog> GetLaunchableCandidatesAsync(Guid identity, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var metadata = sample.Where(pair => pair.Value?.HasLauncher == true)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return Task.FromResult(new AppCatalog(metadata.Keys.ToArray(), metadata));
    }
    public Task<IDictionary<string, AppMetadata>> GetAsync(Guid identity, IList<string> packages, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
        foreach (string package in packages) if (sample.TryGetValue(package, out var value)) result[package] = value;
        return Task.FromResult<IDictionary<string, AppMetadata>>(result);
    }
}

public sealed class AppMetadataPreviewController : IDisposable
{
    private readonly IAppMetadataProvider provider;
    private readonly object gate = new();
    private CancellationTokenSource active;
    private long generation;
    private bool disposed;

    public AppMetadataPreviewController(IAppMetadataProvider provider) => this.provider = provider ?? throw new ArgumentNullException(nameof(provider));

    // Synthetic preview deliberately uses no device identity and no metadata cache.
    public async Task<IDictionary<string, AppMetadata>> LoadAsync(IList<string> packages, CancellationToken token)
    {
        if (packages is null) throw new ArgumentNullException(nameof(packages));
        CancellationTokenSource linked;
        long mine;
        lock (gate)
        {
            if (disposed) throw new ObjectDisposedException(nameof(AppMetadataPreviewController));
            active?.Cancel();
            active?.Dispose();
            linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            active = linked;
            mine = ++generation;
        }
        try
        {
            var reply = await provider.GetAsync(Guid.Empty, packages, linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
            var result = new Dictionary<string, AppMetadata>(StringComparer.Ordinal);
            foreach (string package in packages) result[package] = reply is not null && reply.TryGetValue(package, out var value) ? value : null;
            lock (gate) if (disposed || mine != generation || linked.IsCancellationRequested) return null;
            return result;
        }
        finally
        {
            lock (gate) if (ReferenceEquals(active, linked)) active = null;
            linked.Dispose();
        }
    }

    public void Cancel()
    {
        lock (gate) { generation++; active?.Cancel(); active?.Dispose(); active = null; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            generation++;
            active?.Cancel();
            active?.Dispose();
            active = null;
        }
    }
}
