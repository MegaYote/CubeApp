using System;
using System.IO;
using System.Text.Json;

namespace Cubuild
{
    /// <summary>Small per-profile settings owned by the Alternate Timeline build.</summary>
    public sealed class AlternateTimelineSettings
    {
        public bool FancyReflections { get; set; }

        public static AlternateTimelineSettings Load(string path)
        {
            if (!File.Exists(path)) return new AlternateTimelineSettings();
            try
            {
                return JsonSerializer.Deserialize<AlternateTimelineSettings>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new AlternateTimelineSettings();
            }
            catch (JsonException)
            {
                // A malformed preferences file must not prevent the game from starting.
                return new AlternateTimelineSettings();
            }
        }

        public void Save(string path)
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
    }
}
