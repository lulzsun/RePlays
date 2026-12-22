#if !WINDOWS
using RePlays.Classes.Utils;
using RePlays.Utils;
using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using static RePlays.Utils.Functions;

namespace RePlays.Services {
    /// <summary>
    /// Offers RePlays's helper plugin to Decky Loader when it is running on this machine. The
    /// plugin starts RePlays in Game Mode and opens its interface there.
    ///
    /// Decky has no install API for other programs, only for its own interface inside Steam.
    /// So that interface is asked to do it, through the loader's "execute_in_tab" method: it
    /// shows Decky's own install prompt, and nothing is installed unless the user confirms
    /// there. The plugin itself is downloaded by the loader from RePlays's web server.
    /// </summary>
    public static class DeckyService {
        const string LoaderUrl = "http://127.0.0.1:1337";
        public const string PluginName = "RePlays";

        /// <summary>absent, unavailable, installed, offered or failed</summary>
        public static string Status { get; private set; } = "absent";

        public static string PluginZip => Path.Join(GetStartupPath(), "decky", PluginName + ".zip");

        /// <summary>The version of the plugin shipped with this build, from the file next to it.</summary>
        public static string PluginVersion {
            get {
                var file = Path.Join(GetStartupPath(), "decky", "version.txt");
                return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
            }
        }

        public static void Start() {
            Task.Run(() => Offer(false));
        }

        /// <summary>
        /// Checks for Decky and has it prompt to install or update the plugin. Unasked, a
        /// version is offered once: declining the prompt is an answer too. The button in the
        /// settings offers it again (force).
        /// </summary>
        public static async Task<string> Offer(bool force) {
            try {
                Status = await OfferInternal(force);
            }
            catch (Exception e) {
                Logger.WriteLine($"Decky: {e.Message}");
                Status = "failed";
            }
            return Status;
        }

        /// <summary>
        /// Runs a script in Decky's interface, inside Steam, and gives the text it returned: null
        /// when Decky or Steam's interface did not answer.
        /// </summary>
        public static async Task<string> Execute(string code) {
            try {
                using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };
                string token = (await client.GetStringAsync(LoaderUrl + "/auth/token")).Trim();
                var result = await Execute(client, token, code);
                return result?.ValueKind == JsonValueKind.String ? result.Value.GetString() : null;
            }
            catch (Exception e) {
                Logger.WriteLine($"Decky: {e.Message}");
                return null;
            }
        }

        static async Task<JsonElement?> Execute(HttpClient client, string token, string code) {
            using HttpRequestMessage request = new(HttpMethod.Post, LoaderUrl + "/methods/execute_in_tab") {
                Content = JsonContent.Create(new { tab = "SharedJSContext", run_async = true, code }),
            };
            request.Headers.Add("X-Decky-Auth", token);
            using var response = await client.SendAsync(request);
            using var reply = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            // the loader wraps what the method returned, which wraps what the script returned
            var result = reply.RootElement.GetProperty("result");
            if (!reply.RootElement.GetProperty("success").GetBoolean() || result.ValueKind != JsonValueKind.Object || !result.GetProperty("success").GetBoolean()) {
                Logger.WriteLine($"Decky Loader is running, but its interface did not answer (is Steam open?): {result}");
                return null;
            }
            return result.GetProperty("result").Clone();
        }

        static async Task<string> OfferInternal(bool force) {
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };
            string token;
            try {
                token = (await client.GetStringAsync(LoaderUrl + "/auth/token")).Trim();
            }
            catch (Exception) {
                return "absent"; // no Decky Loader here
            }
            var version = PluginVersion;
            if (version == null || !File.Exists(PluginZip)) {
                Logger.WriteLine("Decky Loader is running, but this build comes without the plugin");
                return "unavailable";
            }
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(PluginZip))).ToLower();
            string artifact = $"http://127.0.0.1:{WebServer.Port}/decky/{PluginName}.zip";
            bool alreadyOffered = SettingsService.Settings.generalSettings.deckyOfferedVersion == version;

            // runs in Decky's interface, inside Steam. install types: 0 install, 2 update
            string code = $$"""
                (async () => {
                    const plugins = await DeckyBackend.call('loader/get_plugins');
                    const plugin = plugins.find(p => p.name === {{JsonSerializer.Serialize(PluginName)}});
                    if (plugin && plugin.version === {{JsonSerializer.Serialize(version)}}) return 'installed';
                    if ({{(alreadyOffered && !force ? "true" : "false")}}) return plugin ? 'outdated' : 'declined';
                    await DeckyBackend.call('utilities/install_plugin', {{JsonSerializer.Serialize(artifact)}}, {{JsonSerializer.Serialize(PluginName)}}, {{JsonSerializer.Serialize(version)}}, {{JsonSerializer.Serialize(hash)}}, plugin ? 2 : 0);
                    return 'offered';
                })()
                """;
            var result = await Execute(client, token, code);
            if (result == null) return "failed";
            string outcome = result.Value.GetString();
            Logger.WriteLine($"Decky plugin {version}: {outcome}");
            if (outcome == "offered") {
                SettingsService.Settings.generalSettings.deckyOfferedVersion = version;
                SettingsService.SaveSettings();
            }
            return outcome is "installed" or "offered" ? outcome : "available";
        }
    }
}
#endif
