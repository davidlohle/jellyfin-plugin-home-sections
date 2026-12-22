using System.Globalization;
using Jellyfin.Plugin.HomeScreenSections.Library;
using Jellyfin.Plugin.HomeScreenSections.Model.Dto;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Plugin.HomeScreenSections.Services
{
    /// <summary>
    /// homelab: one row as a viewer asked for it, and all that building it again later needs. It holds nothing of the
    /// HTTP request: only the parameters that rows read are taken from its query.
    /// </summary>
    internal sealed class RowRequest
    {
        // The parameters a row reads from the query (HomeScreen/Sections/NextUpSection.cs). A row that reads another
        // one needs it here, or it never sees it; a test holds the list against the sections' sources.
        internal const string EnableRewatching = "EnableRewatching";
        internal const string NextUpDateCutoff = "NextUpDateCutoff";

        public RowRequest(string section, HomeScreenSectionPayload payload, IQueryCollection? query)
        {
            Section = section;
            Payload = payload;
            Page = PageContext.Library;
            Dictionary<string, StringValues> read = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in (string[])[EnableRewatching, NextUpDateCutoff])
            {
                if (query != null && query.TryGetValue(name, out StringValues value) && !StringValues.IsNullOrEmpty(value))
                {
                    read[name] = value;
                }
            }

            Query = new QueryCollection(read);
            Key = new RowKey(payload.UserId, Page ?? string.Empty, section, payload.AdditionalData ?? string.Empty, Parameters(read));
        }

        public string Section { get; }

        public HomeScreenSectionPayload Payload { get; }

        /// <summary>The library page the row is on; null on home.</summary>
        public string? Page { get; }

        public IQueryCollection Query { get; }

        public RowKey Key { get; }

        // As the row reads them: rewatching is "true" or not, and the cutoff counts by the day, because the web client
        // sends "now minus N days", a new value every time.
        private static string Parameters(Dictionary<string, StringValues> read)
        {
            string rewatching = !read.TryGetValue(EnableRewatching, out StringValues r) ? string.Empty
                : string.Equals(r.FirstOrDefault(), "true", StringComparison.Ordinal) ? "true" : "false";
            string cutoff = read.TryGetValue(NextUpDateCutoff, out StringValues c)
                && DateTime.TryParse(c.FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime date)
                    ? date.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : string.Empty;
            return rewatching + "|" + cutoff;
        }
    }

    /// <summary>homelab: which answer a request is for. The viewer first: no two viewers share one.</summary>
    internal sealed record RowKey(Guid UserId, string Page, string Section, string AdditionalData, string Parameters);
}
