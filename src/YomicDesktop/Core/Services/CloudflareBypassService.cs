using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Yomic.Core.Helpers;

namespace Yomic.Core.Services
{
    public sealed class BypassCookie
    {
        public string Name { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
        public string Domain { get; set; } = string.Empty;
        public string? Path { get; set; } = "/";
        public bool? Secure { get; set; }
        public bool? HttpOnly { get; set; }
        public double? Expires { get; set; }
    }

    /// <summary>
    /// Native Microsoft Edge WebView2 Cloudflare &amp; anti-bot verification service.
    /// Eliminates the ~150 MB PuppeteerSharp Chromium runtime download and uses the
    /// Windows-bundled WebView2 engine for instant interactive &amp; silent clearance.
    /// </summary>
    public class CloudflareBypassService
    {
        private static readonly Lazy<CloudflareBypassService> _lazyInstance = new(() => new CloudflareBypassService());
        public static CloudflareBypassService Instance => _lazyInstance.Value;
        public static bool IsInstanceCreated => _lazyInstance.IsValueCreated;

        private static CoreWebView2Environment? _sharedEnv;
        private static readonly SemaphoreSlim _envLock = new(1, 1);
        private readonly SemaphoreSlim _windowLock = new(1, 1);
        private readonly object _cookieLock = new();
        private readonly List<BypassCookie> _savedCookieParams = new();
        private string? _userAgent;

        public IReadOnlyList<BypassCookie> SavedCookies
        {
            get
            {
                lock (_cookieLock)
                {
                    return _savedCookieParams.ToList();
                }
            }
        }

        public string? BypassUserAgent => _userAgent;

        public event Action<string>? OnStatusUpdate;

        public bool HasPreSolvedCookies
        {
            get
            {
                lock (_cookieLock)
                {
                    return _savedCookieParams.Count > 0;
                }
            }
        }

        public bool HasPreSolvedCookiesFor(string url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var targetUri))
                return false;

            lock (_cookieLock)
            {
                return _savedCookieParams.Any(c =>
                    UrlSecurityHelper.CookieMatchesRequest(targetUri, c.Domain, c.Secure ?? false));
            }
        }

        internal void MergeCookiesForHost(string host, BypassCookie[] newCookies)
        {
            Uri.TryCreate($"https://{host.Trim().TrimStart('.')}/", UriKind.Absolute, out var hostUri);
            var incomingKeys = new HashSet<(string Name, string Domain)>();
            foreach (var c in newCookies)
            {
                string normDom = (c.Domain ?? host).Trim().TrimStart('.').ToLowerInvariant();
                incomingKeys.Add(((c.Name ?? string.Empty).ToLowerInvariant(), normDom));
            }

            lock (_cookieLock)
            {
                _savedCookieParams.RemoveAll(existing =>
                {
                    string existingNorm = (existing.Domain ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
                    if (string.IsNullOrEmpty(existingNorm)) return false;

                    if (existingNorm.Equals(host, StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (hostUri != null && UrlSecurityHelper.CookieMatchesRequest(hostUri, existing.Domain, false))
                        return true;
                    if (incomingKeys.Contains(((existing.Name ?? string.Empty).ToLowerInvariant(), existingNorm)))
                        return true;
                    return false;
                });

                foreach (var c in newCookies)
                {
                    _savedCookieParams.Add(new BypassCookie
                    {
                        Name = c.Name,
                        Value = c.Value,
                        Domain = string.IsNullOrWhiteSpace(c.Domain) ? host : c.Domain,
                        Path = c.Path,
                        Secure = c.Secure,
                        HttpOnly = c.HttpOnly,
                        Expires = c.Expires
                    });
                }
            }
        }

        private static async Task<CoreWebView2Environment> GetOrCreateEnvironmentAsync()
        {
            if (_sharedEnv != null) return _sharedEnv;
            await _envLock.WaitAsync();
            try
            {
                if (_sharedEnv != null) return _sharedEnv;
                string userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "YomicV2",
                    "WebView2VerifyData");
                Directory.CreateDirectory(userDataFolder);
                var options = new CoreWebView2EnvironmentOptions("--disable-background-timer-throttling --disable-renderer-backgrounding");
                _sharedEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder, options);
                return _sharedEnv;
            }
            finally
            {
                _envLock.Release();
            }
        }

        public async Task<(string UserAgent, Dictionary<string, string> Cookies)> GetTokensAsync(string url)
        {
            if (!UrlSecurityHelper.IsSafePublicHttpUrl(url, out var targetUri) || targetUri == null)
            {
                throw new InvalidOperationException($"Unsafe URL blocked: {url}");
            }

            if (HasPreSolvedCookiesFor(url))
            {
                var cached = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                lock (_cookieLock)
                {
                    foreach (var c in _savedCookieParams.Where(c => UrlSecurityHelper.CookieMatchesRequest(targetUri, c.Domain, c.Secure ?? false)))
                    {
                        cached[c.Name] = c.Value;
                    }
                }
                return (_userAgent ?? string.Empty, cached);
            }

            var (_, ua, cookies) = await RunWebViewSessionAsync(url, interactive: false, waitForSelector: null, timeout: TimeSpan.FromSeconds(25));
            return (ua, cookies);
        }

        public async Task<string> GetContentAsync(string url, string? waitForSelector = null)
        {
            if (!UrlSecurityHelper.IsSafePublicHttpUrl(url, out _))
            {
                throw new InvalidOperationException($"Unsafe URL blocked: {url}");
            }

            var (html, _, _) = await RunWebViewSessionAsync(url, interactive: false, waitForSelector: waitForSelector, timeout: TimeSpan.FromSeconds(30));
            return html;
        }

        public async Task<(string UserAgent, Dictionary<string, string> Cookies)> SolveInteractiveAsync(string url)
        {
            if (!UrlSecurityHelper.IsSafePublicHttpUrl(url, out _))
            {
                throw new InvalidOperationException($"Unsafe URL blocked: {url}");
            }

            OnStatusUpdate?.Invoke("Opening native WebView2 verification window...");
            var (_, ua, cookies) = await RunWebViewSessionAsync(url, interactive: true, waitForSelector: null, timeout: TimeSpan.FromMinutes(3));
            return (ua, cookies);
        }

        private async Task<(string Html, string UserAgent, Dictionary<string, string> Cookies)> RunWebViewSessionAsync(
            string url,
            bool interactive,
            string? waitForSelector,
            TimeSpan timeout)
        {
            var app = Application.Current;
            if (app == null)
            {
                return (string.Empty, _userAgent ?? string.Empty, new Dictionary<string, string>());
            }

            await _windowLock.WaitAsync();
            try
            {
                var tcs = new TaskCompletionSource<(string Html, string UserAgent, Dictionary<string, string> Cookies)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);

                await app.Dispatcher.InvokeAsync(() =>
                {
                    try
                    {
                        var win = CreateSessionWindow(url, interactive, waitForSelector, timeout, tcs);
                        win.Show();
                    }
                    catch (Exception ex)
                    {
                        LogService.Error("CloudflareBypass", $"Failed to open WebView2 verification window: {ex.Message}");
                        tcs.TrySetResult((string.Empty, _userAgent ?? string.Empty, new Dictionary<string, string>()));
                    }
                });

                return await tcs.Task;
            }
            finally
            {
                _windowLock.Release();
            }
        }

        private Window CreateSessionWindow(
            string url,
            bool interactive,
            string? waitForSelector,
            TimeSpan timeout,
            TaskCompletionSource<(string Html, string UserAgent, Dictionary<string, string> Cookies)> tcs)
        {
            Uri.TryCreate(url, UriKind.Absolute, out var targetUri);
            string host = targetUri?.Host ?? string.Empty;

            var win = new Window
            {
                Title = interactive ? $"Verifikasi Cloudflare — {host}" : "Yomic Background Check",
                Width = 980,
                Height = 720,
                MinWidth = 640,
                MinHeight = 480,
                Background = new SolidColorBrush(Color.FromRgb(16, 16, 16)),
                WindowStartupLocation = interactive ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual,
                ShowInTaskbar = interactive,
                ShowActivated = interactive
            };

            if (interactive && Application.Current?.MainWindow is Window owner && owner.IsLoaded)
            {
                win.Owner = owner;
            }

            if (!interactive)
            {
                win.Left = -32000;
                win.Top = -32000;
            }

            var rootGrid = new Grid();
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var webView = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(255, 16, 16, 16) };
            bool completed = false;
            bool polling = false;
            DateTime startedUtc = DateTime.UtcNow;

            var pollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };

            async Task CaptureAndCloseAsync(bool grabHtml)
            {
                if (completed) return;
                completed = true;
                pollTimer.Stop();

                string html = string.Empty;
                string ua = _userAgent ?? string.Empty;
                var cookieDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    var coreWv = webView.CoreWebView2;
                    if (coreWv != null)
                    {
                        var uaRaw = await coreWv.ExecuteScriptAsync("navigator.userAgent");
                        if (!string.IsNullOrWhiteSpace(uaRaw))
                        {
                            ua = JsonSerializer.Deserialize<string>(uaRaw) ?? ua;
                            if (!string.IsNullOrWhiteSpace(ua)) _userAgent = ua;
                        }

                        var rawCookies = await coreWv.CookieManager.GetCookiesAsync(url);
                        var captured = new List<BypassCookie>();
                        foreach (var c in rawCookies)
                        {
                            if (string.IsNullOrWhiteSpace(c.Name)) continue;
                            cookieDict[c.Name] = c.Value ?? string.Empty;
                            captured.Add(new BypassCookie
                            {
                                Name = c.Name,
                                Value = c.Value ?? string.Empty,
                                Domain = string.IsNullOrWhiteSpace(c.Domain) ? host : c.Domain,
                                Path = c.Path,
                                Secure = c.IsSecure,
                                HttpOnly = c.IsHttpOnly,
                                Expires = c.Expires != default ? new DateTimeOffset(c.Expires).ToUnixTimeSeconds() : null
                            });
                        }
                        if (captured.Count > 0 && !string.IsNullOrEmpty(host))
                        {
                            MergeCookiesForHost(host, captured.ToArray());
                        }

                        if (grabHtml)
                        {
                            var htmlRaw = await coreWv.ExecuteScriptAsync("document.documentElement ? document.documentElement.outerHTML : ''");
                            if (!string.IsNullOrWhiteSpace(htmlRaw))
                            {
                                html = JsonSerializer.Deserialize<string>(htmlRaw) ?? string.Empty;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogService.Warning("CloudflareBypass", $"Capture session cookies/HTML failed: {ex.Message}");
                }
                finally
                {
                    try { webView.Dispose(); } catch { }
                    try { win.Close(); } catch { }
                    tcs.TrySetResult((html, ua, cookieDict));
                }
            }

            if (interactive)
            {
                var headerBorder = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(24, 24, 27)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(39, 39, 42)),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(14, 10, 14, 10)
                };
                var headerPanel = new DockPanel { LastChildFill = true };

                var doneBtn = new Button
                {
                    Content = "Selesai & Simpan",
                    Padding = new Thickness(14, 6, 14, 6),
                    Margin = new Thickness(10, 0, 0, 0),
                    Background = new SolidColorBrush(Color.FromRgb(244, 244, 245)),
                    Foreground = new SolidColorBrush(Color.FromRgb(9, 9, 11)),
                    FontWeight = FontWeights.SemiBold,
                    BorderThickness = new Thickness(0),
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                doneBtn.Click += async (_, _) => await CaptureAndCloseAsync(grabHtml: false);
                DockPanel.SetDock(doneBtn, Dock.Right);
                headerPanel.Children.Add(doneBtn);

                var infoText = new TextBlock
                {
                    Text = "Selesaikan verifikasi Cloudflare di bawah. Jendela akan tertutup otomatis setelah lolos, atau klik \"Selesai & Simpan\".",
                    Foreground = new SolidColorBrush(Color.FromRgb(228, 228, 231)),
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                };
                headerPanel.Children.Add(infoText);
                headerBorder.Child = headerPanel;
                Grid.SetRow(headerBorder, 0);
                rootGrid.Children.Add(headerBorder);
            }

            Grid.SetRow(webView, 1);
            rootGrid.Children.Add(webView);
            win.Content = rootGrid;

            pollTimer.Tick += async (_, _) =>
            {
                if (completed || polling) return;
                if (DateTime.UtcNow - startedUtc >= timeout)
                {
                    await CaptureAndCloseAsync(grabHtml: !interactive);
                    return;
                }
                var coreWv = webView.CoreWebView2;
                if (coreWv == null) return;

                polling = true;
                try
                {
                    string checkJs = string.IsNullOrWhiteSpace(waitForSelector)
                        ? "(() => { const t = (document.title || '').toLowerCase(); const b = (document.body?.innerText || '').toLowerCase(); const blocked = t.includes('just a moment') || t.includes('attention required') || b.includes('checking your browser') || b.includes('verify you are human'); return document.readyState === 'complete' && !blocked && (document.body?.innerHTML?.length || 0) > 200; })()"
                        : $"(() => {{ const t = (document.title || '').toLowerCase(); const blocked = t.includes('just a moment') || t.includes('attention required'); return !blocked && !!document.querySelector({JsonSerializer.Serialize(waitForSelector)}); }})()";

                    var readyRaw = await coreWv.ExecuteScriptAsync(checkJs);
                    bool isReady = string.Equals(readyRaw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
                    if (isReady)
                    {
                        var cookies = await coreWv.CookieManager.GetCookiesAsync(url);
                        bool hasCfClearance = cookies.Any(c => string.Equals(c.Name, "cf_clearance", StringComparison.OrdinalIgnoreCase));
                        // In interactive mode, close immediately once cf_clearance is present OR page cleared after >= 3s
                        if (!interactive || hasCfClearance || (DateTime.UtcNow - startedUtc).TotalSeconds >= 3.5)
                        {
                            await CaptureAndCloseAsync(grabHtml: !interactive);
                        }
                    }
                }
                catch { }
                finally
                {
                    polling = false;
                }
            };

            win.Loaded += async (_, _) =>
            {
                pollTimer.Start();
                try
                {
                    var env = await GetOrCreateEnvironmentAsync();
                    if (completed) return;
                    await webView.EnsureCoreWebView2Async(env);
                    if (completed || webView.CoreWebView2 == null) return;

                    var coreWv = webView.CoreWebView2;
                    coreWv.Settings.IsStatusBarEnabled = false;
                    coreWv.IsMuted = !interactive;
                    coreWv.NewWindowRequested += (_, args) => args.Handled = true;
                    coreWv.DownloadStarting += (_, args) => args.Cancel = true;
                    coreWv.NavigationStarting += (_s, args) =>
                    {
                        if (!string.IsNullOrWhiteSpace(args.Uri) &&
                            !string.Equals(args.Uri, "about:blank", StringComparison.OrdinalIgnoreCase) &&
                            !UrlSecurityHelper.IsSafePublicHttpUrl(args.Uri, out _))
                        {
                            args.Cancel = true;
                        }
                    };
                    coreWv.ProcessFailed += async (_, _) => await CaptureAndCloseAsync(grabHtml: false);

                    // Inject any previously solved cookies for this host before navigating
                    if (targetUri != null)
                    {
                        BypassCookie[] existing;
                        lock (_cookieLock)
                        {
                            existing = _savedCookieParams
                                .Where(c => UrlSecurityHelper.CookieMatchesRequest(targetUri, c.Domain, c.Secure ?? false))
                                .ToArray();
                        }
                        foreach (var c in existing)
                        {
                            try
                            {
                                var wvCookie = coreWv.CookieManager.CreateCookie(c.Name, c.Value, c.Domain, string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path);
                                wvCookie.IsSecure = c.Secure ?? true;
                                wvCookie.IsHttpOnly = c.HttpOnly ?? false;
                                coreWv.CookieManager.AddOrUpdateCookie(wvCookie);
                            }
                            catch { }
                        }
                    }

                    coreWv.Navigate(url);
                }
                catch (Exception ex)
                {
                    LogService.Error("CloudflareBypass", $"WebView2 session init error: {ex.Message}");
                    await CaptureAndCloseAsync(grabHtml: false);
                }
            };

            win.Closing += (_, _) =>
            {
                if (!completed)
                {
                    completed = true;
                    pollTimer.Stop();
                    try { webView.Dispose(); } catch { }
                    tcs.TrySetResult((string.Empty, _userAgent ?? string.Empty, new Dictionary<string, string>()));
                }
            };

            return win;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
