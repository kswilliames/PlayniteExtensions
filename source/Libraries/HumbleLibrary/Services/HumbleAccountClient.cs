using HumbleLibrary.Models;
using Playnite.SDK;
using Playnite.SDK.Data;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace HumbleLibrary.Services
{
    /// <summary>
    /// Talks to Humble's redesigned site (2026): Ory Kratos login on auth.humblebundle.com, session check at
    /// /api/auth/session-status, and library data from the Purchased tab of /home/library. That tab loads through
    /// the Next.js server action "filterUserLibrary" (a multipart POST). The old JSON APIs (/api/v1/orders) and the
    /// user-home-json-data blob are gone.
    /// </summary>
    public class HumbleAccountClient
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly IWebView webView;
        private const string loginUrl = @"https://auth.humblebundle.com/self-service/login/browser?return_to=https%3A%2F%2Fwww.humblebundle.com%2Fhome%2Flibrary";
        private const string siteUrl = @"https://www.humblebundle.com";
        private const string libraryUrl = @"https://www.humblebundle.com/home/library";
        private const string sessionStatusUrl = @"https://www.humblebundle.com/api/auth/session-status";
        public const string ContentUrlPrefix = @"https://www.humblebundle.com/home/library/content/";
        private const string loginRedirectMarker = "self-service/login/browser";
        // Action id seen 2026-12-08. It is looked up again in the page's scripts on every import, because a site
        // update can change it.
        private const string fallbackFilterActionId = "60cf7d8478a9b642869857102565ad8cc7ba97ab0e";
        private const int pageSize = 200;
        private const int maxPages = 200;
        // Humble throttles parallel page loads; reads go one at a time with this gap.
        private const int requestGapMs = 500;
        private static readonly Regex IdRegex = new Regex("^[A-Za-z0-9-]+$", RegexOptions.Compiled);
        private static readonly Regex ChunkRegex = new Regex(@"/_next/static/chunks/[A-Za-z0-9_\-.~]+\.js", RegexOptions.Compiled);
        private static readonly Regex FilterActionRegex = new Regex(@"createServerReference\)\(""([0-9a-f]{40,44})""[^)]{0,120}""filterUserLibrary""", RegexOptions.Compiled);
        private static readonly Regex ScriptRegex = new Regex(@"<script\b[^>]*>(.*?)</script>", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex PlatformRegex = new Regex(@"""platform"":""([A-Za-z0-9_]+)""", RegexOptions.Compiled);

        public HumbleAccountClient(IWebView webView)
        {
            this.webView = webView;
        }

        public void Login()
        {
            webView.LoadingChanged += (s, e) =>
            {
                var address = webView.GetCurrentAddress() ?? string.Empty;
                if (!e.IsLoading && address.StartsWith(libraryUrl, StringComparison.OrdinalIgnoreCase))
                {
                    webView.Close();
                }
            };

            webView.DeleteDomainCookies(".humblebundle.com");
            webView.DeleteDomainCookies("www.humblebundle.com");
            webView.DeleteDomainCookies("auth.humblebundle.com");
            webView.Navigate(loginUrl);
            webView.OpenDialog();
        }

        public bool GetIsUserLoggedIn()
        {
            webView.NavigateAndWait(sessionStatusUrl);
            var status = webView.GetPageText() ?? string.Empty;
            if (!status.Contains("\"status\""))
            {
                logger.Warn("Humble session check returned an unexpected response.");
                return false;
            }

            return status.Contains("\"authenticated\"");
        }

        /// <summary>
        /// Every content entitlement on the Purchased tab (one per game, book, album or key). When readPlatforms is
        /// set, DRM-free items get their download platforms from their content pages. Those pages are read one at a
        /// time and kept in platformCache by entitlement id, so later imports only read pages for new purchases.
        /// </summary>
        internal List<LibraryItem> GetLibrary(bool readPlatforms, IDictionary<string, List<string>> platformCache, CancellationToken cancellationToken)
        {
            webView.NavigateAndWait(libraryUrl);
            var source = webView.GetPageSource() ?? string.Empty;
            if (source.Contains(loginRedirectMarker) || (webView.GetCurrentAddress() ?? string.Empty).Contains(loginRedirectMarker))
            {
                throw new Exception("User is not authenticated.");
            }

            var cookieHeader = string.Join("; ", (webView.GetCookies() ?? new List<HttpCookie>())
                .Where(c => c?.Domain != null && c.Domain.TrimStart('.').EndsWith("humblebundle.com", StringComparison.OrdinalIgnoreCase))
                .GroupBy(c => c.Name).Select(g => g.First())
                .Select(c => $"{c.Name}={c.Value}"));

            var items = new List<LibraryItem>();
            using (var http = NewHttpClient())
            {
                var actionId = FindFilterActionId(http, source);
                var totalPages = 1;
                for (var page = 1; page <= totalPages && page <= maxPages; page++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (page > 1)
                    {
                        Thread.Sleep(requestGapMs);
                    }

                    var rsc = PostFilter(http, actionId, cookieHeader, page);
                    if (!TryParseLibraryPage(rsc, out var libraryPage))
                    {
                        if (page == 1 && !GetIsUserLoggedIn())
                        {
                            throw new Exception("User is not authenticated.");
                        }

                        throw new Exception($"Humble's library list could not be read (page {page}).");
                    }

                    items.AddRange(libraryPage.results.Where(a => a != null));
                    totalPages = libraryPage.pagination?.totalPages ?? 1;
                }

                items = items.Where(a => !string.IsNullOrEmpty(a.id)).GroupBy(a => a.id).Select(g => g.First()).ToList();
                logger.Info($"Humble library lists {items.Count} items.");
                if (!readPlatforms)
                {
                    return items;
                }

                var read = 0;
                foreach (var item in items.Where(a => a.IsDrmFree))
                {
                    if (platformCache != null && platformCache.TryGetValue(item.id, out var cached) && cached != null)
                    {
                        item.platforms = cached;
                        continue;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    if (read++ > 0)
                    {
                        Thread.Sleep(requestGapMs);
                    }

                    var platforms = GetContentPlatforms(http, cookieHeader, item.id);
                    if (platforms == null)
                    {
                        continue;
                    }

                    item.platforms = platforms;
                    if (platformCache != null)
                    {
                        platformCache[item.id] = platforms;
                    }
                }

                logger.Info($"Humble: read {read} DRM-free content pages.");
            }

            return items;
        }

        /// <summary>
        /// Reads one reply of the filterUserLibrary server action: an RSC stream whose rows look like
        /// 1:{"results":[...],"pagination":{"page":1,"totalPages":7,"totalDocs":1205},"success":true}.
        /// </summary>
        internal static bool TryParseLibraryPage(string rsc, out LibraryPage page)
        {
            page = null;
            if (string.IsNullOrEmpty(rsc))
            {
                return false;
            }

            foreach (var line in rsc.Split('\n'))
            {
                var colon = line.IndexOf(':');
                if (colon < 1 || colon + 1 >= line.Length || line[colon + 1] != '{')
                {
                    continue;
                }

                if (line.IndexOf("\"results\"", colon, StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                if (Serialization.TryFromJson<LibraryPage>(line.Substring(colon + 1), out var parsed) &&
                    parsed?.success == true && parsed.results != null)
                {
                    page = parsed;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// The download platforms on a content page (/home/library/content/{id}). The page is HTML whose data comes
        /// in self.__next_f.push([1,"..."]) scripts: joined, they form an RSC stream, and the row holding the
        /// userLibraryItem lists one download per platform. Only JSON is parsed; nothing from the page is run, and
        /// download links are not read. Returns null when the page can't be read.
        /// </summary>
        internal static List<string> PlatformsFromContentPage(string html)
        {
            if (string.IsNullOrEmpty(html))
            {
                return null;
            }

            var stream = new StringBuilder();
            foreach (Match match in ScriptRegex.Matches(html))
            {
                var script = match.Groups[1].Value;
                var start = script.IndexOf(".push(", StringComparison.Ordinal);
                var end = script.LastIndexOf(')');
                if (start < 0 || end <= start)
                {
                    continue;
                }

                if (Serialization.TryFromJson<List<object>>(script.Substring(start + 6, end - start - 6), out var push) &&
                    push?.Count > 1 && Convert.ToString(push[0]) == "1" && push[1] is string chunk)
                {
                    stream.Append(chunk);
                }
            }

            var row = stream.ToString().Split('\n').FirstOrDefault(a => a.Contains("\"userLibraryItem\""));
            if (row == null)
            {
                return null;
            }

            return PlatformRegex.Matches(row).Cast<Match>()
                .Select(a => a.Groups[1].Value.ToLowerInvariant())
                .Distinct()
                .ToList();
        }

        private static List<string> GetContentPlatforms(HttpClient http, string cookieHeader, string entitlementId)
        {
            if (string.IsNullOrEmpty(entitlementId) || !IdRegex.IsMatch(entitlementId))
            {
                return null;
            }

            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, ContentUrlPrefix + entitlementId))
                {
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    request.Headers.TryAddWithoutValidation("Accept", "text/html");
                    using (var response = http.SendAsync(request).GetAwaiter().GetResult())
                    {
                        var html = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        var platforms = response.IsSuccessStatusCode ? PlatformsFromContentPage(html) : null;
                        if (platforms != null)
                        {
                            return platforms;
                        }

                        logger.Warn($"Humble DRM-free item {entitlementId} could not be read (HTTP {(int)response.StatusCode}); skipped.");
                    }
                }
            }
            catch (Exception e)
            {
                logger.Warn(e, $"Humble DRM-free item {entitlementId} could not be read; skipped.");
            }

            return null;
        }

        private static HttpClient NewHttpClient()
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };

            var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
            return http;
        }

        private static string FindFilterActionId(HttpClient http, string pageSource)
        {
            foreach (var chunk in ChunkRegex.Matches(pageSource).Cast<Match>().Select(m => m.Value).Distinct())
            {
                try
                {
                    var js = http.GetStringAsync(siteUrl + chunk).GetAwaiter().GetResult();
                    var match = FilterActionRegex.Match(js);
                    if (match.Success)
                    {
                        return match.Groups[1].Value;
                    }
                }
                catch (Exception e)
                {
                    logger.Debug($"Humble script {chunk}: {e.Message}");
                }
            }

            logger.Warn("filterUserLibrary action id not found in Humble's scripts; using the last known id.");
            return fallbackFilterActionId;
        }

        /// <summary>
        /// One Purchased-tab page. The body is React's encoding of (previousState, formData): the form fields carry
        /// the "_1_" prefix of the FormData reference "$K1", and the root field "0" must come last, because the
        /// server resolves "$K1" as soon as it reads the root.
        /// </summary>
        private static string PostFilter(HttpClient http, string actionId, string cookieHeader, int page)
        {
            var fields = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("_1_requestId", "1"),
                new KeyValuePair<string, string>("_1_query", ""),
                new KeyValuePair<string, string>("_1_sort", "mostRecent"),
                new KeyValuePair<string, string>("_1_cursor", (pageSize * page).ToString()),
                new KeyValuePair<string, string>("_1_page", page.ToString()),
                new KeyValuePair<string, string>("_1_limit", pageSize.ToString()),
                new KeyValuePair<string, string>("_1_hideRevealed", "false"),
                new KeyValuePair<string, string>("_1_hideExpired", "false"),
                new KeyValuePair<string, string>("_1_dateExpires", ""),
                new KeyValuePair<string, string>("0", "[{\"results\":[],\"pagination\":{\"page\":1,\"totalPages\":1,\"totalDocs\":0},\"success\":true},\"$K1\"]"),
            };

            var boundary = "----PlayniteHumble" + Guid.NewGuid().ToString("N").Substring(0, 16);
            var body = new StringBuilder();
            foreach (var field in fields)
            {
                body.Append("--").Append(boundary).Append("\r\n")
                    .Append("Content-Disposition: form-data; name=\"").Append(field.Key).Append("\"\r\n\r\n")
                    .Append(field.Value).Append("\r\n");
            }

            body.Append("--").Append(boundary).Append("--\r\n");
            using (var request = new HttpRequestMessage(HttpMethod.Post, libraryUrl))
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToString()));
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                request.Headers.TryAddWithoutValidation("Next-Action", actionId);
                request.Headers.TryAddWithoutValidation("Accept", "text/x-component");
                request.Headers.TryAddWithoutValidation("Origin", siteUrl);
                request.Headers.TryAddWithoutValidation("Referer", libraryUrl);
                using (var response = http.SendAsync(request).GetAwaiter().GetResult())
                {
                    var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!response.IsSuccessStatusCode)
                    {
                        logger.Warn($"Humble library page {page}: HTTP {(int)response.StatusCode}");
                    }

                    return text;
                }
            }
        }
    }
}
