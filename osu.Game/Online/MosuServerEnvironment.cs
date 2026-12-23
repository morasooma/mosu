using System;
using osu.Game.Online.API;

namespace osu.Game.Online
{
    public static class MosuServerEnvironment
    {
        public const string PublicServerUrl = @"https://morasooma.net";
        public const string SomtumProfileId = @"somtum";
        public const string SomtumServerUrl = @"https://osu.somtum.fun";
        public const string DefaultLazerOAuthClientId = @"5";
        public const string DefaultLazerOAuthClientSecret = @"FGc9GAtyHzeQDshWP5Ah7dega8hJACAJpQtw6OXk";

#if DEBUG
        public const string ServerUrl = @"http://127.0.0.1:18082";
#else
        public const string ServerUrl = PublicServerUrl;
#endif
        public const string PrimaryProxyServerUrl = @"https://proxy.morasooma.net";
        public const string SecondaryProxyServerUrl = @"https://proxy2.morasooma.net";

        // Prefer the secondary route when no explicit proxy is selected.
        public const string ProxyServerUrl = SecondaryProxyServerUrl;
        public const string UpdateFeedPath = @"/client/updates";
        public const string DevUpdateFeedPath = @"/api/v2/client-updates/dev";
        public const string InstallerPath = UpdateFeedPath + @"/mosu-stable-Setup.exe";
        public const string UpdateUrl = ServerUrl + UpdateFeedPath;
        public const string InstallerUrl = ServerUrl + InstallerPath;

        public static string GetServerUrl(MosuConnectionRoute route) => route switch
        {
            MosuConnectionRoute.Direct => ServerUrl,
            MosuConnectionRoute.Proxy1 => PrimaryProxyServerUrl,
            MosuConnectionRoute.Proxy2 => SecondaryProxyServerUrl,
            _ => ServerUrl,
        };

        public static string GetServerUrl(bool useConnectionProxy) =>
            GetServerUrl(useConnectionProxy ? MosuConnectionRoute.Proxy2 : MosuConnectionRoute.Direct);

        public static string ActiveApiUrl { get; set; } = ServerUrl;
        public static bool UsesMosuPresence => IsMosuServerUrl(ActiveApiUrl);
        public static bool UsesSomtumServer => IsSomtumServerUrl(ActiveApiUrl);

        public static int ServerExclusiveIdThreshold => UsesSomtumServer
            ? BeatmapApiProvider.SOMTUM_SERVER_EXCLUSIVE_ID_THRESHOLD
            : BeatmapApiProvider.DEFAULT_SERVER_EXCLUSIVE_ID_THRESHOLD;

        public static BeatmapCatalogueSource ResolveCatalogueSource(BeatmapCatalogueSource source)
            => source == BeatmapCatalogueSource.Auto && UsesSomtumServer
                ? BeatmapCatalogueSource.Server
                : source;

        public static string ResolveProfileApiUrl(string profileId, string apiUrl)
            => profileId == "default" ? ServerUrl : apiUrl;

        public static bool IsMosuServerUrl(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            return uri.IdnHost.Equals("morasooma.net", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.Equals("proxy.morasooma.net", StringComparison.OrdinalIgnoreCase)
                || uri.IdnHost.Equals("proxy2.morasooma.net", StringComparison.OrdinalIgnoreCase)
                || (uri.IsLoopback && uri.Port == 18082);
        }

        public static bool IsSomtumServerUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            string candidate = url.Trim();
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                Uri.TryCreate($"https://{candidate.TrimStart('/')}", UriKind.Absolute, out uri);

            if (uri == null || string.IsNullOrEmpty(uri.Host))
                return false;

            string host = uri.IdnHost.TrimEnd('.');
            return host.Equals("somtum.fun", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".somtum.fun", StringComparison.OrdinalIgnoreCase)
                || host.Equals("blueskychan.dev", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".blueskychan.dev", StringComparison.OrdinalIgnoreCase)
                || host.Equals("freedomdive.dev", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".freedomdive.dev", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsThirdPartyServer { get; set; }
        public static bool UsesStableProtocol { get; set; }
        public static bool SupportsSpecialRulesets { get; set; } = false;

        /// <summary>
        /// Whether the active server uses the lazer protocol required by break skipping.
        /// Stable servers do not expose the required gameplay capabilities.
        /// </summary>
        public static bool SupportsBreakSkipping => !UsesStableProtocol;

        /// <summary>
        /// Whether only osu!relax is supported as a special ruleset (true for the Mosu server).
        /// When true, autopilot and relax variants of other rulesets are not displayed.
        /// </summary>
        public static bool OnlyOsuRelax => !IsThirdPartyServer;
        public static string ActiveVersion { get; set; } = string.Empty;
        public static string ActiveVersionHash { get; set; } = string.Empty;
        public static bool DisableBeatmapStatusOverwrite { get; set; }
    }
}
