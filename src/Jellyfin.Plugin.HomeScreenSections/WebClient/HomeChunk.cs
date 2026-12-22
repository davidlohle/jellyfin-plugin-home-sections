using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.HomeScreenSections.Model;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.HomeScreenSections.WebClient
{
    /// <summary>
    /// homelab: guards the change to the web client's home script. It is made only when every name it relies on is where
    /// it's expected; otherwise the script is served as it came, which is Jellyfin's own home.
    /// </summary>
    internal sealed class HomeChunk
    {
        private const string c_seam = ",loadSections:";
        private static readonly TimeSpan s_patternLimit = TimeSpan.FromSeconds(1);

        private static readonly JsonSerializerOptions s_options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        private static readonly Lazy<Dictionary<string, ExpectedName[]>> s_expected = new Lazy<Dictionary<string, ExpectedName[]>>(ReadExpected);

        private readonly ILogger<HomeChunk> m_logger;
        private string? m_lastProblem; // the one logged last, exchanged whole: the script is asked for on every visit, and the same problem is said once

        public HomeChunk(ILogger<HomeChunk> logger)
        {
            m_logger = logger;
        }

        /// <summary>A name the change relies on, and the patterns that show it is still what it was.</summary>
        private sealed record ExpectedName(string Name, string[] Patterns);

        /// <summary>The script with <paramref name="change"/> made to it, or as it came when that isn't safe.</summary>
        public string Change(PatchRequestPayload content, string? jellyfinVersion, Func<PatchRequestPayload, string> change)
        {
            string original = content.Contents ?? string.Empty;
            string? problem;
            Exception? error = null;
            try
            {
                problem = FindProblem(original, jellyfinVersion);
                if (problem == null)
                {
                    string changed = change(content);
                    if (!Regex.IsMatch(changed, @"\{\{\w+_hook\}\}", RegexOptions.None, s_patternLimit))
                    {
                        return changed;
                    }

                    problem = "a name was left unfilled";
                }
            }
#pragma warning disable CA1031 // whatever went wrong, the page must still load: the script is served as it came
            catch (Exception e)
#pragma warning restore CA1031
            {
                error = e;
                problem = e.Message;
            }

            if (Interlocked.Exchange(ref m_lastProblem, problem) != problem)
            {
                m_logger.LogError(error, "Home Screen Sections doesn't fit this web client, so its rows are off and Jellyfin's own home shows: {Problem}", problem);
            }

            return original;
        }

        /// <summary>What the script lacks for this version's change to work; null when nothing.</summary>
        internal static string? FindProblem(string script, string? jellyfinVersion)
        {
            int seam = script.IndexOf(c_seam, StringComparison.Ordinal);
            if (seam < 0 || script.IndexOf(c_seam, seam + 1, StringComparison.Ordinal) >= 0)
            {
                return "it doesn't have \"" + c_seam + "\" exactly once";
            }

            // A version without a list isn't one this build is made for, and upstream's names for it are used unchecked.
            ExpectedName[]? expected = s_expected.Value.FirstOrDefault(x => jellyfinVersion?.StartsWith(x.Key, StringComparison.Ordinal) == true).Value;
            if (expected == null)
            {
                return null;
            }

            // The same letters mean other things in the script's other modules.
            int[] modules = Regex.Matches(script, @"[{,]\d+:function\(", RegexOptions.None, s_patternLimit).Select(x => x.Index).ToArray();
            string module = script[modules.LastOrDefault(x => x < seam)..modules.FirstOrDefault(x => x > seam, script.Length)];
            string[] missing = expected
                .Where(x => x.Patterns.Any(p => !Regex.IsMatch(module, p, RegexOptions.None, s_patternLimit)))
                .Select(x => x.Name)
                .ToArray();
            return missing.Length == 0 ? null : "not where they are expected: " + string.Join("; ", missing);
        }

        // By the start of the Jellyfin version; the file's "about" is for people.
        private static Dictionary<string, ExpectedName[]> ReadExpected()
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(typeof(HomeScreenSectionsPlugin).Namespace + ".WebClient.home-chunk.json");
            Dictionary<string, JsonElement>? all = stream == null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(stream);
            return (all ?? throw new InvalidOperationException("home-chunk.json is missing from the build"))
                .Where(x => x.Value.ValueKind == JsonValueKind.Array)
                .ToDictionary(x => x.Key, x => x.Value.Deserialize<ExpectedName[]>(s_options) ?? throw new JsonException("home-chunk.json lists nothing for " + x.Key), StringComparer.Ordinal);
        }
    }
}
