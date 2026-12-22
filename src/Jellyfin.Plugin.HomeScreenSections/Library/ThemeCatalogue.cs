using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.HomeScreenSections.Library
{
    /// <summary>homelab: a library's themes, as its catalogue file lists them (<see cref="ThemeCatalogues"/>).</summary>
    public sealed class ThemeCatalogue
    {
        private static readonly JsonSerializerOptions s_options = new JsonSerializerOptions
        {
            // A null where the type says there is none is refused here, not met later as a NullReferenceException.
            RespectNullableAnnotations = true,
            // As the document around it: an element is read again from its text.
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };

        private ThemeCatalogue(IReadOnlyList<Theme> themes, IReadOnlyList<string> problems)
        {
            Themes = themes;
            Problems = problems;
        }

        /// <summary>The themes that can be shown, in the file's order.</summary>
        public IReadOnlyList<Theme> Themes { get; }

        /// <summary>What was left out or won't show, one line each, naming the theme.</summary>
        public IReadOnlyList<string> Problems { get; }

        /// <summary>
        /// Reads a catalogue's text. The files are edited by hand, so comments and trailing commas are allowed, and a
        /// theme with something wrong in it is left out alone.
        /// </summary>
        /// <exception cref="JsonException">The text isn't JSON, or has no list of themes.</exception>
        public static ThemeCatalogue Parse(string text)
        {
            using JsonDocument document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("themes", out JsonElement list)
                || list.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("no \"themes\" list");
            }

            List<Theme> themes = new List<Theme>();
            List<string> problems = new List<string>();
            int place = 0;
            foreach (JsonElement element in list.Deserialize<JsonElement[]>(s_options) ?? Array.Empty<JsonElement>())
            {
                place++;
                string name = "theme " + (NameOf(element) ?? "number " + place.ToString(CultureInfo.InvariantCulture));
                try
                {
                    Theme? theme = element.Deserialize<Theme>(s_options);
                    if (theme == null || string.IsNullOrWhiteSpace(theme.Id) || string.IsNullOrWhiteSpace(theme.Name) || theme.Films.Count == 0)
                    {
                        problems.Add(name + " left out: it needs an id, a name and films");
                        continue;
                    }

                    if (theme.Season is { IsValid: false })
                    {
                        problems.Add(name + " is never in season: its dates aren't MM-dd");
                    }

                    themes.Add(theme);
                }
                catch (JsonException e)
                {
                    problems.Add(name + " left out: " + e.Message);
                }
            }

            return new ThemeCatalogue(themes, problems);
        }

        private static string? NameOf(JsonElement theme)
            => theme.ValueKind == JsonValueKind.Object && theme.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;

        /// <summary>One shelf. The file's other members (a blurb, a film's title and year) are for people.</summary>
        public sealed class Theme
        {
            [JsonPropertyName("id")]
            public string Id { get; init; } = string.Empty;

            [JsonPropertyName("name")]
            public string Name { get; init; } = string.Empty;

            [JsonPropertyName("season")]
            public Season? Season { get; init; }

            [JsonPropertyName("films")]
            public IReadOnlyList<Film?> Films { get; init; } = Array.Empty<Film?>();
        }

        /// <summary>A film or show of the theme; one without an id, or a null in the list, matches nothing, like one the library doesn't hold.</summary>
        public sealed class Film
        {
            [JsonPropertyName("tmdb")]
            [JsonConverter(typeof(TmdbIdConverter))]
            public string? Tmdb { get; init; }
        }

        /// <summary>A yearly window, "MM-dd" to "MM-dd" inclusive; it may run over the new year.</summary>
        public sealed class Season
        {
            [JsonPropertyName("from")]
            public string From { get; init; } = string.Empty;

            [JsonPropertyName("to")]
            public string To { get; init; } = string.Empty;

            [JsonIgnore]
            public bool IsValid => TryParse(From, out _) && TryParse(To, out _);

            public bool Covers(DateTime day)
            {
                if (!TryParse(From, out int from) || !TryParse(To, out int to))
                {
                    return false;
                }

                int today = (day.Month * 100) + day.Day;
                return from <= to ? today >= from && today <= to : today >= from || today <= to;
            }

            private static bool TryParse(string monthDay, out int value)
            {
                value = 0;
                string[] parts = monthDay.Split('-');
                if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int m)
                    || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int d)
                    || m is < 1 or > 12 || d is < 1 or > 31)
                {
                    return false;
                }

                value = (m * 100) + d;
                return true;
            }
        }

        // "603" or 603: both are how people write an id.
        private sealed class TmdbIdConverter : JsonConverter<string>
        {
            public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
                => reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString()?.Trim(),
                    JsonTokenType.Number when reader.TryGetInt64(out long id) => id.ToString(CultureInfo.InvariantCulture),
                    _ => throw new JsonException("a \"tmdb\" that is neither text nor a whole number")
                };

            public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
        }
    }
}
