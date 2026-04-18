using GtaMapTelegramBot.Models;
using Microsoft.Playwright;

namespace GtaMapTelegramBot.Services;

public interface IGtaMapScreenshotService
{
    Task<GtaPointScreenshots> BuildPointScreenshotsAsync(
        GtaPoint point,
        CancellationToken cancellationToken = default);
}

public sealed record GtaPointScreenshots(byte[] ZoomOut, byte[] ZoomIn);

public sealed class GtaMapScreenshotService : IGtaMapScreenshotService, IAsyncDisposable
{
    private const string MapUrl = "https://gtalens.com/map";
    private const float PageActionTimeoutMs = 120_000;

    private readonly SemaphoreSlim _sync = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _disposed;

    public async Task<GtaPointScreenshots> BuildPointScreenshotsAsync(
        GtaPoint point,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        await _sync.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            Exception? lastError = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var browser = await EnsureBrowserUnsafeAsync(cancellationToken);
                    await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
                    {
                        Locale = "en-US",
                        ViewportSize = new ViewportSize
                        {
                            Width = 1600,
                            Height = 1000
                        },
                        UserAgent =
                            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                            "(KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36"
                    });

                    var page = await context.NewPageAsync();
                    page.SetDefaultTimeout(PageActionTimeoutMs);
                    page.SetDefaultNavigationTimeout(PageActionTimeoutMs);
                    await page.GotoAsync(MapUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 180_000
                    });

                    await WaitMapReadyAsync(page, cancellationToken);

                    var zoomIn = await CaptureMapAsync(page, point, 6, cancellationToken);
                    return new GtaPointScreenshots(Array.Empty<byte>(), zoomIn);
                }
                catch (Exception ex) when (attempt == 0 && IsRetryableBrowserError(ex))
                {
                    lastError = ex;
                    await ResetBrowserUnsafeAsync();
                }
            }

            throw lastError ?? new InvalidOperationException("Screenshot capture failed.");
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
            throw new ObjectDisposedException(nameof(GtaMapScreenshotService));
        }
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

    private static async Task<byte[]> CaptureMapAsync(
        IPage page,
        GtaPoint point,
        int zoom,
        CancellationToken cancellationToken)
    {
        await page.EvaluateAsync(
            """
            (args) => {
              const lng = Number.isFinite(args?.lng) ? args.lng : (Number.isFinite(args?.x) ? args.x : NaN);
              const lat = Number.isFinite(args?.lat) ? args.lat : (Number.isFinite(args?.y) ? args.y : NaN);
              const zoomArg = Number.isFinite(args?.zoom) ? args.zoom : NaN;

              if (!Number.isFinite(lat) || !Number.isFinite(lng)) {
                throw new Error(`Invalid screenshot coordinates: lat=${lat}, lng=${lng}`);
              }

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
                throw new Error("Leaflet map object was not found on GTALens page.");
              }

              const hideSelectors = [
                "aside",
                "header",
                "footer",
                ".leaflet-control-container",
                ".ui-dialog",
                ".ui-widget-overlay",
                "[class*='cookie']",
                "[class*='banner']",
                "[class*='consent']"
              ];

              for (const selector of hideSelectors) {
                document.querySelectorAll(selector).forEach(el => {
                  el.style.display = "none";
                  el.style.visibility = "hidden";
                });
              }

              if (window.__tgLensShotMarker) {
                window.__tgLensShotMarker.remove();
              }

              window.__tgLensShotMarker = L.circleMarker([lat, lng], {
                radius: 10,
                color: "#ffffff",
                weight: 3,
                fillColor: "#ff2f2f",
                fillOpacity: 1,
                interactive: false
              }).addTo(map);

              const minZoom = typeof map.getMinZoom === "function" ? map.getMinZoom() : 0;
              const maxZoom = typeof map.getMaxZoom === "function" ? map.getMaxZoom() : 10;
              const targetZoom = Number.isFinite(zoomArg)
                ? Math.max(minZoom, Math.min(Math.round(zoomArg), maxZoom))
                : minZoom;

              map.invalidateSize(false);
              map.setView([lat, lng], targetZoom, { animate: false });
            }
            """,
            new { x = point.X, y = point.Y, lng = point.X, lat = point.Y, zoom });

        await page.WaitForTimeoutAsync(1500);

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var mapLocator = page.Locator(".leaflet-container").First;
            return await mapLocator.ScreenshotAsync(new LocatorScreenshotOptions
            {
                Type = ScreenshotType.Jpeg,
                Quality = 85,
                Timeout = 0
            });
        }
        catch (PlaywrightException)
        {
            // Fallback: full-page screenshot if map container capture fails.
            return await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Type = ScreenshotType.Jpeg,
                Quality = 85,
                Timeout = 0
            });
        }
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
}
