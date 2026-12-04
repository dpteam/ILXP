using System;
using System.IO;

namespace ILXP
{
    /// <summary>
    /// Resolves the "portable" storage mode: settings, logs and caches live next to the
    /// executable instead of under %APPDATA% or %TEMP%.
    ///
    /// Portable mode is enabled when the command line contains <c>--portable</c>
    /// (the CLI calls <see cref="Activate"/>) or when a marker file named
    /// <c>portable.txt</c> sits next to the executable, which is what a USB stick
    /// installation ships.
    /// </summary>
    internal static class PortableMode
    {
        private const string MarkerFileName = "portable.txt";

        private static readonly object SyncRoot = new object();

        /// <summary>Cached decision; null until the first probe.</summary>
        private static bool? resolved;

        /// <summary>Assembly location the cached decision was made for.</summary>
        private static string resolvedLocation;

        /// <summary>Set by <see cref="Activate"/>; survives assembly location changes.</summary>
        private static bool forced;

        /// <summary>
        /// True when portable mode is active. The answer is cached, but re-probed when
        /// the assembly location changes (for example after a shadow-copy load).
        /// </summary>
        internal static bool Enabled
        {
            get
            {
                lock (SyncRoot)
                {
                    string location = AssemblyLocation();
                    if (resolved.HasValue &&
                        string.Equals(location, resolvedLocation, StringComparison.Ordinal))
                    {
                        return resolved.Value;
                    }

                    resolvedLocation = location;
                    resolved = forced || MarkerExists();
                    return resolved.Value;
                }
            }
        }

        /// <summary>
        /// Forces portable mode on. Called by the command line parser when it sees
        /// <c>--portable</c>, before settings or logging are initialised.
        /// </summary>
        internal static void Activate()
        {
            lock (SyncRoot)
            {
                forced = true;
                // Drop the cached answer so the next probe re-evaluates the marker too.
                resolved = null;
                resolvedLocation = null;
            }
        }

        /// <summary>
        /// Folder that contains the executable. Falls back to the current directory when
        /// the assembly location is unavailable (some custom loaders return an empty path).
        /// </summary>
        internal static string BaseDirectory
        {
            get
            {
                try
                {
                    string location = AssemblyLocation();
                    if (!string.IsNullOrEmpty(location))
                    {
                        string directory = Path.GetDirectoryName(location);
                        if (!string.IsNullOrEmpty(directory))
                        {
                            return directory;
                        }
                    }
                }
                catch (Exception)
                {
                    // Fall through to the current directory below.
                }
                return Environment.CurrentDirectory;
            }
        }

        /// <summary>
        /// Short ASCII text for the settings dialog that explains why storage is where it is:
        /// the marker file, the command line flag, or the normal user profile.
        /// </summary>
        internal static string DescribeSource()
        {
            if (!Enabled)
            {
                return "profile (%APPDATA%)";
            }
            return MarkerExists() ? "portable.txt next to the exe" : "--portable";
        }

        private static bool MarkerExists()
        {
            try
            {
                return File.Exists(Path.Combine(BaseDirectory, MarkerFileName));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string AssemblyLocation()
        {
            try
            {
                return typeof(PortableMode).Assembly.Location ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
