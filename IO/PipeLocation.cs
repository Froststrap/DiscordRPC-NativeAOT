using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DiscordRPC.IO
{
    /// <summary>
    /// Finds the pipes the Discord client may be listening on
    /// </summary>
    public static class PipeLocation
    {
        const string DiscordPipePrefix = @"discord-ipc-";
        internal const int MaximumPipeVariations = 10;

        static readonly string[] LinuxPackageManagers = new string[]
        {
            "app/com.discordapp.Discord/",          // Flatpak
            "snap.discord/",                        // Snap
            ".flatpak/dev.vencord.Vesktop/xdg-run", // Vesktop (Flatpak)
        };

        /// <summary>
        /// Get all possible pipe names for the current platform.
        /// </summary>
        /// <param name="startPipe">The first pipe index (0-9) to include.</param>
        /// <returns>The pipe names on Windows, and the full socket paths on other platforms.</returns>
        public static IEnumerable<string> GetPipes(int startPipe = 0) => GetPipes(startPipe, MaximumPipeVariations);

        internal static IEnumerable<string> GetPipes(int start, int end)
        {
            IEnumerable<string> names = Enumerable.Range(start, Math.Max(end - start, 0)).Select(i => $"{DiscordPipePrefix}{i}");

            if (OperatingSystem.IsWindows())
                return names;

            return UnixDirectories().Distinct(StringComparer.Ordinal).SelectMany(directory => names.Select(name => Path.Combine(directory, name)));
        }

        /// <summary>
        /// Gets the index at the end of a pipe's name
        /// </summary>
        internal static int GetIndex(string pipe)
            => int.TryParse(pipe.AsSpan(pipe.LastIndexOf('-') + 1), out int index) ? index : 0;

        private static IEnumerable<string> UnixDirectories()
        {
            foreach (string variable in new[] { "XDG_RUNTIME_DIR", "TMPDIR", "TMP", "TEMP" })
            {
                string value = Environment.GetEnvironmentVariable(variable);

                if (string.IsNullOrWhiteSpace(value))
                    continue;

                foreach (string directory in WithPackageManagers(value))
                    yield return directory;
            }

            foreach (string directory in WithPackageManagers("/tmp"))
                yield return directory;

            //TMPDIR may be missing or overridden (such as by a nix shell), but Discord always uses the GUI session's own one
            if (OperatingSystem.IsMacOS())
            {
                foreach (string directory in MacTemporaryDirectories())
                    yield return directory;
            }
        }

        private static IEnumerable<string> WithPackageManagers(string directory)
        {
            if (!Directory.Exists(directory))
                yield break;

            yield return directory;

            foreach (string packageManager in LinuxPackageManagers)
            {
                string nested = Path.Combine(directory, packageManager);

                if (Directory.Exists(nested))
                    yield return nested;
            }
        }

        private static IEnumerable<string> MacTemporaryDirectories()
        {
            foreach (string level1 in Entries("/private/var/folders"))
            {
                foreach (string level2 in Entries(level1))
                {
                    string temp = Path.Combine(level2, "T");

                    if (Entries(temp, $"{DiscordPipePrefix}*").Length > 0)
                        yield return temp;
                }
            }
        }

        private static string[] Entries(string path, string pattern = "*")
        {
            try { return Directory.GetFileSystemEntries(path, pattern); }
            catch (Exception) { return Array.Empty<string>(); } //Other users' folders can't be read
        }
    }
}
