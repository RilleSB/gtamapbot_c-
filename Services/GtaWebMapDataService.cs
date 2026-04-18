using System.Text.Json;
using GtaMapTelegramBot.Models;
using Microsoft.Playwright;

namespace GtaMapTelegramBot.Services;

public interface IGtaMapDataService
{
    Task<GtaGroupsSnapshot> GetGroupsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);
    Task<GtaGroupDetails?> GetGroupDetailsAsync(string group, bool forceRefresh = false, CancellationToken cancellationToken = default);
}

public sealed class GtaWebMapDataService : IGtaMapDataService, IAsyncDisposable
{
    private const string MapUrl = "https://gtalens.com/map";
    private static readonly TimeSpan GroupsCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DetailsCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SemaphoreSlim _sync = new(1, 1);
    private GtaGroupsSnapshot? _groupsCache;
    private readonly Dictionary<string, GtaGroupDetails> _detailsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CategoryPayload> _categoriesByGroup = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _detailsRefreshInProgress = new(StringComparer.OrdinalIgnoreCase);

    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _groupsRefreshInProgress;
    private bool _disposed;

    public async Task<GtaGroupsSnapshot> GetGroupsAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();

            var groupsExpired = _groupsCache is null || DateTimeOffset.UtcNow - _groupsCache.FetchedAtUtc >= GroupsCacheTtl;
            if (!forceRefresh && !groupsExpired)
            {
                return _groupsCache!;
            }

            if (!forceRefresh && _groupsCache is not null && groupsExpired)
            {
                QueueGroupsRefreshUnsafe();
                return _groupsCache;
            }

            await RefreshGroupsUnsafeAsync(forceRefresh, cancellationToken);
            return _groupsCache!;
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task<GtaGroupDetails?> GetGroupDetailsAsync(
        string group,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return null;
        }

        await _sync.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();

            var groupsExpired = _groupsCache is null || DateTimeOffset.UtcNow - _groupsCache.FetchedAtUtc >= GroupsCacheTtl;
            if (_groupsCache is null)
            {
                await RefreshGroupsUnsafeAsync(false, cancellationToken);
            }
            else if (groupsExpired)
            {
                QueueGroupsRefreshUnsafe();
            }

            if (!_categoriesByGroup.TryGetValue(group, out var category))
            {
                await RefreshGroupsUnsafeAsync(true, cancellationToken);
                if (!_categoriesByGroup.TryGetValue(group, out category))
                {
                    return null;
                }
            }

            if (_detailsCache.TryGetValue(group, out var cachedDetails))
            {
                var detailsExpired = DateTimeOffset.UtcNow - cachedDetails.FetchedAtUtc >= DetailsCacheTtl;
                if (!forceRefresh && !detailsExpired)
                {
                    return cachedDetails;
                }

                if (!forceRefresh && detailsExpired)
                {
                    QueueDetailsRefreshUnsafe(group);
                    return cachedDetails;
                }
            }

            return await RefreshDetailsUnsafeAsync(category, cancellationToken);
        }
        finally
        {
            _sync.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _sync.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await ResetBrowserUnsafeAsync();
        }
        finally
        {
            _sync.Release();
        }

        _sync.Dispose();
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(GtaWebMapDataService));
        }
    }

    private async Task RefreshGroupsUnsafeAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var categoriesPayload = await FetchCategoriesPayloadAsync(cancellationToken);
        ApplyCategories(categoriesPayload);

        if (forceRefresh)
        {
            _detailsCache.Clear();
        }
        else
        {
            DropMissingDetails();
        }
    }

    private async Task<GtaGroupDetails> RefreshDetailsUnsafeAsync(CategoryPayload category, CancellationToken cancellationToken)
    {
        var detailsPayload = await FetchGroupDetailsPayloadAsync(category, cancellationToken);
        var details = BuildGroupDetails(category, detailsPayload);
        _detailsCache[category.Group] = details;
        return details;
    }

    private void QueueGroupsRefreshUnsafe()
    {
        if (_groupsRefreshInProgress)
        {
            return;
        }

        _groupsRefreshInProgress = true;
        _ = Task.Run(RefreshGroupsBackgroundAsync);
    }

    private void QueueDetailsRefreshUnsafe(string group)
    {
        if (_detailsRefreshInProgress.Contains(group))
        {
            return;
        }

        _detailsRefreshInProgress.Add(group);
        _ = Task.Run(() => RefreshDetailsBackgroundAsync(group));
    }

    private async Task RefreshGroupsBackgroundAsync()
    {
        await _sync.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            await RefreshGroupsUnsafeAsync(false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Background refresh of groups failed: {ex.Message}");
        }
        finally
        {
            _groupsRefreshInProgress = false;
            _sync.Release();
        }
    }

    private async Task RefreshDetailsBackgroundAsync(string group)
    {
        await _sync.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }

            if (_categoriesByGroup.TryGetValue(group, out var category))
            {
                _ = await RefreshDetailsUnsafeAsync(category, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Background refresh of group '{group}' failed: {ex.Message}");
        }
        finally
        {
            _detailsRefreshInProgress.Remove(group);
            _sync.Release();
        }
    }

    private void ApplyCategories(CategoriesPayload payload)
    {
        var fetchedAt = DateTimeOffset.UtcNow;
        var sourceTs = payload.SourceTimestampUtc ?? fetchedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

        _categoriesByGroup.Clear();
        var groups = new List<GtaGroupSummary>();

        foreach (var category in payload.Categories.Where(c => !string.IsNullOrWhiteSpace(c.Group)))
        {
            var title = string.IsNullOrWhiteSpace(category.Title) ? category.Group : category.Title;
            _categoriesByGroup[category.Group] = category;
            groups.Add(new GtaGroupSummary(category.Group, title, Math.Max(category.ExpectedCount, 0)));
        }

        _groupsCache = new GtaGroupsSnapshot(groups, fetchedAt, sourceTs);
    }

    private void DropMissingDetails()
    {
        var groups = _categoriesByGroup.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var toRemove = _detailsCache.Keys.Where(key => !groups.Contains(key)).ToList();
        foreach (var group in toRemove)
        {
            _detailsCache.Remove(group);
            _detailsRefreshInProgress.Remove(group);
        }
    }

    private GtaGroupDetails BuildGroupDetails(CategoryPayload category, GroupDetailsPayload payload)
    {
        var fetchedAt = DateTimeOffset.UtcNow;
        var sourceTs = payload.SourceTimestampUtc
            ?? _groupsCache?.SourceTimestampUtc
            ?? fetchedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");

        var subcategoryMetas = category.Subcategories.Count > 0
            ? category.Subcategories
            : [new CategorySubcategoryPayload { Slug = category.Group, Title = category.Title }];

        var subcategoryBySlug = new Dictionary<string, CategorySubcategoryPayload>(StringComparer.OrdinalIgnoreCase);
        foreach (var subcategory in subcategoryMetas)
        {
            if (!string.IsNullOrWhiteSpace(subcategory.Slug))
            {
                subcategoryBySlug[subcategory.Slug] = subcategory;
            }
        }

        var subcategoryPoints = new Dictionary<string, List<GtaNamedPoint>>(StringComparer.OrdinalIgnoreCase);
        var seenBySlug = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var attributedPoint in payload.Attributed)
        {
            if (string.IsNullOrWhiteSpace(attributedPoint.Slug) ||
                !subcategoryBySlug.ContainsKey(attributedPoint.Slug) ||
                !double.IsFinite(attributedPoint.Lat) ||
                !double.IsFinite(attributedPoint.Lng))
            {
                continue;
            }

            if (!subcategoryPoints.TryGetValue(attributedPoint.Slug, out var points))
            {
                points = [];
                subcategoryPoints[attributedPoint.Slug] = points;
                seenBySlug[attributedPoint.Slug] = new HashSet<string>(StringComparer.Ordinal);
            }

            var key = $"{attributedPoint.Lat:0.00000000}|{attributedPoint.Lng:0.00000000}";
            if (!seenBySlug[attributedPoint.Slug].Add(key))
            {
                continue;
            }

            var fallbackIndex = points.Count + 1;
            var pointName = ResolvePointName(attributedPoint.Name, fallbackIndex);
            points.Add(new GtaNamedPoint(pointName, attributedPoint.Lng, attributedPoint.Lat));
        }

        if (subcategoryPoints.Count == 0)
        {
            var fallbackSlug = subcategoryMetas[0].Slug;
            var fallbackPoints = new List<GtaNamedPoint>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var point in payload.Unattributed)
            {
                if (!double.IsFinite(point.Lat) || !double.IsFinite(point.Lng))
                {
                    continue;
                }

                var key = $"{point.Lat:0.00000000}|{point.Lng:0.00000000}";
                if (!seen.Add(key))
                {
                    continue;
                }

                var fallbackIndex = fallbackPoints.Count + 1;
                var pointName = ResolvePointName(point.Name, fallbackIndex);
                fallbackPoints.Add(new GtaNamedPoint(pointName, point.Lng, point.Lat));
            }

            subcategoryPoints[fallbackSlug] = fallbackPoints;
        }

        var resultSubcategories = new List<GtaSubcategoryDetails>();
        foreach (var subcategory in subcategoryMetas)
        {
            if (string.IsNullOrWhiteSpace(subcategory.Slug))
            {
                continue;
            }

            var points = subcategoryPoints.TryGetValue(subcategory.Slug, out var value)
                ? (IReadOnlyList<GtaNamedPoint>)value
                : [];

            var title = string.IsNullOrWhiteSpace(subcategory.Title)
                ? subcategory.Slug
                : subcategory.Title;

            resultSubcategories.Add(new GtaSubcategoryDetails(subcategory.Slug, title, points));
        }

        return new GtaGroupDetails(
            category.Group,
            string.IsNullOrWhiteSpace(category.Title) ? category.Group : category.Title,
            resultSubcategories,
            fetchedAt,
            sourceTs);
    }

    private static string ResolvePointName(string? name, int fallbackIndex)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name.Trim();
        }

        return $"Точка #{fallbackIndex}";
    }

    private async Task<CategoriesPayload> FetchCategoriesPayloadAsync(CancellationToken cancellationToken)
    {
        return await ExecuteWithContextAsync(
            async page =>
            {
                await page.GotoAsync(MapUrl, new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 180_000
                });

                await WaitCategoriesReadyAsync(page, cancellationToken);
                var json = await page.EvaluateAsync<string>(ExtractCategoriesScript);
                return JsonSerializer.Deserialize<CategoriesPayload>(json, JsonOptions) ?? new CategoriesPayload();
            },
            cancellationToken);
    }

    private async Task<GroupDetailsPayload> FetchGroupDetailsPayloadAsync(
        CategoryPayload category,
        CancellationToken cancellationToken)
    {
        return await ExecuteWithContextAsync(
            async page =>
            {
                await page.GotoAsync($"{MapUrl}/{category.Group}", new PageGotoOptions
                {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 180_000
                });

                await WaitMapReadyAsync(page, cancellationToken);
                _ = await page.EvaluateAsync<int>(ClickShowAllScript);
                await WaitCategoryPointsReadyAsync(page, category, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                var json = await page.EvaluateAsync<string>(CollectCategoryPointsScript);
                return JsonSerializer.Deserialize<GroupDetailsPayload>(json, JsonOptions) ?? new GroupDetailsPayload();
            },
            cancellationToken);
    }

    private async Task<T> ExecuteWithContextAsync<T>(Func<IPage, Task<T>> operation, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var browser = await EnsureBrowserUnsafeAsync(cancellationToken);
                await using var context = await browser.NewContextAsync(CreateContextOptions());
                var page = await context.NewPageAsync();
                return await operation(page);
            }
            catch (Exception ex) when (attempt == 0 && IsRetryableBrowserError(ex))
            {
                lastError = ex;
                await ResetBrowserUnsafeAsync();
            }
        }

        throw lastError ?? new InvalidOperationException("Unknown browser execution error.");
    }

    private async Task<IBrowser> EnsureBrowserUnsafeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_browser is { IsConnected: true })
        {
            return _browser;
        }

        await ResetBrowserUnsafeAsync();

        _playwright ??= await Playwright.CreateAsync();
        _browser = await LaunchBrowserAsync(_playwright);
        return _browser;
    }

    private async Task ResetBrowserUnsafeAsync()
    {
        if (_browser is not null)
        {
            try
            {
                await _browser.CloseAsync();
            }
            catch
            {
            }

            await _browser.DisposeAsync();
            _browser = null;
        }

        if (_playwright is not null)
        {
            _playwright.Dispose();
            _playwright = null;
        }
    }

    private static bool IsRetryableBrowserError(Exception ex) =>
        ex is PlaywrightException || ex is TimeoutException;

    private static BrowserNewContextOptions CreateContextOptions() => new()
    {
        Locale = "en-US",
        UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36"
    };

    private static async Task WaitMapReadyAsync(IPage page, CancellationToken cancellationToken)
    {
        await page.WaitForFunctionAsync(
            """
            () => {
              const root = document.querySelector('#app')?.__vue__;
              if (!root) return false;

              const queue = [root];
              const seen = new Set();
              while (queue.length > 0) {
                const vm = queue.shift();
                if (!vm || typeof vm !== "object" || seen.has(vm)) continue;
                seen.add(vm);

                const candidates = [vm.mapObject, vm.map, vm._mapObject, vm._map];
                const found = candidates.find(x =>
                  x &&
                  typeof x.eachLayer === "function" &&
                  typeof x.getCenter === "function" &&
                  typeof x.getZoom === "function");

                if (found) return true;

                if (Array.isArray(vm.$children)) {
                  for (const child of vm.$children) queue.push(child);
                }
              }

              return false;
            }
            """,
            new PageWaitForFunctionOptions
            {
                Timeout = 60_000
            });

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task WaitCategoriesReadyAsync(IPage page, CancellationToken cancellationToken)
    {
        await page.WaitForFunctionAsync(
            """
            () => {
              const links = document.querySelectorAll("a[href^='/map/']");
              return links && links.length >= 20;
            }
            """,
            new PageWaitForFunctionOptions
            {
                Timeout = 60_000
            });

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task WaitCategoryPointsReadyAsync(
        IPage page,
        CategoryPayload category,
        CancellationToken cancellationToken)
    {
        if (category.ExpectedCount <= 0)
        {
            return;
        }

        var slugs = category.Subcategories
            .Select(sub => sub.Slug)
            .Where(slug => !string.IsNullOrWhiteSpace(slug))
            .Select(slug => slug.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (slugs.Length == 0)
        {
            return;
        }

        try
        {
            await page.WaitForFunctionAsync(
                """
                (args) => {
                  const wanted = new Set((args?.slugs || []).map(x => String(x).toLowerCase()));
                  if (wanted.size === 0) return true;

                  const root = document.querySelector('#app')?.__vue__;
                  if (!root) return false;

                  const queue = [root];
                  const seen = new Set();
                  let map = null;

                  while (queue.length > 0) {
                    const vm = queue.shift();
                    if (!vm || typeof vm !== "object" || seen.has(vm)) continue;
                    seen.add(vm);

                    const candidates = [vm.mapObject, vm.map, vm._mapObject, vm._map];
                    const found = candidates.find(x =>
                      x &&
                      typeof x.eachLayer === "function" &&
                      typeof x.getCenter === "function" &&
                      typeof x.getZoom === "function");

                    if (found) {
                      map = found;
                      break;
                    }

                    if (Array.isArray(vm.$children)) {
                      for (const child of vm.$children) queue.push(child);
                    }
                  }

                  if (!map) return false;

                  let count = 0;
                  map.eachLayer(layer => {
                    const options = layer?.options || {};
                    const attribution = typeof options.attribution === "string"
                      ? options.attribution.trim().toLowerCase()
                      : "";

                    const slugMatch = attribution.match(/^([a-z0-9-]+)_\d+_\d+$/i);
                    const slug = slugMatch ? slugMatch[1].toLowerCase() : "";
                    if (!slug || !wanted.has(slug)) return;

                    const hasPoint =
                      typeof layer?.getLatLng === "function" ||
                      typeof layer?.getLatLngs === "function" ||
                      typeof layer?.getBounds === "function";

                    if (hasPoint) {
                      count++;
                    }
                  });

                  return count > 0;
                }
                """,
                new
                {
                    slugs
                },
                new PageWaitForFunctionOptions
                {
                    Timeout = 20_000
                });
        }
        catch (PlaywrightException)
        {
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<IBrowser> LaunchBrowserAsync(IPlaywright playwright)
    {
        try
        {
            return await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Channel = "msedge"
            });
        }
        catch
        {
            return await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true
            });
        }
    }

    private const string ExtractCategoriesScript = """
        () => {
          const normalize = text => (text || "").replace(/\s+/g, " ").trim();

          const expectedByTitle = new Map();
          for (const header of document.querySelectorAll("h2")) {
            const raw = normalize(header.textContent);
            const match = raw.match(/^(.*?)(\d+)\s*\/\s*(\d+)\s*shown$/i);
            if (!match) continue;

            const title = normalize(match[1]);
            const expected = Number.parseInt(match[3], 10);
            if (!title || !Number.isFinite(expected)) continue;
            expectedByTitle.set(title.toLowerCase(), expected);
          }

          const categories = [];
          let currentCategory = null;

          for (const anchor of document.querySelectorAll("a[href^='/map/']")) {
            const href = anchor.getAttribute("href") || "";
            const match = href.match(/^\/map\/([a-z0-9-]+)$/i);
            if (!match) continue;

            const slug = match[1].toLowerCase();
            if (slug === "shown" || slug === "changeable") continue;

            const className = (anchor.className || "").toLowerCase();
            const isCategory = /\btext-base\b/.test(className);
            const title = normalize(anchor.textContent);
            if (/^\d+$/.test(title)) continue;

            if (isCategory || currentCategory === null) {
              const expectedCount = expectedByTitle.get(title.toLowerCase()) ?? 0;
              currentCategory = {
                group: slug,
                title: title || slug,
                subcategories: [{ slug, title: title || slug }],
                expectedCount
              };
              categories.push(currentCategory);
              continue;
            }

            if (!currentCategory.subcategories.some(item => item.slug === slug)) {
              currentCategory.subcategories.push({
                slug,
                title: title || slug
              });
            }
          }

          return JSON.stringify({
            sourceTimestampUtc: new Date().toISOString(),
            categories
          });
        }
        """;

    private const string ClickShowAllScript = """
        () => {
          let clicked = 0;
          for (const button of document.querySelectorAll("button")) {
            const text = (button.textContent || "").replace(/\s+/g, " ").trim().toLowerCase();
            if (text === "show all" && !button.disabled) {
              button.click();
              clicked++;
            }
          }

          return clicked;
        }
        """;

    private const string CollectCategoryPointsScript = """
        () => {
          const findMap = () => {
            const root = document.querySelector("#app")?.__vue__;
            if (!root) return null;

            const queue = [root];
            const seen = new Set();
            while (queue.length > 0) {
              const vm = queue.shift();
              if (!vm || typeof vm !== "object" || seen.has(vm)) continue;
              seen.add(vm);

              const candidates = [vm.mapObject, vm.map, vm._mapObject, vm._map];
              const found = candidates.find(x =>
                x &&
                typeof x.eachLayer === "function" &&
                typeof x.getCenter === "function" &&
                typeof x.getZoom === "function");

              if (found) return found;

              if (Array.isArray(vm.$children)) {
                for (const child of vm.$children) queue.push(child);
              }
            }

            return null;
          };

          const map = findMap();
          if (!map) {
            return JSON.stringify({
              sourceTimestampUtc: new Date().toISOString(),
              attributed: [],
              unattributed: []
            });
          }

          const attributed = [];
          const unattributed = [];
          const attributedIndexByKey = new Map();
          const unattributedIndexByKey = new Map();

          const htmlToText = value => {
            if (value === null || value === undefined) return "";

            const input = typeof value === "string" ? value : String(value);
            const tmp = document.createElement("div");
            tmp.innerHTML = input;
            return (tmp.textContent || tmp.innerText || "").replace(/\s+/g, " ").trim();
          };

          const normalizeName = value => {
            const text = htmlToText(value);
            if (!text) return "";

            const lowered = text.toLowerCase();
            if (lowered === "marker") return "";

            return text;
          };

          const getLayerName = layer => {
            const candidates = [];

            try {
              if (typeof layer?.getTooltip === "function") {
                const tooltip = layer.getTooltip();
                if (tooltip && typeof tooltip.getContent === "function") {
                  candidates.push(tooltip.getContent());
                }
              }
            } catch {
            }

            try {
              if (typeof layer?.getPopup === "function") {
                const popup = layer.getPopup();
                if (popup && typeof popup.getContent === "function") {
                  candidates.push(popup.getContent());
                }
              }
            } catch {
            }

            candidates.push(layer?.options?.title);
            candidates.push(layer?.options?.alt);
            candidates.push(layer?.options?.name);
            candidates.push(layer?.feature?.properties?.name);
            candidates.push(layer?.feature?.properties?.title);
            candidates.push(layer?.feature?.properties?.description);

            for (const candidate of candidates) {
              const normalized = normalizeName(candidate);
              if (normalized) {
                return normalized;
              }
            }

            return "";
          };

          const pushAttributed = (slug, name, lat, lng) => {
            if (!slug || !Number.isFinite(lat) || !Number.isFinite(lng)) return;

            const key = `${slug}|${lat.toFixed(8)}|${lng.toFixed(8)}`;
            const normalizedName = normalizeName(name);

            if (attributedIndexByKey.has(key)) {
              const index = attributedIndexByKey.get(key);
              if (!attributed[index].name && normalizedName) {
                attributed[index].name = normalizedName;
              }
              return;
            }

            attributedIndexByKey.set(key, attributed.length);
            attributed.push({ slug, name: normalizedName, lat, lng });
          };

          const pushUnattributed = (name, lat, lng) => {
            if (!Number.isFinite(lat) || !Number.isFinite(lng)) return;

            const key = `${lat.toFixed(8)}|${lng.toFixed(8)}`;
            const normalizedName = normalizeName(name);

            if (unattributedIndexByKey.has(key)) {
              const index = unattributedIndexByKey.get(key);
              if (!unattributed[index].name && normalizedName) {
                unattributed[index].name = normalizedName;
              }
              return;
            }

            unattributedIndexByKey.set(key, unattributed.length);
            unattributed.push({ name: normalizedName, lat, lng });
          };

          const flattenLatLngs = source => {
            const flat = [];
            const stack = [source];

            while (stack.length > 0) {
              const current = stack.pop();
              if (!current) continue;

              if (Array.isArray(current)) {
                for (const item of current) stack.push(item);
                continue;
              }

              if (typeof current === "object" && Number.isFinite(current.lat) && Number.isFinite(current.lng)) {
                flat.push(current);
              }
            }

            return flat;
          };

          const extractPoint = layer => {
            if (typeof layer?.getLatLng === "function") {
              const ll = layer.getLatLng();
              if (ll && Number.isFinite(ll.lat) && Number.isFinite(ll.lng)) {
                return { lat: ll.lat, lng: ll.lng, source: "latlng" };
              }
            }

            if (typeof layer?.getLatLngs === "function") {
              const latLngs = flattenLatLngs(layer.getLatLngs());
              if (latLngs.length > 0) {
                let latSum = 0;
                let lngSum = 0;
                for (const ll of latLngs) {
                  latSum += ll.lat;
                  lngSum += ll.lng;
                }

                return {
                  lat: latSum / latLngs.length,
                  lng: lngSum / latLngs.length,
                  source: "latlngs"
                };
              }
            }

            if (typeof layer?.getBounds === "function") {
              try {
                const center = layer.getBounds()?.getCenter?.();
                if (center && Number.isFinite(center.lat) && Number.isFinite(center.lng)) {
                  return { lat: center.lat, lng: center.lng, source: "bounds" };
                }
              } catch {
              }
            }

            return null;
          };

          map.eachLayer(layer => {
            const options = layer?.options || {};
            const attribution = typeof options.attribution === "string"
              ? options.attribution.trim().toLowerCase()
              : "";
            const slugMatch = attribution.match(/^([a-z0-9-]+)_\d+_\d+$/i);
            const slug = slugMatch ? slugMatch[1].toLowerCase() : "";

            const point = extractPoint(layer);
            if (!point) return;
            const layerName = getLayerName(layer);

            if (slug) {
              pushAttributed(slug, layerName, point.lat, point.lng);
              return;
            }

            if (point.source === "latlng" && options.icon) {
              pushUnattributed(layerName, point.lat, point.lng);
            }
          });

          return JSON.stringify({
            sourceTimestampUtc: new Date().toISOString(),
            attributed,
            unattributed
          });
        }
        """;

    private sealed class CategoriesPayload
    {
        public string? SourceTimestampUtc { get; set; }
        public List<CategoryPayload> Categories { get; set; } = [];
    }

    private sealed class CategoryPayload
    {
        public string Group { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public List<CategorySubcategoryPayload> Subcategories { get; set; } = [];
        public int ExpectedCount { get; set; }
    }

    private sealed class CategorySubcategoryPayload
    {
        public string Slug { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
    }

    private sealed class GroupDetailsPayload
    {
        public string? SourceTimestampUtc { get; set; }
        public List<AttributedPointPayload> Attributed { get; set; } = [];
        public List<NamedPointPayload> Unattributed { get; set; } = [];
    }

    private sealed class AttributedPointPayload
    {
        public string Slug { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public double Lat { get; set; }
        public double Lng { get; set; }
    }

    private sealed class NamedPointPayload
    {
        public string Name { get; set; } = string.Empty;
        public double Lat { get; set; }
        public double Lng { get; set; }
    }
}
