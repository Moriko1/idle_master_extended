using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IdleMasterExtended.Tests
{
    internal static class OwnedGamesTests
    {
        private const string SteamId = "76561198000000001";
        private const string Profile = "https://steamcommunity.com/profiles/" + SteamId;
        private const string Token = "synthetic-token";
        private static JavaScriptSerializer Json() => new JavaScriptSerializer();

        public static async Task RunAllAsync()
        {
            await InclusiveRequestAndFamilyCountsAreVerified();
            await IdentityAndTokenProofIsRequired();
            await ProofRecordsCanBeReorderedAndDecoded();
            await ModernProofUsesVerifiedBrowserToken();
            await ModernProofFailuresNeverUseApi();
            await ModernProofDoesNotCrossAccounts();
            await IncompleteAndErrorRepliesAreRejected();
            await ApiFailuresPreserveTheVerifiedSession();
            await CommunityAndApiReadsShareTheBudget();
            await SuccessfulProofIsSharedButApiResultsStayFresh();
            await CacheIsAccountBoundAndFailuresAreNotCached();
            await RejectedApiTokenRequiresFreshProof();
            await ConcurrentReadersFetchOneProof();
            await ApiCancellationPropagates();
        }

        private static async Task ApiFailuresPreserveTheVerifiedSession()
        {
            foreach (var code in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, (HttpStatusCode)429, HttpStatusCode.InternalServerError })
            {
                var handler = new ApiHandler((request, token) => Task.FromResult(new HttpResponseMessage(code)));
                var read = await new OwnedGamesReader(new FakeCommunity(Page(Proof())), () => handler, CommunityReadTests.NewBudget())
                    .ReadAsync(Profile, CancellationToken.None);
                Require(read.Status == SteamReadStatus.TransientFailure && read.Value == null && handler.Calls == 1,
                    "An API token rejection, throttle or outage retried immediately or invalidated verified Community login.");
            }
        }

        private static async Task CommunityAndApiReadsShareTheBudget()
        {
            var clock = new FakeSteamRequestClock();
            var budget = new SteamRequestBudget(clock);
            var sends = new List<TimeSpan>();
            var communityHandler = new ApiHandler((request, token) =>
            {
                sends.Add(clock.Elapsed);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Page(Proof())) });
            });
            var apiCalls = 0;
            using (var community = new SteamHttpClient(communityHandler, requestBudget: budget))
            {
                var reader = new OwnedGamesReader(community, () => new ApiHandler((request, token) =>
                {
                    sends.Add(clock.Elapsed);
                    apiCalls++;
                    if (apiCalls == 1)
                    {
                        var response = new HttpResponseMessage((HttpStatusCode)429);
                        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(125));
                        return Task.FromResult(response);
                    }
                    return Task.FromResult(Reply("{\"response\":{\"private_apps\":{}}}"));
                }), elapsed: () => clock.Elapsed);
                var first = await reader.ReadAsync(Profile, CancellationToken.None);
                Require(first.Status == SteamReadStatus.TransientFailure && first.Value == null && apiCalls == 1,
                    "A failed library API read published ownership data or retried internally.");
                var second = await reader.ReadPrivateAsync(Profile, CancellationToken.None);
                Require(second.IsSuccess && second.Value.Count == 0, "A later privacy read could not recover using refreshed session proof.");
            }
            Require(sends.SequenceEqual(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(127), TimeSpan.FromSeconds(128) }),
                "Community, owned and private reads failed to share spacing and a longer API Retry-After cooldown.");
        }

        private static async Task SuccessfulProofIsSharedButApiResultsStayFresh()
        {
            var age = TimeSpan.Zero;
            var community = new FakeCommunity(Page(Proof()));
            var apiCalls = 0;
            var reader = new OwnedGamesReader(community, () => new ApiHandler((request, token) =>
            {
                apiCalls++;
                return Task.FromResult(ApiListReply(request));
            }), CommunityReadTests.NewBudget(), () => age);
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).IsSuccess, "The initial privacy proof failed.");
            Require((await reader.ReadAsync(Profile + "/", CancellationToken.None)).IsSuccess, "Canonical-account proof could not serve the ownership read.");
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).IsSuccess, "Repeated privacy verification failed.");
            age = TimeSpan.FromSeconds(119);
            Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess, "A still-fresh ownership proof failed.");
            Require(community.ReadCount == 1 && apiCalls == 4,
                "Fresh SSR proof was downloaded again or an API privacy/ownership result was cached.");
            age = TimeSpan.FromMinutes(2);
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).IsSuccess && community.ReadCount == 2 && apiCalls == 5,
                "Proof older than two monotonic minutes was reused.");
        }

        private static async Task CacheIsAccountBoundAndFailuresAreNotCached()
        {
            var community = new FakeCommunity(Page(Proof()));
            var calls = 0;
            var reader = new OwnedGamesReader(community, () => new ApiHandler((request, token) =>
            {
                calls++;
                return Task.FromResult(ApiListReply(request));
            }), CommunityReadTests.NewBudget());
            Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess, "Initial account proof failed.");
            var different = Proof();
            var otherId = "76561198000000002";
            ((Dictionary<string, object>)different["UserConfig"])["steamid"] = otherId;
            ChangeLoader(different, 0, loader => loader["steamid"] = otherId);
            ChangeLoader(different, 1, loader => loader["steamid"] = otherId);
            community.Response = () => SteamReadResult<string>.Succeeded(Page(different));
            Require((await reader.ReadPrivateAsync("https://steamcommunity.com/profiles/" + otherId, CancellationToken.None)).IsSuccess
                && community.ReadCount == 2 && calls == 2, "A different account inherited cached SSR proof.");
            foreach (var status in new[] { SteamReadStatus.TransientFailure, SteamReadStatus.MalformedPage, SteamReadStatus.LoginRequired })
            {
                community = new FakeCommunity(Page(Proof())) { Response = () => SteamReadResult<string>.Failed(status, "Synthetic failure") };
                var handler = new ApiHandler((request, token) => Task.FromResult(ApiListReply(request)));
                reader = new OwnedGamesReader(community, () => handler, CommunityReadTests.NewBudget());
                var first = await reader.ReadPrivateAsync(Profile, CancellationToken.None);
                Require(first.Status == status && handler.Calls == 0, "Failed Community proof sent an API token.");
                community.Response = null;
                var second = await reader.ReadAsync(Profile, CancellationToken.None);
                Require(second.IsSuccess && community.ReadCount == 2 && handler.Calls == 1,
                    "A transient, malformed or logged-out Community result was cached.");
            }
            community = new FakeCommunity(Page(Proof()))
                { Response = () => SteamReadResult<string>.Succeeded("<html>Unexpected SSR layout</html>") };
            var malformedHandler = new ApiHandler((request, token) => Task.FromResult(ApiListReply(request)));
            reader = new OwnedGamesReader(community, () => malformedHandler, CommunityReadTests.NewBudget());
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).Status == SteamReadStatus.MalformedPage
                && malformedHandler.Calls == 0, "Malformed successful HTML supplied cached session proof.");
            community.Response = null;
            Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess && community.ReadCount == 2,
                "Malformed successful HTML was cached instead of reading a corrected SSR page.");
        }

        private static async Task RejectedApiTokenRequiresFreshProof()
        {
            var community = new FakeCommunity(Page(Proof()));
            var calls = 0;
            var reader = new OwnedGamesReader(community, () => new ApiHandler((request, token) =>
            {
                calls++;
                return Task.FromResult(calls == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : ApiListReply(request));
            }), CommunityReadTests.NewBudget());
            var first = await reader.ReadPrivateAsync(Profile, CancellationToken.None);
            Require(first.Status == SteamReadStatus.TransientFailure && first.Value == null && community.ReadCount == 1 && calls == 1,
                "An API token rejection lost saved login or retried internally.");
            Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess && community.ReadCount == 2 && calls == 2,
                "An API-rejected token survived in the SSR proof cache.");
        }

        private static async Task ConcurrentReadersFetchOneProof()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var community = new FakeCommunity(Page(Proof())) { BeforeRead = token => release.Task };
            var calls = 0;
            var reader = new OwnedGamesReader(community, () => new ApiHandler((request, token) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(ApiListReply(request));
            }), CommunityReadTests.NewBudget());
            var privacy = reader.ReadPrivateAsync(Profile, CancellationToken.None);
            var owned = reader.ReadAsync(Profile, CancellationToken.None);
            Require(community.ReadCount == 1 && calls == 0, "Concurrent readers launched duplicate SSR requests.");
            release.TrySetResult(true);
            var reads = await Task.WhenAll(privacy, owned);
            Require(reads.All(read => read.IsSuccess) && community.ReadCount == 1 && calls == 2,
                "Serialized proof retrieval lost a fresh API read or duplicated the SSR page.");
        }

        private static HttpResponseMessage ApiListReply(HttpRequestMessage request) =>
            Reply(request.RequestUri.AbsolutePath.Contains("GetPrivateAppList")
                ? "{\"response\":{\"private_apps\":{}}}"
                : "{\"response\":{\"game_count\":0,\"games\":[]}}");

        private static async Task InclusiveRequestAndFamilyCountsAreVerified()
        {
            var community = new FakeCommunity(Page(Proof()));
            var handler = new ApiHandler((request, token) =>
            {
                Require(request.Method == HttpMethod.Get && request.RequestUri.Scheme == "https"
                    && request.RequestUri.Host == "api.steampowered.com"
                    && request.RequestUri.AbsolutePath == "/IPlayerService/GetOwnedGames/v1/",
                    "Ownership credentials were directed to an unexpected origin or method.");
                var input = Json().Deserialize<Dictionary<string, object>>(Query(request.RequestUri, "input_json"));
                Require((string)input["steamid"] == SteamId && Query(request.RequestUri, "access_token") == Token,
                    "The request did not use the verified profile and template token.");
                Require(input.ContainsKey("include_appinfo") && input["include_appinfo"] is bool && !(bool)input["include_appinfo"],
                    "Ownership unnecessarily requested unused application metadata.");
                foreach (var flag in new[] { "include_free_sub", "include_played_free_games", "include_family_licenses" })
                    Require(input.ContainsKey(flag) && input[flag] is bool && (bool)input[flag], "An ownership inclusion flag was omitted.");
                Require(input.ContainsKey("skip_unvetted_apps") && !(bool)input["skip_unvetted_apps"]
                    && !input.ContainsKey("appids_filter"), "The owned library was filtered.");
                return Task.FromResult(Reply("{\"response\":{\"game_count\":2,\"games\":[{\"appid\":10},{\"appid\":20,\"family_shared\":false},{\"appid\":30,\"family_shared\":true}]}}"));
            });
            var read = await new OwnedGamesReader(community, () => handler, CommunityReadTests.NewBudget()).ReadAsync(Profile, CancellationToken.None);
            Require(read.IsSuccess && read.Value.SetEquals(new[] { 10, 20, 30 }),
                "The inclusive library or conservative family membership was lost.");
            Require(community.RequestedLimit == SteamHttpClient.MaximumResponseLimit && handler.Calls == 1,
                "The SSR response limit was unbounded or the API request was repeated.");
            var empty = await ReadApi("{\"response\":{\"game_count\":0,\"games\":[]}}");
            Require(empty.IsSuccess && empty.Value.Count == 0, "An explicit successful empty library was not recognized.");
        }

        private static async Task IdentityAndTokenProofIsRequired()
        {
            await RejectProof(root => root.Remove("UserConfig"), SteamReadStatus.MalformedPage);
            await RejectProof(root => ((Dictionary<string, object>)root["UserConfig"]).Remove("steamid"), SteamReadStatus.MalformedPage);
            await RejectProof(root => ((Dictionary<string, object>)root["UserConfig"])["steamid"] = "invalid", SteamReadStatus.MalformedPage);
            await RejectProof(root => ((Dictionary<string, object>)root["UserConfig"])["steamid"] = "0", SteamReadStatus.LoginRequired);
            await RejectProof(root => ((Dictionary<string, object>)root["UserConfig"])["steamid"] = "76561198000000002", SteamReadStatus.LoginRequired);
            await RejectProof(root => ChangeLoader(root, 0, loader => loader.Remove("steamid")), SteamReadStatus.MalformedPage);
            await RejectProof(root => ChangeLoader(root, 0, loader => loader["strWebAPIToken"] = ""), SteamReadStatus.MalformedPage);
            await RejectProof(root => ChangeLoader(root, 1, loader => loader.Remove("bOwnProfile")), SteamReadStatus.MalformedPage);
            await RejectProof(root => ChangeLoader(root, 1, loader => loader["bOwnProfile"] = "true"), SteamReadStatus.MalformedPage);
            await RejectProof(root => ChangeLoader(root, 1, loader => loader["bOwnProfile"] = false), SteamReadStatus.LoginRequired);
            await RejectProof(root => ((Dictionary<string, object>)root["Config"])["WEBAPI_BASE_URL"] = "https://example.com/", SteamReadStatus.MalformedPage);
            var handler = new ApiHandler((request, token) => Task.FromResult(Reply("{}")));
            var read = await new OwnedGamesReader(new FakeCommunity("<html>Unexpected format</html>"), () => handler, CommunityReadTests.NewBudget())
                .ReadAsync(Profile, CancellationToken.None);
            Require(read.Status == SteamReadStatus.MalformedPage && handler.Calls == 0, "Unknown HTML was treated as an expired or empty library.");
            read = await new OwnedGamesReader(new FakeCommunity(Page(Proof())), () => handler, CommunityReadTests.NewBudget())
                .ReadAsync("https://steamcommunity.com/profiles/00000000000000000", CancellationToken.None);
            Require(read.Status == SteamReadStatus.MalformedPage && handler.Calls == 0, "An all-zero profile ID was accepted.");
        }

        private static async Task ProofRecordsCanBeReorderedAndDecoded()
        {
            foreach (var variant in Enumerable.Range(0, 3))
            {
                var proof = Proof();
                var loaders = (object[])proof["loaderData"];
                var template = Json().Deserialize<Dictionary<string, object>>((string)loaders[0]);
                var profile = Json().Deserialize<Dictionary<string, object>>((string)loaders[1]);
                if (variant == 0) proof["loaderData"] = new[] { loaders[1], loaders[0] };
                if (variant == 1) proof["loaderData"] = new object[] { null,
                    new Dictionary<string, object> { { "navigation", true } }, profile, loaders[0] };
                if (variant == 2) { template["bOwnProfile"] = true; proof["loaderData"] = new object[] { template }; }
                var handler = new ApiHandler((request, token) => Task.FromResult(ApiListReply(request)));
                var read = await new OwnedGamesReader(new FakeCommunity(Page(proof)), () => handler, CommunityReadTests.NewBudget())
                    .ReadAsync(Profile, CancellationToken.None);
                Require(read.IsSuccess && handler.Calls == 1,
                    "Reordered, inserted, object or combined top-level proof records were rejected.");
            }
            await RejectProof(root => {
                var loaders = (object[])root["loaderData"];
                root["loaderData"] = new object[] { new Dictionary<string, object> { { "nested", loaders[0] } }, loaders[1] };
            }, SteamReadStatus.MalformedPage);
            await RejectProof(root => {
                var loaders = (object[])root["loaderData"];
                root["loaderData"] = loaders.Concat(new object[] { new Dictionary<string, object> {
                    { "steamid", SteamId }, { "strWebAPIToken", "another-token" } } }).ToArray();
            }, SteamReadStatus.MalformedPage);
            await RejectProof(root => {
                var loaders = (object[])root["loaderData"];
                root["loaderData"] = loaders.Concat(new[] { loaders[1] }).ToArray();
            }, SteamReadStatus.MalformedPage);
            await RejectProof(root => root["loaderData"] = Enumerable.Repeat<object>(null, 129)
                .Concat((object[])root["loaderData"]).ToArray(), SteamReadStatus.MalformedPage);
        }

        private static async Task ModernProofUsesVerifiedBrowserToken()
        {
            var now = TimeSpan.Zero;
            var community = new FakeCommunity(Page(ModernProof()));
            var providerCalls = 0;
            var apiCalls = 0;
            var reader = new OwnedGamesReader(community, () => new ApiHandler((request, cancellation) =>
            {
                apiCalls++;
                Require(Query(request.RequestUri, "access_token") == Token, "The API did not use the browser-supplied token.");
                return Task.FromResult(ApiListReply(request));
            }), CommunityReadTests.NewBudget(), () => now, (expected, cancellation) =>
            {
                providerCalls++;
                Require(expected == SteamId && community.ReadCount > 0, "The browser bridge ran before same-account page verification.");
                cancellation.ThrowIfCancellationRequested();
                return Task.FromResult(SteamReadResult<string>.Succeeded(Token));
            });
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).IsSuccess,
                "A modern token-free template could not obtain verified browser API access.");
            Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess,
                "A shared modern proof could not serve the owned-game API.");
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).IsSuccess &&
                community.ReadCount == 1 && providerCalls == 1 && apiCalls == 3,
                "Modern proof downloaded or obtained a token again, or cached a private/owned API result.");
            now = TimeSpan.FromMinutes(2);
            Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess &&
                community.ReadCount == 2 && providerCalls == 2 && apiCalls == 4,
                "Modern browser proof survived its two-minute bound.");
            var legacyCalls = 0;
            var legacy = new OwnedGamesReader(new FakeCommunity(Page(Proof())),
                () => new ApiHandler((request, cancellation) => Task.FromResult(ApiListReply(request))),
                CommunityReadTests.NewBudget(), webApiTokenProvider: (expected, cancellation) =>
                { legacyCalls++; return Task.FromResult(SteamReadResult<string>.Succeeded("unused")); });
            Require((await legacy.ReadAsync(Profile, CancellationToken.None)).IsSuccess && legacyCalls == 0,
                "A valid legacy embedded token unnecessarily invoked the browser bridge.");
        }

        private static async Task ModernProofFailuresNeverUseApi()
        {
            var noProvider = new ApiHandler((request, cancellation) => Task.FromResult(ApiListReply(request)));
            var missing = await new OwnedGamesReader(new FakeCommunity(Page(ModernProof())), () => noProvider, CommunityReadTests.NewBudget())
                .ReadAsync(Profile, CancellationToken.None);
            Require(missing.Status == SteamReadStatus.MalformedPage && missing.Value == null && noProvider.Calls == 0,
                "Missing browser token support was treated as an authenticated empty library.");
            foreach (var status in new[] { SteamReadStatus.LoginRequired, SteamReadStatus.TransientFailure, SteamReadStatus.MalformedPage })
            {
                var community = new FakeCommunity(Page(ModernProof()));
                var providerCalls = 0;
                var handler = new ApiHandler((request, cancellation) => Task.FromResult(ApiListReply(request)));
                var reader = new OwnedGamesReader(community, () => handler, CommunityReadTests.NewBudget(),
                    webApiTokenProvider: (expected, cancellation) => Task.FromResult(++providerCalls == 1
                        ? SteamReadResult<string>.Failed(status, "Synthetic bridge failure") : SteamReadResult<string>.Succeeded(Token)));
                var failed = await reader.ReadPrivateAsync(Profile, CancellationToken.None);
                Require(failed.Status == status && failed.Value == null && handler.Calls == 0,
                    "An account mismatch or failed browser bridge sent an API request or lost its failure type.");
                Require((await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess && providerCalls == 2 &&
                    community.ReadCount == 2 && handler.Calls == 1, "Failed browser proof was cached.");
            }
            foreach (var invalid in new[] { null, "", " ", "token with spaces", new string('x', 16385) })
            {
                var handler = new ApiHandler((request, cancellation) => Task.FromResult(ApiListReply(request)));
                var reader = new OwnedGamesReader(new FakeCommunity(Page(ModernProof())), () => handler, CommunityReadTests.NewBudget(),
                    webApiTokenProvider: (expected, cancellation) => Task.FromResult(SteamReadResult<string>.Succeeded(invalid)));
                Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).Status == SteamReadStatus.MalformedPage && handler.Calls == 0,
                    "An empty, whitespace or oversized browser token reached the private-game API.");
            }
            foreach (var change in new Action<Dictionary<string, object>>[] {
                root => ((Dictionary<string, object>)root["Config"])["WEBAPI_BASE_URL"] = "https://example.com/",
                root => ChangeLoader(root, 0, loader => loader["steamid"] = "76561198000000002"),
                root => ChangeLoader(root, 1, loader => loader["bOwnProfile"] = false),
                root => ChangeLoader(root, 0, loader => loader["strWebAPIToken"] = " ") })
            {
                var proof = ModernProof(); change(proof);
                var providerCalls = 0;
                var handler = new ApiHandler((request, cancellation) => Task.FromResult(ApiListReply(request)));
                var reader = new OwnedGamesReader(new FakeCommunity(Page(proof)), () => handler, CommunityReadTests.NewBudget(),
                    webApiTokenProvider: (expected, cancellation) => { providerCalls++; return Task.FromResult(SteamReadResult<string>.Succeeded(Token)); });
                Require(!(await reader.ReadAsync(Profile, CancellationToken.None)).IsSuccess && providerCalls == 0 && handler.Calls == 0,
                    "Invalid origin/account/profile or malformed embedded token invoked browser fallback.");
            }
            using (var canceled = new CancellationTokenSource())
            {
                var handler = new ApiHandler((request, cancellation) => Task.FromResult(ApiListReply(request)));
                var reader = new OwnedGamesReader(new FakeCommunity(Page(ModernProof())), () => handler, CommunityReadTests.NewBudget(),
                    webApiTokenProvider: (expected, cancellation) => { canceled.Cancel(); return Task.FromResult(SteamReadResult<string>.Succeeded(Token)); });
                var observed = false;
                try { await reader.ReadPrivateAsync(Profile, canceled.Token); }
                catch (OperationCanceledException) { observed = true; }
                Require(observed && handler.Calls == 0, "Cancellation during browser token acquisition sent an API request.");
            }
        }

        private static async Task ModernProofDoesNotCrossAccounts()
        {
            var current = SteamId;
            var community = new FakeCommunity(Page(ModernProof()));
            var providerCalls = 0;
            var reader = new OwnedGamesReader(community, () => new ApiHandler((request, cancellation) =>
            {
                Require(Query(request.RequestUri, "access_token") == "token-for-" + current,
                    "A browser token crossed account boundaries.");
                return Task.FromResult(ApiListReply(request));
            }), CommunityReadTests.NewBudget(), webApiTokenProvider: (expected, cancellation) =>
            {
                providerCalls++; Require(expected == current, "Browser token acquisition received the previous account.");
                return Task.FromResult(SteamReadResult<string>.Succeeded("token-for-" + expected));
            });
            Require((await reader.ReadPrivateAsync(Profile, CancellationToken.None)).IsSuccess, "Initial modern account proof failed.");
            current = "76561198000000002";
            var changed = ModernProof();
            ((Dictionary<string, object>)changed["UserConfig"])["steamid"] = current;
            ChangeLoader(changed, 0, loader => loader["steamid"] = current);
            ChangeLoader(changed, 1, loader => loader["steamid"] = current);
            community.Response = () => SteamReadResult<string>.Succeeded(Page(changed));
            Require((await reader.ReadAsync("https://steamcommunity.com/profiles/" + current, CancellationToken.None)).IsSuccess &&
                providerCalls == 2 && community.ReadCount == 2, "A new modern account inherited cached proof.");
        }

        private static Dictionary<string, object> ModernProof()
        {
            var root = Proof();
            ChangeLoader(root, 0, template => {
                template.Remove("strWebAPIToken");
                template["header"] = new Dictionary<string, object>();
                template["currentUserLinkDetails"] = new Dictionary<string, object>();
            });
            return root;
        }

        private static async Task IncompleteAndErrorRepliesAreRejected()
        {
            foreach (var body in new[]
            {
                "{}",
                "{\"response\":{}}",
                "{\"response\":{\"game_count\":0}}",
                "{\"response\":{\"game_count\":2,\"games\":[{\"appid\":10}]}}",
                "{\"response\":{\"game_count\":2,\"games\":[{\"appid\":10},{\"appid\":10}]}}",
                "{\"response\":{\"game_count\":1,\"games\":[{\"appid\":0}]}}",
                "{\"response\":{\"game_count\":1,\"games\":[{\"appid\":10,\"family_shared\":\"true\"}]}}",
                "Not JSON"
            })
            {
                var read = await ReadApi(body);
                Require(read.Status == SteamReadStatus.MalformedPage && read.Value == null, "An incomplete library supplied absence proof.");
            }
            foreach (var result in new[] { null, "15", "2" })
            {
                var read = await ReadApi("{\"response\":{\"game_count\":1,\"games\":[{\"appid\":10}]}}", result);
                Require(read.Status == SteamReadStatus.MalformedPage, "HTTP success bypassed Steam's result-code check.");
            }
            var redirect = new ApiHandler((request, token) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Found);
                response.Headers.Location = new Uri("https://example.com/");
                return Task.FromResult(response);
            });
            var failed = await new OwnedGamesReader(new FakeCommunity(Page(Proof())), () => redirect, CommunityReadTests.NewBudget())
                .ReadAsync(Profile, CancellationToken.None);
            Require(failed.Status == SteamReadStatus.MalformedPage && redirect.Calls == 1,
                "An API redirect forwarded the ownership token.");
        }

        private static async Task ApiCancellationPropagates()
        {
            var handler = new ApiHandler(async (request, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return Reply("{}");
            });
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.CancelAfter(30);
                var canceled = false;
                try { await new OwnedGamesReader(new FakeCommunity(Page(Proof())), () => handler, CommunityReadTests.NewBudget()).ReadAsync(Profile, cancellation.Token); }
                catch (OperationCanceledException) { canceled = true; }
                Require(canceled && handler.Calls == 1, "Ownership cancellation became an empty or failed library.");
            }
        }

        private static async Task RejectProof(Action<Dictionary<string, object>> mutate, SteamReadStatus status)
        {
            var proof = Proof();
            mutate(proof);
            var handler = new ApiHandler((request, token) => Task.FromResult(Reply("{}")));
            var read = await new OwnedGamesReader(new FakeCommunity(Page(proof)), () => handler, CommunityReadTests.NewBudget()).ReadAsync(Profile, CancellationToken.None);
            Require(read.Status == status && handler.Calls == 0, "Invalid session proof sent an API credential or lost its failure classification.");
        }

        private static Task<SteamReadResult<HashSet<int>>> ReadApi(string body, string result = "1")
        {
            var handler = new ApiHandler((request, token) => Task.FromResult(Reply(body, result)));
            return new OwnedGamesReader(new FakeCommunity(Page(Proof())), () => handler, CommunityReadTests.NewBudget()).ReadAsync(Profile, CancellationToken.None);
        }

        private static Dictionary<string, object> Proof() => new Dictionary<string, object>
        {
            { "UserConfig", new Dictionary<string, object> { { "steamid", SteamId } } },
            { "Config", new Dictionary<string, object> { { "WEBAPI_BASE_URL", "https://api.steampowered.com/" } } },
            { "loaderData", new object[]
                {
                    Json().Serialize(new Dictionary<string, object> { { "steamid", SteamId }, { "strWebAPIToken", Token } }),
                    Json().Serialize(new Dictionary<string, object> { { "steamid", SteamId }, { "bOwnProfile", true } })
                }
            }
        };

        private static void ChangeLoader(Dictionary<string, object> root, int index, Action<Dictionary<string, object>> change)
        {
            var array = (object[])root["loaderData"];
            var loader = Json().Deserialize<Dictionary<string, object>>((string)array[index]);
            change(loader);
            array[index] = Json().Serialize(loader);
        }

        private static string Page(Dictionary<string, object> proof) =>
            "<html><script type='application/json' id='valve-ssr-data'>" + Json().Serialize(proof) + "</script></html>";

        private static HttpResponseMessage Reply(string body, string result = "1")
        {
            var reply = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            if (result != null) reply.Headers.TryAddWithoutValidation("x-eresult", result);
            return reply;
        }

        private static string Query(Uri uri, string key)
        {
            var match = uri.Query.TrimStart('?').Split('&').Select(part => part.Split(new[] { '=' }, 2))
                .FirstOrDefault(parts => parts[0] == key);
            return match == null || match.Length < 2 ? null : Uri.UnescapeDataString(match[1]);
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private sealed class FakeCommunity : IBoundedCommunityClient
        {
            private readonly string html;
            public int RequestedLimit { get; private set; }
            public int ReadCount { get; private set; }
            public Func<SteamReadResult<string>> Response { get; set; }
            public Func<CancellationToken, Task> BeforeRead { get; set; }
            public FakeCommunity(string html) { this.html = html; }
            public Task<SteamReadResult<string>> GetAsync(string url, CancellationToken token) =>
                GetAsync(url, SteamHttpClient.DefaultResponseLimit, token);
            public async Task<SteamReadResult<string>> GetAsync(string url, int maximumResponseBytes, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                RequestedLimit = maximumResponseBytes;
                ReadCount++;
                if (BeforeRead != null) await BeforeRead(token);
                token.ThrowIfCancellationRequested();
                return Response?.Invoke() ?? SteamReadResult<string>.Succeeded(html);
            }
        }

        private sealed class ApiHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send;
            public int Calls { get; private set; }
            public ApiHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) { this.send = send; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Calls++;
                return send(request, token);
            }
        }
    }
}
