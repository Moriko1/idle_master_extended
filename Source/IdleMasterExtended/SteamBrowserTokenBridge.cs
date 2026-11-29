using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace IdleMasterExtended
{
    // Uses only the already verified Community access cookie. Remembered-login and
    // refresh credentials stay inside the browser profile and are never extracted.
    internal static class SteamBrowserTokenBridge
    {
        private const string Unavailable = "Steam's library access is temporarily unavailable. Your saved sign-in has been kept. Retry shortly.";
        private const string Invalid = "Steam's library access could not be verified. Your saved sign-in has been kept.";
        private const string Changed = "Steam account changed. Switch account and scan again.";

        internal static SteamReadResult<string> ParseCommunityCookie(string value, string expectedSteamId)
        {
            if (!ValidAccount(expectedSteamId)) return Malformed();
            if (string.IsNullOrEmpty(value)) return SteamReadResult<string>.Failed(SteamReadStatus.TransientFailure, Unavailable);
            if (value.Length > 65536) return Malformed();
            var decoded = WebUtility.UrlDecode(value);
            var separator = decoded.IndexOf("||", StringComparison.Ordinal);
            if (separator != 17 || !ValidAccount(decoded.Substring(0, separator))) return Malformed();
            if (decoded.Substring(0, separator) != expectedSteamId)
                return SteamReadResult<string>.Failed(SteamReadStatus.LoginRequired, Changed);
            return ValidateToken(decoded.Substring(separator + 2), expectedSteamId);
        }

        internal static SteamReadResult<string> ValidateToken(string token, string expectedSteamId)
        {
            if (!ValidAccount(expectedSteamId) || string.IsNullOrEmpty(token) || token.Length > 16384 ||
                !Regex.IsMatch(token, @"^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\z")) return Malformed();
            try
            {
                var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                var claims = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 16 }
                    .DeserializeObject(Encoding.UTF8.GetString(Convert.FromBase64String(payload))) as Dictionary<string, object>;
                object subject;
                if (claims == null || !claims.TryGetValue("sub", out subject) || !(subject is string) || !ValidAccount((string)subject)) return Malformed();
                // Account binding is checked here; the HTTPS Steam API independently
                // authenticates the token before a library read can succeed.
                return (string)subject == expectedSteamId ? SteamReadResult<string>.Succeeded(token) :
                    SteamReadResult<string>.Failed(SteamReadStatus.LoginRequired, Changed);
            }
            catch (FormatException) { return Malformed(); }
            catch (ArgumentException) { return Malformed(); }
            catch (InvalidOperationException) { return Malformed(); }
        }

        private static bool ValidAccount(string value) => Regex.IsMatch(value ?? "", @"^[0-9]{17}\z") && value.Any(character => character != '0');
        private static SteamReadResult<string> Malformed() => SteamReadResult<string>.Failed(SteamReadStatus.MalformedPage, Invalid);
    }
}
