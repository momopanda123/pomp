using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Pomp.Diagnostics;

namespace Pomp.Hosting
{
    /// <summary>The private folder of each native worker's omp (<c>omp\worker-&lt;host pid&gt;-&lt;id&gt;</c>).</summary>
    internal static class WorkerDirectories
    {
        private const string Prefix = "worker-";
        private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
        private const int Attempts = 40;

        internal static string New(string dataDirectory, int hostProcessId, string id) =>
            Path.Combine(Path.GetFullPath(dataDirectory), "omp", Prefix + hostProcessId.ToString(CultureInfo.InvariantCulture) + "-" + id);

        /// <summary>Deletes the folder as soon as the ended omp has let go of its files.</summary>
        internal static async Task DeleteAsync(string directory, IPompLogger logger)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (TryDelete(directory, out var error)) return;
                if (attempt == Attempts)
                {
                    logger.Warn("Could not delete the worker folder '" + directory + "': " + error);
                    return;
                }
                await Task.Delay(RetryDelay).ConfigureAwait(false);
            }
        }

        /// <summary>Deletes what earlier hosts left behind. Several Visual Studio windows share the data folder: a folder that may be in use stays.</summary>
        internal static void DeleteStale(string dataDirectory, int hostProcessId, Func<int, bool> isRunning, IPompLogger logger)
        {
            try
            {
                var parent = Path.Combine(Path.GetFullPath(dataDirectory), "omp");
                if (!Directory.Exists(parent)) return;
                foreach (var directory in Directory.GetDirectories(parent, Prefix + "*"))
                {
                    var name = Path.GetFileName(directory).Substring(Prefix.Length);
                    var dash = name.IndexOf('-');
                    if (dash > 0 && int.TryParse(name.Substring(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                    {
                        if (pid == hostProcessId || isRunning(pid)) continue;
                    }
                    // Earlier versions did not name the host. Their clean-up removed the configuration first and stopped at the open database.
                    else if (File.Exists(Path.Combine(directory, "config.yml")) || DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) < TimeSpan.FromHours(1)) continue;
                    if (!TryDelete(directory, out var error)) logger.Debug("Could not delete the stale worker folder '" + directory + "': " + error);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                logger.Debug("Stale worker folder clean-up failed: " + ex.Message);
            }
        }

        private static bool TryDelete(string directory, out string? error)
        {
            error = null;
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
                return true;
            }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
