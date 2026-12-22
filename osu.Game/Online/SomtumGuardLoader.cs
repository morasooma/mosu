// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using osu.Framework;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Input.Handlers.Tablet;
using osu.Framework.IO.Network;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Configuration;
using osu.Game.Online.API;
using osuTK;

namespace osu.Game.Online
{
    /// <summary>
    /// Optional server-streamed anti-cheat guard loader used ONLY when connected to a Somtum server
    /// (<see cref="MosuServerEnvironment.UsesSomtumServer"/>).
    ///
    /// On Morasooma, g0v0, or any other server this class performs zero network calls and loads no code.
    /// When connected to Somtum and signed in, it fetches the signed managed guard assembly from
    /// <c>GET /anticheat/partner/guard</c>, verifies its ECDSA-P256-SHA256 signature against Somtum's
    /// pinned public key, and loads it strictly in memory via <see cref="AssemblyLoadContext.LoadFromStream"/>.
    /// </summary>
    public static class SomtumGuardLoader
    {
        public const string PARAMETER = @"client_extension";
        public const string PARTNER_SLUG = @"morasooma";

        // Pinned SPKI (DER, base64) ECDSA-P256 public keys.
        // Prod key is accepted ONLY for *.somtum.fun; dev key ONLY for *.blueskychan.dev / *.freedomdive.dev.
        internal const string PROD_SPKI_BASE64 = @"MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEbSG5RZxwJGM2mIBY9kRgyXvTCa++Sl2QKBvRE7PTBDxc34+x0FtveAvvDp4HGggpeCOylWqV0zdgsGjEui03Jw==";
        internal const string DEV_SPKI_BASE64 = @"MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE7lU9TaJE56rfkNCiAcKetAawv14tpClA1b9QVs1WjeNkYd+/ak8OlCm2TskbH/CU6K0aRiaCDX1j7hOCwCVhyQ==";

        private const int max_notices = 3;
        private const int max_fetch_retries = 20;

        private static readonly ConcurrentQueue<string> pendingNotices = new ConcurrentQueue<string>();
        private static Action<string>? noticeHandler;
        private static int noticesShown;
        private static Func<string?>? scoreValue;
        private static Action? stopAction;
        private static int started;
        private static volatile bool loaded;

        public static bool IsLoaded => loaded;

        public static Action<string>? NoticeHandler
        {
            set
            {
                noticeHandler = value;
                flushNotices();
            }
        }

        private static void notice(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 400)
                return;

            pendingNotices.Enqueue(text);
            flushNotices();
        }

        private static void flushNotices()
        {
            if (noticeHandler is not Action<string> handler)
                return;

            while (pendingNotices.TryDequeue(out string? text))
            {
                if (Interlocked.Increment(ref noticesShown) > max_notices)
                    return;

                handler(text);
            }
        }

        internal static string? PinnedPublicKeyForUrl(string? apiUrl)
        {
            if (string.IsNullOrWhiteSpace(apiUrl))
                return null;

            string candidate = apiUrl.Trim();
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                Uri.TryCreate($"https://{candidate.TrimStart('/')}", UriKind.Absolute, out uri);

            if (uri == null || string.IsNullOrEmpty(uri.Host))
                return null;

            string host = uri.IdnHost.TrimEnd('.');
            if (host.Equals("somtum.fun", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".somtum.fun", StringComparison.OrdinalIgnoreCase))
                return PROD_SPKI_BASE64;

            if (host.Equals("blueskychan.dev", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".blueskychan.dev", StringComparison.OrdinalIgnoreCase)
                || host.Equals("freedomdive.dev", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".freedomdive.dev", StringComparison.OrdinalIgnoreCase))
                return DEV_SPKI_BASE64;

            return null;
        }

        internal static bool VerifySignedModule(string? apiUrl, byte[] dllBytes, string? expectedSha256Hex, string? sigBase64)
        {
            if (dllBytes.Length < 4096 || dllBytes[0] != (byte)'M' || dllBytes[1] != (byte)'Z')
                return false;

            if (string.IsNullOrWhiteSpace(expectedSha256Hex) || string.IsNullOrWhiteSpace(sigBase64))
                return false;

            string? spkiBase64 = PinnedPublicKeyForUrl(apiUrl);
            if (spkiBase64 == null)
                return false;

            string actualSha = Convert.ToHexString(SHA256.HashData(dllBytes)).ToLowerInvariant();
            if (!string.Equals(actualSha, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                byte[] sigBytes = Convert.FromBase64String(sigBase64.Trim());
                byte[] spkiBytes = Convert.FromBase64String(spkiBase64);
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportSubjectPublicKeyInfo(spkiBytes, out _);
                return ecdsa.VerifyData(dllBytes, sigBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static Func<IReadOnlyDictionary<string, string>> SettingsFrom(GameHost host, OsuConfigManager config, FrameworkConfigManager framework)
        {
            IBindable<WindowMode> windowMode = framework.GetBindable<WindowMode>(FrameworkSetting.WindowMode);
            IBindable<double> audioOffset = config.GetBindable<double>(OsuSetting.AudioOffset);

            return () =>
            {
                var values = new Dictionary<string, string>();

                void add(string key, Func<string?> value)
                {
                    try
                    {
                        if (value() is string v)
                            values[key] = v;
                    }
                    catch (Exception)
                    {
                    }
                }

                static string num(double v) => v.ToString(@"0.##", CultureInfo.InvariantCulture);
                static string size(Vector2 v) => num(v.X) + @"x" + num(v.Y);
                static string pos(Vector2 v) => num(v.X) + @"," + num(v.Y);

                ITabletHandler? tablet;
                try
                {
                    tablet = host.AvailableInputHandlers.OfType<ITabletHandler>().FirstOrDefault();
                }
                catch (Exception)
                {
                    tablet = null;
                }

                if (tablet != null)
                {
                    add(@"tablet_enabled", () => tablet.Enabled.Value ? @"1" : @"0");
                    add(@"tablet", () => tablet.Tablet.Value?.Name);
                    add(@"tablet_size", () => tablet.Tablet.Value is TabletInfo info ? size(info.Size) : null);
                    add(@"tablet_area", () => size(tablet.AreaSize.Value));
                    add(@"tablet_position", () => pos(tablet.AreaOffset.Value));
                    add(@"tablet_rotation", () => num(tablet.Rotation.Value));
                    add(@"tablet_output_area", () => size(tablet.OutputAreaSize.Value));
                    add(@"tablet_output_position", () => pos(tablet.OutputAreaOffset.Value));
                }

                add(@"display", () => host.Window?.CurrentDisplayMode.Value is DisplayMode mode
                    ? mode.Size.Width.ToString(CultureInfo.InvariantCulture) + @"x" + mode.Size.Height.ToString(CultureInfo.InvariantCulture) + @"@" + num(mode.RefreshRate)
                    : null);
                add(@"window_mode", () => windowMode.Value.ToString());
                add(@"audio_offset", () => num(audioOffset.Value));
                return values;
            };
        }

        /// <summary>
        /// Starts the background Somtum guard loader when connected to a Somtum server.
        /// Does nothing on Morasooma, g0v0, iOS (Full-AOT), or unit test runs.
        /// </summary>
        public static void Start(IAPIProvider api, Func<IReadOnlyDictionary<string, string>>? settings = null)
        {
            if (DebugUtils.IsNUnitRunning || OperatingSystem.IsIOS() || !MosuServerEnvironment.UsesSomtumServer)
                return;

            if (Interlocked.Exchange(ref started, 1) != 0)
                return;

            var thread = new Thread(() => runLoader(api, settings))
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = @"somtum-guard-loader",
            };
            thread.Start();
        }

        private static void runLoader(IAPIProvider api, Func<IReadOnlyDictionary<string, string>>? settings)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            int failures = 0;

            while (!loaded && failures < max_fetch_retries)
            {
                if (!MosuServerEnvironment.UsesSomtumServer)
                    return;

                string? token = api.State.Value == APIState.Online ? api.AccessToken : null;
                long userId = api.State.Value == APIState.Online ? api.LocalUser.Value.Id : 0;
                string? apiUrl = api.Endpoints?.APIUrl;

                if (string.IsNullOrEmpty(token) || userId <= 1 || string.IsNullOrEmpty(apiUrl))
                {
                    Thread.Sleep(2000);
                    continue;
                }

                try
                {
                    string platform = RuntimeInfo.OS.ToString().ToLowerInvariant();
                    string url = $"{apiUrl.TrimEnd('/')}/anticheat/partner/guard?client={PARTNER_SLUG}&platform={Uri.EscapeDataString(platform)}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue(@"Bearer", token);

                    using var resp = http.Send(req);
                    if ((int)resp.StatusCode == 404)
                    {
                        // Server doesn't offer partner guard yet; retry slowly in case it rolls out.
                        failures++;
                        Thread.Sleep(TimeSpan.FromMinutes(2));
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        failures++;
                        Thread.Sleep(TimeSpan.FromSeconds(30));
                        continue;
                    }

                    using var doc = JsonDocument.Parse(resp.Content.ReadAsStream());
                    var root = doc.RootElement;
                    string? sha = root.TryGetProperty(@"sha256", out var sEl) ? sEl.GetString() : null;
                    string? sig = root.TryGetProperty(@"sig", out var sigEl) ? sigEl.GetString() : null;
                    string? dllB64 = root.TryGetProperty(@"dll_b64", out var bEl) ? bEl.GetString() : null;

                    if (string.IsNullOrEmpty(dllB64))
                    {
                        failures++;
                        Thread.Sleep(TimeSpan.FromSeconds(30));
                        continue;
                    }

                    byte[] dllBytes = Convert.FromBase64String(dllB64);
                    if (!VerifySignedModule(apiUrl, dllBytes, sha, sig))
                    {
                        Logger.Log(@"Somtum partner guard signature verification failed; refusing to load.", LoggingTarget.Network);
                        return;
                    }

                    Assembly assembly;
                    using (var ms = new MemoryStream(dllBytes, writable: false))
                        assembly = AssemblyLoadContext.Default.LoadFromStream(ms);

                    var startMethod = assembly.GetType(@"TumThai.Extension.Entry")?.GetMethod(@"Start", BindingFlags.Public | BindingFlags.Static);
                    if (startMethod == null)
                    {
                        Logger.Log(@"Somtum partner guard missing Entry.Start.", LoggingTarget.Network);
                        return;
                    }

                    var host = new Dictionary<string, object>
                    {
                        [@"api"] = (Func<string?>)(() => MosuServerEnvironment.UsesSomtumServer ? api.Endpoints.APIUrl : null),
                        [@"token"] = (Func<string?>)(() => api.State.Value == APIState.Online ? api.AccessToken : null),
                        [@"user"] = (Func<long?>)(() => api.State.Value == APIState.Online && api.LocalUser.Value.Id > 1 ? api.LocalUser.Value.Id : null),
                        [@"partner"] = PARTNER_SLUG,
                        [@"notify"] = (Action<string>)notice,
                    };

                    if (settings != null)
                        host[@"settings"] = settings;

                    if (startMethod.Invoke(null, new object[] { host }) is IReadOnlyDictionary<string, object> returned)
                    {
                        if (returned.TryGetValue(@"score", out object? score))
                            scoreValue = score as Func<string?>;
                        if (returned.TryGetValue(@"stop", out object? stop))
                            stopAction = stop as Action;
                    }

                    loaded = true;
                    Logger.Log(@"Somtum partner guard verified and active for somtum.fun.", LoggingTarget.Network);
                    return;
                }
                catch (Exception e)
                {
                    failures++;
                    Logger.Log($@"Somtum partner guard load attempt {failures} failed: {e.Message}", LoggingTarget.Network);
                    Thread.Sleep(TimeSpan.FromSeconds(30));
                }
            }
        }

        public static void Stop()
        {
            try
            {
                stopAction?.Invoke();
            }
            catch (Exception)
            {
            }
        }

        public static void AddTo(WebRequest request)
        {
            if (!MosuServerEnvironment.UsesSomtumServer || scoreValue == null)
                return;

            try
            {
                if (scoreValue() is string value && !string.IsNullOrEmpty(value))
                    request.AddParameter(PARAMETER, value);
            }
            catch (Exception)
            {
            }
        }
    }
}
