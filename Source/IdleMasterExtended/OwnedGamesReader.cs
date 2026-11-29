using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using HtmlAgilityPack;

namespace IdleMasterExtended
{
    public interface IOwnedGamesReader
    {
        Task<SteamReadResult<HashSet<int>>> ReadAsync(string profileUrl, CancellationToken cancellationToken);
    }

    public interface IPrivateGamesReader
    {
        Task<SteamReadResult<HashSet<int>>> ReadPrivateAsync(string profileUrl, CancellationToken cancellationToken);
    }

    /// <summary>Reads ownership and private apps with the browser session; never persists its API token.</summary>
    public sealed class OwnedGamesReader : IOwnedGamesReader, IPrivateGamesReader
    {
        private const string ApiEndpoint = "https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/";
        private const string PrivateApiEndpoint = "https://api.steampowered.com/IAccountPrivateAppsService/GetPrivateAppList/v1/";
        private const int MaximumGames = 100000;
        private const int MaximumProofLoaders = 128;
        private const string InvalidLibrary = "Steam's owned game list could not be verified. Your previous game list has been kept.";
        private const string InvalidPrivateList = "Steam's private game list could not be verified. Your previous game list has been kept.";
        private readonly ICommunityClient community;
        private readonly Func<HttpMessageHandler> transportFactory;
        private readonly SteamRequestBudget requestBudget;
        private readonly Func<TimeSpan> elapsed;
        private readonly Func<string, CancellationToken, Task<SteamReadResult<string>>> webApiTokenProvider;
        private readonly SemaphoreSlim proofGate = new SemaphoreSlim(1, 1);
        private readonly object proofSync = new object();
        private string proofAccount;
        private string proofToken;
        private TimeSpan? proofAt;

        public OwnedGamesReader(ICommunityClient community, Func<HttpMessageHandler> transportFactory = null,
            SteamRequestBudget requestBudget = null, Func<TimeSpan> elapsed = null,
            Func<string, CancellationToken, Task<SteamReadResult<string>>> webApiTokenProvider = null)
        {
            this.community = community ?? throw new ArgumentNullException(nameof(community));
            this.webApiTokenProvider = webApiTokenProvider;
            this.requestBudget = requestBudget ?? (community as SteamHttpClient)?.RequestBudget ?? SteamRequestBudget.Shared;
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            this.elapsed = elapsed ?? (() => stopwatch.Elapsed);
            this.transportFactory = transportFactory ?? (() => new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            });
        }

        public Task<SteamReadResult<HashSet<int>>> ReadAsync(string profileUrl, CancellationToken cancellationToken) =>
            ReadCoreAsync(profileUrl, false, cancellationToken);

        public Task<SteamReadResult<HashSet<int>>> ReadPrivateAsync(string profileUrl, CancellationToken cancellationToken) =>
            ReadCoreAsync(profileUrl, true, cancellationToken);

        private async Task<SteamReadResult<HashSet<int>>> ReadCoreAsync(string profileUrl, bool privateGames, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var listName = privateGames ? "private game list" : "owned game list";
            Uri profile;
            if (!Uri.TryCreate(profileUrl, UriKind.Absolute, out profile) || profile.Scheme != Uri.UriSchemeHttps
                || !profile.IsDefaultPort || !string.IsNullOrEmpty(profile.UserInfo)
                || !string.Equals(profile.Host, "steamcommunity.com", StringComparison.OrdinalIgnoreCase))
                return Failed(privateGames);
            var account = Regex.Match(profile.AbsolutePath, @"^/profiles/([0-9]{17})/?$");
            if (!account.Success || account.Groups[1].Value.All(ch => ch == '0')) return Failed(privateGames);
            var steamId = account.Groups[1].Value;
            var proof = await ReadSessionProofAsync(profile, steamId, privateGames, cancellationToken).ConfigureAwait(false);
            if (!proof.IsSuccess)
                return SteamReadResult<HashSet<int>>.Failed(proof.Status, proof.Message);
            var token = proof.Value;

            // Current official Community transport/token contract:
            // https://cdn.fastly.steamstatic.com/steamcommunity/public/ssr/CFcRBfQR.js
            // https://cdn.fastly.steamstatic.com/steamcommunity/public/ssr/BKJ3hLh4.js
            // Explicit inclusion avoids the profile page's default omission of free subscriptions.
            // Official games route privacy contract: empty request; the verified token identifies its account.
            // https://cdn.fastly.steamstatic.com/steamcommunity/public/ssr/MZknbyKp.js
            var input = privateGames ? new Dictionary<string, object>() : new Dictionary<string, object>
            {
                { "steamid", steamId }, { "include_appinfo", false },
                { "include_played_free_games", true }, { "include_free_sub", true },
                { "skip_unvetted_apps", false }, { "include_family_licenses", true }
            };
            var requestUrl = (privateGames ? PrivateApiEndpoint : ApiEndpoint) + "?access_token=" + Uri.EscapeDataString(token)
                + "&input_json=" + Uri.EscapeDataString(Serializer().Serialize(input)) + "&format=json";
            // The origin is fixed; redirects are rejected before another request can forward the token.
            using (var client = new HttpClient(transportFactory(), true))
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("IdleMasterExtended/1.12");
                // Community and API reads share spacing/cooldowns across sessions and scans.
                // Returning the first transient failure lets the controller schedule recovery.
                await requestBudget.WaitForTurnAsync(cancellationToken).ConfigureAwait(false);
                while (!IsProofFresh(steamId, token))
                {
                    // A longer server cooldown can outlast cached proof before this send.
                    // Renew that proof, then reserve a separately spaced API send.
                    proof = await ReadSessionProofAsync(profile, steamId, privateGames, cancellationToken).ConfigureAwait(false);
                    if (!proof.IsSuccess)
                        return SteamReadResult<HashSet<int>>.Failed(proof.Status, proof.Message);
                    token = proof.Value;
                    requestUrl = (privateGames ? PrivateApiEndpoint : ApiEndpoint) + "?access_token=" + Uri.EscapeDataString(token)
                        + "&input_json=" + Uri.EscapeDataString(Serializer().Serialize(input)) + "&format=json";
                    await requestBudget.WaitForTurnAsync(cancellationToken).ConfigureAwait(false);
                }
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        using (var request = new HttpRequestMessage(HttpMethod.Get, requestUrl))
                        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                        using (var cancelResponse = deadline.Token.Register(() => response.Dispose()))
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            var status = (int)response.StatusCode;
                            requestBudget.ObserveResponse(SteamRequestSurface.LibraryApi, response);
                            if (status == 401) InvalidateProof(steamId, token);
                            // This token is shorter lived than the already verified browser session.
                            // Its rejection is not evidence that remembered Community login expired.
                            if (status == 401 || status == 403 || status == 429 || status == 408 || status >= 500)
                                return SteamReadResult<HashSet<int>>.Failed(SteamReadStatus.TransientFailure, "Steam's " + listName + " is temporarily unavailable. Your saved sign-in has been kept. Try again shortly.");
                            if (!response.IsSuccessStatusCode)
                                return Failed(privateGames);
                            IEnumerable<string> results;
                            if (!response.Headers.TryGetValues("x-eresult", out results)
                                || results.Count() != 1 || results.Single().Trim() != "1")
                                return Failed(privateGames);
                            var content = await SteamHttpClient.ReadContentAsync(response.Content, SteamHttpClient.DefaultResponseLimit, deadline.Token).ConfigureAwait(false);
                            return content.IsSuccess ? (privateGames ? ParsePrivateGames(content.Value) : ParseGames(content.Value))
                                : SteamReadResult<HashSet<int>>.Failed(content.Status, content.Message);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        requestBudget.Report(SteamRequestSurface.LibraryApi, SteamRequestFailure.TimedOut);
                        return SteamReadResult<HashSet<int>>.Failed(SteamReadStatus.TransientFailure, "Steam's " + listName + " took too long to respond. Try again shortly.");
                    }
                    catch (HttpRequestException)
                    {
                        requestBudget.Report(SteamRequestSurface.LibraryApi, SteamRequestFailure.NetworkUnavailable);
                        return SteamReadResult<HashSet<int>>.Failed(SteamReadStatus.TransientFailure, "Steam's " + listName + " could not be reached. Try again shortly.");
                    }
                    catch (IOException)
                    {
                        requestBudget.Report(SteamRequestSurface.LibraryApi, SteamRequestFailure.Interrupted);
                        return SteamReadResult<HashSet<int>>.Failed(SteamReadStatus.TransientFailure, "Steam's " + listName + " was interrupted. Try again shortly.");
                    }
                }
            }
        }

        private async Task<SteamReadResult<string>> ReadSessionProofAsync(Uri profile, string steamId,
            bool privateGames, CancellationToken cancellationToken)
        {
            await proofGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (proofSync)
                {
                    var now = elapsed();
                    if (proofAccount == steamId && proofAt.HasValue && now >= proofAt.Value
                        && now - proofAt.Value < TimeSpan.FromMinutes(2))
                        return SteamReadResult<string>.Succeeded(proofToken);
                    // A new account, expired proof or failed replacement cannot inherit old proof.
                    proofAccount = proofToken = null;
                    proofAt = null;
                }
                var url = profile.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/games/?tab=all&l=english";
                var bounded = community as IBoundedCommunityClient;
                var page = bounded == null ? await community.GetAsync(url, cancellationToken).ConfigureAwait(false)
                    : await bounded.GetAsync(url, SteamHttpClient.MaximumResponseLimit, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!page.IsSuccess) return SteamReadResult<string>.Failed(page.Status, page.Message);
                string token;
                var status = TrySessionProof(page.Value, steamId, out token);
                cancellationToken.ThrowIfCancellationRequested();
                if (status != SteamReadStatus.Success)
                    return SteamReadResult<string>.Failed(status,
                        status == SteamReadStatus.LoginRequired ? "Sign in to the same Steam account again to continue." : privateGames ? InvalidPrivateList : InvalidLibrary);
                if (token == null)
                {
                    // Current Steam pages no longer embed an API token. The authenticated
                    // browser session supplies its existing Community access token only after
                    // this page proves the same account owns the requested profile.
                    if (webApiTokenProvider == null)
                        return SteamReadResult<string>.Failed(SteamReadStatus.MalformedPage, privateGames ? InvalidPrivateList : InvalidLibrary);
                    var supplied = await webApiTokenProvider(steamId, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (supplied == null)
                        return SteamReadResult<string>.Failed(SteamReadStatus.MalformedPage, privateGames ? InvalidPrivateList : InvalidLibrary);
                    if (!supplied.IsSuccess) return supplied;
                    token = supplied.Value;
                    if (!IsValidToken(token))
                        return SteamReadResult<string>.Failed(SteamReadStatus.MalformedPage, privateGames ? InvalidPrivateList : InvalidLibrary);
                }
                lock (proofSync)
                {
                    proofAccount = steamId;
                    proofToken = token;
                    proofAt = elapsed();
                }
                return SteamReadResult<string>.Succeeded(token);
            }
            finally { proofGate.Release(); }
        }

        private void InvalidateProof(string steamId, string token)
        {
            lock (proofSync)
            {
                // A delayed failure from an older request must not discard newer account proof.
                if (proofAccount != steamId || proofToken != token) return;
                proofAccount = proofToken = null;
                proofAt = null;
            }
        }

        private bool IsProofFresh(string steamId, string token)
        {
            lock (proofSync)
            {
                var now = elapsed();
                return proofAccount == steamId && proofToken == token && proofAt.HasValue
                    && now >= proofAt.Value && now - proofAt.Value < TimeSpan.FromMinutes(2);
            }
        }

        private static SteamReadStatus TrySessionProof(string html, string steamId, out string token)
        {
            token = null;
            try
            {
                var document = new HtmlDocument();
                document.LoadHtml(html ?? string.Empty);
                var node = document.DocumentNode.SelectSingleNode("//script[@id='valve-ssr-data' and @type='application/json']");
                if (node == null) return SteamReadStatus.MalformedPage;
                var root = Object(Serializer().DeserializeObject(node.InnerText));
                object value;
                var user = root != null && root.TryGetValue("UserConfig", out value) ? Object(value) : null;
                if (user == null) return SteamReadStatus.MalformedPage;
                var identity = AccountStatus(user, steamId);
                if (identity != SteamReadStatus.Success) return identity;
                var loaders = root.TryGetValue("loaderData", out value) ? value as object[] : null;
                if (loaders == null || loaders.Length == 0 || loaders.Length > MaximumProofLoaders)
                    return SteamReadStatus.MalformedPage;
                var hasTemplate = false;
                var hasOwnProfile = false;
                string embeddedToken = null;
                foreach (var loaderValue in loaders)
                {
                    // Routes can insert or reorder loaders. Recognize only top-level proof
                    // fields; nested per-game data is never a source of account credentials.
                    var loader = DecodedObject(loaderValue);
                    if (loader == null) continue;
                    var hasToken = loader.ContainsKey("strWebAPIToken");
                    var isTemplate = hasToken || (loader.ContainsKey("header") && loader.ContainsKey("currentUserLinkDetails"));
                    var isOwnProfile = loader.ContainsKey("bOwnProfile");
                    if (!isTemplate && !isOwnProfile) continue;
                    identity = AccountStatus(loader, steamId);
                    if (identity != SteamReadStatus.Success) return identity;
                    if (isTemplate)
                    {
                        // Even matching duplicates are ambiguous route evidence. Never pick
                        // the first or last token while silently ignoring another candidate.
                        if (hasTemplate) return SteamReadStatus.MalformedPage;
                        hasTemplate = true;
                        if (hasToken)
                        {
                            embeddedToken = loader["strWebAPIToken"] as string;
                            if (!IsValidToken(embeddedToken)) return SteamReadStatus.MalformedPage;
                        }
                    }
                    if (isOwnProfile)
                    {
                        if (hasOwnProfile) return SteamReadStatus.MalformedPage;
                        hasOwnProfile = true;
                        value = loader["bOwnProfile"];
                        if (!(value is bool)) return SteamReadStatus.MalformedPage;
                        if (!(bool)value) return SteamReadStatus.LoginRequired;
                    }
                }
                if (!hasTemplate || !hasOwnProfile) return SteamReadStatus.MalformedPage;
                var config = root.TryGetValue("Config", out value) ? Object(value) : null;
                if (config != null && config.TryGetValue("WEBAPI_BASE_URL", out value))
                {
                    Uri configured;
                    if (!(value is string) || !Uri.TryCreate((string)value, UriKind.Absolute, out configured)
                        || configured.Scheme != Uri.UriSchemeHttps || !configured.IsDefaultPort
                        || !string.Equals(configured.Host, "api.steampowered.com", StringComparison.OrdinalIgnoreCase)
                        || !string.IsNullOrEmpty(configured.UserInfo) || configured.AbsolutePath != "/"
                        || !string.IsNullOrEmpty(configured.Query) || !string.IsNullOrEmpty(configured.Fragment))
                        return SteamReadStatus.MalformedPage;
                }
                token = embeddedToken;
                return SteamReadStatus.Success;
            }
            catch (ArgumentException) { return SteamReadStatus.MalformedPage; }
            catch (InvalidOperationException) { return SteamReadStatus.MalformedPage; }
        }

        private static SteamReadResult<HashSet<int>> ParseGames(string json)
        {
            try
            {
                var root = Object(Serializer().DeserializeObject(json));
                object value;
                var response = root != null && root.TryGetValue("response", out value) ? Object(value) : null;
                int count;
                if (response == null || !response.TryGetValue("game_count", out value) || !Integer(value, out count)
                    || count < 0 || count > MaximumGames) return Failed();
                var games = response.TryGetValue("games", out value) ? value as object[] : null;
                if (games == null || games.Length > MaximumGames) return Failed();
                var apps = new HashSet<int>();
                var shared = 0;
                foreach (var item in games)
                {
                    var game = Object(item);
                    int appId;
                    if (game == null || !game.TryGetValue("appid", out value) || !Integer(value, out appId)
                        || appId <= 0 || !apps.Add(appId)) return Failed();
                    if (game.TryGetValue("family_shared", out value))
                    {
                        if (!(value is bool)) return Failed();
                        if ((bool)value) shared++;
                    }
                }
                // Valve's inclusive response counts permanent games separately from appended
                // family licenses. Keep shared apps in the set so they are never falsely excluded.
                return count == games.Length - shared ? SteamReadResult<HashSet<int>>.Succeeded(apps) : Failed();
            }
            catch (ArgumentException) { return Failed(); }
            catch (InvalidOperationException) { return Failed(); }
        }

        private static SteamReadResult<HashSet<int>> ParsePrivateGames(string json)
        {
            try
            {
                var root = Object(Serializer().DeserializeObject(json));
                object value;
                var response = root != null && root.TryGetValue("response", out value) ? Object(value) : null;
                var privateApps = response != null && response.TryGetValue("private_apps", out value) ? Object(value) : null;
                if (privateApps == null) return Failed(true);
                // A present protobuf message can omit its empty repeated field. A missing
                // response/message is not evidence that the account has no private games.
                if (!privateApps.TryGetValue("appids", out value))
                    return SteamReadResult<HashSet<int>>.Succeeded(new HashSet<int>());
                var appIds = value as object[];
                if (appIds == null || appIds.Length > MaximumGames) return Failed(true);
                var apps = new HashSet<int>();
                foreach (var item in appIds)
                {
                    int appId;
                    if (item is int) appId = (int)item;
                    else if (item is long && (long)item > 0 && (long)item <= int.MaxValue) appId = (int)(long)item;
                    else return Failed(true);
                    if (appId <= 0 || !apps.Add(appId)) return Failed(true);
                }
                return SteamReadResult<HashSet<int>>.Succeeded(apps);
            }
            catch (ArgumentException) { return Failed(true); }
            catch (InvalidOperationException) { return Failed(true); }
        }

        private static SteamReadStatus AccountStatus(Dictionary<string, object> data, string expected)
        {
            object value;
            if (!data.TryGetValue("steamid", out value)) return SteamReadStatus.MalformedPage;
            var actual = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (actual == "0" || actual == "00000000000000000") return SteamReadStatus.LoginRequired;
            if (!Regex.IsMatch(actual ?? string.Empty, @"^[0-9]{17}$")) return SteamReadStatus.MalformedPage;
            return string.Equals(actual, expected, StringComparison.Ordinal)
                ? SteamReadStatus.Success : SteamReadStatus.LoginRequired;
        }

        private static bool Integer(object value, out int number)
        {
            return int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out number);
        }

        private static Dictionary<string, object> Object(object value) => value as Dictionary<string, object>;

        private static bool IsValidToken(string value) =>
            value != null && value.Length > 0 && value.Length <= 16384 && !value.Any(char.IsWhiteSpace);

        private static Dictionary<string, object> DecodedObject(object value)
        {
            return value is string ? Object(Serializer().DeserializeObject((string)value)) : Object(value);
        }

        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer
        {
            MaxJsonLength = SteamHttpClient.MaximumResponseLimit, RecursionLimit = 100
        };

        private static SteamReadResult<HashSet<int>> Failed(bool privateGames = false) =>
            SteamReadResult<HashSet<int>>.Failed(SteamReadStatus.MalformedPage, privateGames ? InvalidPrivateList : InvalidLibrary);
    }
}
