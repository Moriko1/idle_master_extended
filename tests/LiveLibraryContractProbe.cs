using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IdleMasterExtended.Tests
{
    // Opt-in diagnostics for a single private-library read. Only structure and fixed
    // booleans are retained; never retain a URI, credential, account ID or body.
    internal sealed class LiveLibraryContractProbe
    {
        private const int MaximumKeys = 32;
        private const int MaximumRecords = 16;
        private readonly object gate = new object();
        private readonly List<string> lines = new List<string>();

        internal string Report { get { lock (gate) return string.Join(Environment.NewLine, lines); } }

        internal async Task<SteamReadResult<HashSet<int>>> ReadPrivateAsync(SteamSession session,
            SteamHttpClient community, CancellationToken token,
            Func<string, CancellationToken, Task<SteamReadResult<string>>> webApiTokenProvider = null)
        {
            var expected = session.SteamId.ToString(CultureInfo.InvariantCulture);
            var capture = new ShapeCommunityClient(community, expected, Record);
            var library = new OwnedGamesReader(capture, () => new ShapeApiHandler(Record), community.RequestBudget, webApiTokenProvider: webApiTokenProvider);
            return await library.ReadPrivateAsync(session.ProfileUrl, token);
        }

        private void Record(string value) { lock (gate) lines.Add(value); }

        internal static string DescribeSsr(string html, string expected)
        {
            var report = new List<string>();
            // Attribute order, quote style and unrelated script elements do not matter.
            var script = Regex.Match(html ?? "", "<script\\b(?=[^>]*\\bid\\s*=\\s*['\"]valve-ssr-data['\"])[^>]*>(?<json>.*?)</script\\s*>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            report.Add("SSR script_present=" + Bool(script.Success));
            if (!script.Success) return string.Join(Environment.NewLine, report);
            try
            {
                var root = Object(Json().DeserializeObject(script.Groups["json"].Value));
                report.Add("SSR root_type=" + Kind(root));
                if (root == null) return string.Join(Environment.NewLine, report);
                report.Add("SSR root_keys=" + Keys(root));
                foreach (var section in new[] { "Config", "WebConfig", "renderContext" })
                {
                    object configValue;
                    var config = root.TryGetValue(section, out configValue) ? Object(configValue) : null;
                    report.Add("SSR " + section + "_type=" + Kind(configValue));
                    report.Add("SSR " + section + "_keys=" + Keys(config));
                    if (config != null)
                        report.Add("SSR " + section + "_token_fields=" + Keys(config.Where(pair => pair.Key.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0).ToDictionary(pair => pair.Key, pair => pair.Value)));
                }
                object value;
                var user = root.TryGetValue("UserConfig", out value) ? Object(value) : null;
                report.Add("SSR user_config_type=" + Kind(value));
                report.Add("SSR user_config_keys=" + Keys(user));
                report.Add("SSR user_identity_present=" + Bool(HasIdentity(user)));
                report.Add("SSR user_identity_matches=" + Bool(Matches(user, expected)));
                var mismatch = Mismatches(user, expected);
                var data = root.TryGetValue("loaderData", out value) ? value : null;
                report.Add("SSR loader_data_type=" + Kind(data));
                var array = data as object[];
                var dictionary = Object(data);
                var records = array ?? dictionary?.Values.ToArray();
                report.Add("SSR loader_record_count=" + (records == null ? "unavailable" : records.Length.ToString(CultureInfo.InvariantCulture)));
                if (dictionary != null) report.Add("SSR loader_data_keys=" + Keys(dictionary));
                if (records != null)
                {
                    report.Add("SSR loader_records_truncated=" + Bool(records.Length > MaximumRecords));
                    for (var index = 0; index < Math.Min(records.Length, MaximumRecords); index++)
                    {
                        var raw = records[index];
                        Dictionary<string, object> record = null;
                        try { record = raw is string ? Object(Json().DeserializeObject((string)raw)) : Object(raw); }
                        catch (ArgumentException) { }
                        catch (InvalidOperationException) { }
                        var prefix = "SSR loader[" + index.ToString(CultureInfo.InvariantCulture) + "] ";
                        report.Add(prefix + "encoded_type=" + Kind(raw) + " decoded_type=" + Kind(record));
                        if (record == null) continue;
                        report.Add(prefix + "keys=" + Keys(record));
                        foreach (var section in new[] { "header", "currentUserLinkDetails", "listData" })
                        {
                            object nestedValue;
                            var nested = record.TryGetValue(section, out nestedValue) ? Object(nestedValue) : null;
                            if (nested == null) continue;
                            report.Add(prefix + section + "_keys=" + Keys(nested));
                            foreach (var pair in nested.Where(pair => pair.Value is object[]).Take(4))
                            {
                                var values = (object[])pair.Value;
                                report.Add(prefix + section + "_first_record_keys=" + Keys(values.Length > 0 ? Object(values[0]) : null));
                            }
                        }

                        report.Add(prefix + "identity_present=" + Bool(HasIdentity(record)) + " identity_matches=" + Bool(Matches(record, expected)));
                        report.Add(prefix + "web_api_token_present=" + Bool(record.TryGetValue("strWebAPIToken", out value) && value is string && ((string)value).Length != 0));
                        report.Add(prefix + "own_profile=" + (record.TryGetValue("bOwnProfile", out value) ? value is bool ? Bool((bool)value) : "non_boolean" : "missing"));
                        mismatch |= Mismatches(record, expected);
                    }
                }
                report.Add("SSR any_account_mismatch=" + Bool(mismatch));
            }
            catch (ArgumentException) { report.Add("SSR json_parse=failed"); }
            catch (InvalidOperationException) { report.Add("SSR json_parse=failed"); }
            return string.Join(Environment.NewLine, report);
        }

        internal static string DescribeApi(HttpResponseMessage response, string json)
        {
            var report = new List<string> { "API http_status=" + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) };
            IEnumerable<string> values;
            var present = response.Headers.TryGetValues("x-eresult", out values);
            var results = present ? values.Take(8).ToArray() : new string[0];
            report.Add("API eresult_present=" + Bool(present));
            report.Add("API eresult_count=" + results.Length.ToString(CultureInfo.InvariantCulture));
            foreach (var item in results)
            {
                int number;
                report.Add("API eresult_numeric=" + (int.TryParse(item.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number)
                    ? number.ToString(CultureInfo.InvariantCulture) : "non_numeric"));
            }
            if (json == null) return string.Join(Environment.NewLine, report);
            try
            {
                var parsed = Json().DeserializeObject(json);
                var root = Object(parsed);
                report.Add("API root_type=" + Kind(parsed));
                report.Add("API root_keys=" + Keys(root));
                object value;
                var result = root != null && root.TryGetValue("response", out value) ? value : null;
                var body = Object(result);
                report.Add("API response_type=" + Kind(result));
                report.Add("API response_keys=" + Keys(body));
                var apps = body != null && body.TryGetValue("private_apps", out value) ? value : null;
                report.Add("API private_apps_type=" + Kind(apps));
                report.Add("API private_apps_keys=" + Keys(Object(apps)));
                var array = apps as object[];
                if (array != null && array.Length > 0) report.Add("API first_private_record_keys=" + Keys(Object(array[0])));
            }
            catch (ArgumentException) { report.Add("API json_parse=failed"); }
            catch (InvalidOperationException) { report.Add("API json_parse=failed"); }
            return string.Join(Environment.NewLine, report);
        }

        private static JavaScriptSerializer Json() => new JavaScriptSerializer { MaxJsonLength = SteamHttpClient.MaximumResponseLimit, RecursionLimit = 100 };
        private static Dictionary<string, object> Object(object value) => value as Dictionary<string, object>;
        private static string Bool(bool value) => value ? "true" : "false";
        private static string Kind(object value) => value == null ? "missing_or_null" : value is Dictionary<string, object> ? "object" :
            value is object[] ? "array" : value is string ? "string" : value is bool ? "boolean" : "number_or_other";
        private static string Keys(Dictionary<string, object> data) => data == null ? "unavailable" :
            string.Join(",", data.Keys.Take(MaximumKeys).Select(key => Regex.IsMatch(key, @"^[A-Za-z_][A-Za-z0-9_]{0,63}$") ? key : "redacted_field")) +
            (data.Count > MaximumKeys ? ",truncated" : "");
        private static bool HasIdentity(Dictionary<string, object> data) => data != null && data.ContainsKey("steamid");
        private static bool Matches(Dictionary<string, object> data, string expected)
        {
            object value;
            return data != null && data.TryGetValue("steamid", out value) && Convert.ToString(value, CultureInfo.InvariantCulture) == expected;
        }
        private static bool Mismatches(Dictionary<string, object> data, string expected)
        {
            object value;
            if (data == null || !data.TryGetValue("steamid", out value)) return false;
            var actual = Convert.ToString(value, CultureInfo.InvariantCulture);
            return Regex.IsMatch(actual ?? "", @"^[0-9]{17}$") && actual.Any(character => character != '0') && actual != expected;
        }

        private sealed class ShapeCommunityClient : IBoundedCommunityClient
        {
            private readonly SteamHttpClient inner;
            private readonly string expected;
            private readonly Action<string> record;
            internal ShapeCommunityClient(SteamHttpClient inner, string expected, Action<string> record)
            { this.inner = inner; this.expected = expected; this.record = record; }
            public Task<SteamReadResult<string>> GetAsync(string url, CancellationToken token) => GetAsync(url, SteamHttpClient.DefaultResponseLimit, token);
            public async Task<SteamReadResult<string>> GetAsync(string url, int limit, CancellationToken token)
            {
                var read = await inner.GetAsync(url, limit, token).ConfigureAwait(false);
                record("Community read_status=" + read.Status);
                if (read.IsSuccess) record(DescribeSsr(read.Value, expected));
                return read;
            }
        }

        private sealed class ShapeApiHandler : DelegatingHandler
        {
            private readonly Action<string> record;
            internal ShapeApiHandler(Action<string> record) : base(new HttpClientHandler
            { UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate })
            { this.record = record; }
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var response = await base.SendAsync(request, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) { record(DescribeApi(response, null)); return response; }
                try
                {
                    // One bounded read, replayed in memory for the production parser. This
                    // performs no additional request and never writes the body to disk.
                    var content = await SteamHttpClient.ReadContentAsync(response.Content, SteamHttpClient.DefaultResponseLimit, token).ConfigureAwait(false);
                    record("API content_status=" + content.Status);
                    record(DescribeApi(response, content.IsSuccess ? content.Value : null));
                    response.Content?.Dispose();
                    response.Content = new StringContent(content.IsSuccess ? content.Value : "{}", Encoding.UTF8, "application/json");
                    return response;
                }
                catch { response.Dispose(); throw; }
            }
        }

        internal static void RunShapeTests()
        {
            const string expected = "76561198000000001";
            const string token = "SENSITIVE_TOKEN_SENTINEL_DO_NOT_PRINT";
            const string other = "76561198000000002";
            var serializer = Json();
            var root = new Dictionary<string, object>
            {
                { "UserConfig", new Dictionary<string, object> { { "steamid", expected }, { "persona_name", token } } },
                { "loaderData", new object[] {
                    serializer.Serialize(new Dictionary<string, object> { { "steamid", expected }, { "strWebAPIToken", token } }),
                    new Dictionary<string, object> { { "steamid", other }, { "bOwnProfile", true }, { "https://secret.invalid/" + token, token } } } }
            };
            var report = DescribeSsr("<script type='application/json' id='valve-ssr-data'>" + serializer.Serialize(root) + "</script>", expected);
            Test.Assert(report.Contains("web_api_token_present=true") && report.Contains("own_profile=true") &&
                report.Contains("user_identity_matches=true") && report.Contains("any_account_mismatch=true"), "SSR contract shape lost its fixed-safe identity/token/profile indicators.");
            Test.Assert(!report.Contains(expected) && !report.Contains(other) && !report.Contains(token) && !report.Contains("secret.invalid"),
                "SSR diagnostics disclosed an account, credential, HTML field value or unsafe field name.");
            Test.Assert(DescribeSsr("<html>Unexpected page</html>", expected) == "SSR script_present=false", "Missing SSR scripts must not expose page contents.");
            Test.Assert(DescribeSsr("<script id='valve-ssr-data'>bad json " + token + "</script>", expected).Contains("json_parse=failed"),
                "Malformed SSR JSON must produce a fixed failure marker.");
            using (var response = new HttpResponseMessage(HttpStatusCode.OK))
            {
                response.Headers.TryAddWithoutValidation("x-eresult", "1");
                report = DescribeApi(response, "{\"response\":{\"private_apps\":{\"appids\":[12345]},\"secret\":\"" + token + "\"}}");
                Test.Assert(report.Contains("http_status=200") && report.Contains("eresult_numeric=1") && report.Contains("private_apps_keys=appids"),
                    "API contract shape lost status/result or payload field names.");
                Test.Assert(!report.Contains("12345") && !report.Contains(token), "API contract diagnostics exposed values.");
                response.Headers.Remove("x-eresult"); response.Headers.TryAddWithoutValidation("x-eresult", token);
                Test.Assert(!DescribeApi(response, null).Contains(token) && DescribeApi(response, null).Contains("non_numeric"),
                    "Unexpected result-header text must be redacted.");
            }
        }
    }
}
