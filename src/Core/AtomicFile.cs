// Bingebase media server plugins. GPL-3.0-only.
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace Bingebase.MediaServers.Core
{
    /// <summary>
    /// Whole-file writes that never leave a half-written file: write a temp file next to it, flush
    /// to disk, then rename over the old one. A crash mid-write leaves the previous file intact.
    /// </summary>
    public static class AtomicFile
    {
        private static readonly ConcurrentDictionary<string, object> Locks = new ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        /// <summary>One lock per full path, shared by every instance in the process.</summary>
        public static object LockFor(string path) => Locks.GetOrAdd(Path.GetFullPath(path), _ => new object());

        /// <param name="restrict">Called on the temp file before any content is written (owner-only permissions for secrets).</param>
        public static void Write(string path, string content, Action<string>? restrict = null)
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(folder))
            {
                Directory.CreateDirectory(folder);
            }

            var temp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    restrict?.Invoke(temp);
                    var bytes = new UTF8Encoding(false).GetBytes(content);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }

        /// <summary>Moves an unreadable file aside ("name.corrupt-20261211T201503Z") so it can be looked at later.</summary>
        public static void SetAside(string path, DateTime nowUtc)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Move(path, path + ".corrupt-" + nowUtc.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture));
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
