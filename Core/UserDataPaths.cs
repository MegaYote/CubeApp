using System;
using System.IO;

namespace Cubuild
{
    /// <summary>All persistent, per-user files owned by Cubuild.</summary>
    public static class UserDataPaths
    {
        public const string ProfileDirectoryName = "Cubuild";

        public static string RootDirectory
        {
            get
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(localAppData))
                    throw new InvalidOperationException("The LocalAppData directory could not be resolved.");
                return Path.Combine(localAppData, ProfileDirectoryName);
            }
        }

        public static string SavesDirectory => Path.Combine(RootDirectory, "saves");
        public static string SettingsFile => Path.Combine(RootDirectory, "settings.json");
        public static string CustomContentDirectory => Path.Combine(RootDirectory, "CustomContent");
        public static string CustomBlocksFile => Path.Combine(CustomContentDirectory, "custom_blocks.json");
        public static string LogsDirectory => Path.Combine(RootDirectory, "logs");
        public static string NativeDirectory => Path.Combine(RootDirectory, "native");

        public static string GetLogFilePath(string fileName)
        {
            Directory.CreateDirectory(LogsDirectory);
            return Path.Combine(LogsDirectory, fileName);
        }

        /// <summary>Explicit self-check entry point: validates the standard game-data root.</summary>
        public static string RunSelfCheck()
        {
            string root = RootDirectory;
            string expectedRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProfileDirectoryName);
            if (!string.Equals(root, expectedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Cubuild user-data profile does not resolve to the standard game directory.");

            Directory.CreateDirectory(root);
            string report = "Cubuild user-data profile: " + root;
            File.WriteAllText(Path.Combine(root, "profile-path-selftest.txt"), report + Environment.NewLine);
            return report;
        }
    }
}
