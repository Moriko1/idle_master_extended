using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IdleMasterExtended.Tests
{
    internal static class SteamBrowserTokenTests
    {
        private const string Account = "76561198000000001";
        private const string Other = "76561198000000002";

        public static async Task RunAllAsync()
        {
            var token = Jwt("{\"sub\":\"" + Account + "\"}");
            foreach (var separator in new[] { "||", "%7C%7C", "%7c%7c" })
            {
                var read = SteamBrowserTokenBridge.ParseCommunityCookie(Account + separator + token, Account);
                Test.Assert(read.IsSuccess && read.Value == token, "Verified Community access tokens survive encoded cookie separators unchanged.");
            }
            Test.Assert(SteamBrowserTokenBridge.ParseCommunityCookie(Other + "||" + token, Account).Status == SteamReadStatus.LoginRequired,
                "A different cookie prefix cannot supply a token to the pinned account.");
            Test.Assert(SteamBrowserTokenBridge.ParseCommunityCookie(Account + "||" + Jwt("{\"sub\":\"" + Other + "\"}"), Account).Status == SteamReadStatus.LoginRequired,
                "A different JWT subject cannot inherit the pinned Community account.");
            foreach (var empty in new[] { null, "" })
                Test.Assert(SteamBrowserTokenBridge.ParseCommunityCookie(empty, Account).Status == SteamReadStatus.TransientFailure,
                    "Missing access-cookie data is not proof that remembered login expired.");
            foreach (var invalid in new[] {
                "not-a-cookie", Account + "|" + token, "00000000000000000||" + token,
                Account + "||", Account + "||opaque-token", Account + "||" + token + " ", Account + "||" + token + "\n",
                Account + "||" + Jwt("{}"), Account + "||" + Jwt("{\"sub\":0}"),
                Account + "||" + Jwt("{\"sub\":\"invalid\"}"), Account + "||" + Jwt("{\"sub\":\"" + Account + "\\n\"}"), Account + "||" + Jwt("not json"),
                Account + "||x.a.signature", Account + "||" + new string('a', 16385),
                new string('a', 65537) })
            {
                var read = SteamBrowserTokenBridge.ParseCommunityCookie(invalid, Account);
                Test.Assert(read.Status == SteamReadStatus.MalformedPage && read.Value == null,
                    "Malformed Community access credentials cannot become usable tokens or an empty authenticated library.");
                Test.Assert(!read.Message.Contains(invalid), "Token parsing failures cannot disclose the input credential.");
            }
            Test.Assert(SteamBrowserTokenBridge.ValidateToken(token, "0").Status == SteamReadStatus.MalformedPage,
                "Malformed expected account identifiers must be rejected.");
            Test.Assert(SteamBrowserTokenBridge.ValidateToken(token, Account + "\n").Status == SteamReadStatus.MalformedPage,
                "Trailing newlines cannot bypass expected-account binding.");
            using (var cancellation = new CancellationTokenSource())
            using (var session = new SteamSessionService())
            {
                cancellation.Cancel();
                var canceled = false;
                try { await session.GetWebApiTokenAsync(Account, cancellation.Token); }
                catch (OperationCanceledException) { canceled = true; }
                Test.Assert(canceled && !session.IsInitialized, "Canceled token reads must not initialize a browser, navigate or send requests.");
            }
            var pending = new TaskCompletionSource<string>();
            var timedOut = false;
            try { await AsyncDeadline.WaitAsync(pending.Task, TimeSpan.FromSeconds(10), CancellationToken.None,
                (duration, cancellation) => Task.CompletedTask); }
            catch (TimeoutException) { timedOut = true; }
            Test.Assert(timedOut, "A stalled local cookie operation has a bounded wait.");
            pending.SetResult(token);
        }

        private static string Jwt(string payload) => Encode("{\"alg\":\"RS256\",\"typ\":\"JWT\"}") + "." + Encode(payload) + ".c2lnbmF0dXJl";
        private static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
