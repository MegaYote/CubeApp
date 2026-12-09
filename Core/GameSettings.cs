using System;
using System.IO;
using System.Text.Json;

namespace Cubuild
{
    /// <summary>Small set of persistent game preferences.</summary>
    public sealed class GameSettings
    {
        // Planar reflections are the accurate mirror path and the default; screen-space is the
        // opt-out for machines that would rather skip the extra reflected scene passes.
        public bool FancyReflections { get; set; } = true;

        /// <summary>Controls the Disco Block's 16x16 pixel filter.</summary>
        public bool AdvancedDiscoMechanics { get; set; } = true;

        public static GameSettings Load(string path)
        {
            if (!File.Exists(path)) return new GameSettings();
            try
            {
                return JsonSerializer.Deserialize<GameSettings>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? new GameSettings();
            }
            catch (JsonException)
            {
                // A malformed preferences file must not prevent the game from starting.
                return new GameSettings();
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
