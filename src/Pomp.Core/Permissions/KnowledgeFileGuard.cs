using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Pomp.Features;
using Pomp.Hosting;

namespace Pomp.Permissions
{
    // The workspace owns the policy. An isolated tool resolves relative targets in its
    // worktree, but both copies and the host's personal stores remain reserved.
    internal readonly struct ToolFileRoots
    {
        internal readonly string? Worktree;
        internal readonly string? UserHome;
        internal readonly string? DataDirectory;

        internal ToolFileRoots(string? worktree, string? userHome, string? dataDirectory)
        {
            Worktree = worktree;
            UserHome = userHome;
            DataDirectory = dataDirectory;
        }
    }

    /// <summary>Reserved knowledge paths, not a substring filter on prompts or source text.</summary>
    internal static class KnowledgeFileGuard
    {
        internal static string Reason => PompLanguage.Pick(
            "지식 파일은 직접 변경할 수 없어요. 요청한 변경은 manage_knowledge로, 제안은 propose_knowledge로 처리하세요.",
            "Do not change knowledge files directly. Use manage_knowledge for requested changes or propose_knowledge for suggestions.");

        private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex Store = new Regex(@"\Aknowledge(?:\.v\d+|\.backup)?\.(?:json|complete|lock)(?:\.lock)?\z", Options);
        private static readonly Regex Local = new Regex(@"\Aknowledge[^/\\]*\.(?:json|complete|lock)(?:\.lock)?\z", Options);
        private static readonly Regex Legacy = new Regex(@"\A[0-9a-f]{64}\.json(?:\.lock)?\z", Options);
        private static readonly Regex LegacyFolder = new Regex(@"\Aknowledge(?:-v2|-sessions|-order)?\z", Options);
        private static readonly Regex DriveAlias = new Regex(@"\A/(?:mnt/)?([a-z])(?:/|\z)", Options);
        private static readonly Regex ReadHeader = new Regex(@"\A\[(.+)#[0-9a-f]{4}\]\z", Options);
        private static readonly bool Windows = Path.DirectorySeparatorChar == '\\';

        internal static bool Protected(string? root, string target, ToolFileRoots roots)
        {
            try
            {
                var value = target.Trim().Trim('"');
                if (value.StartsWith("[", StringComparison.Ordinal)) value = ReadHeader.Replace(value, "$1").Trim('"', '\'');
                if (value.StartsWith(":", StringComparison.Ordinal)) value = value.Substring(1);
                if (value.StartsWith("@", StringComparison.Ordinal) && (value.StartsWith("@~/", StringComparison.Ordinal)
                    || value.StartsWith("@file://", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(value.Substring(1))))
                    value = value.Substring(1);
                if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !uri.IsFile) return false;
                    value = uri.LocalPath;
                }
                else if (value.Contains("://")) return false; // e.g. agent:// and local:// are not disk writes.
                if (value.Length == 0) return false;
                var workspace = string.IsNullOrWhiteSpace(root) ? Directory.GetCurrentDirectory() : root!;
                if (value[0] == '~') value = Path.Combine(ToolResourceFiles.Home(roots.UserHome), value.Substring(1).TrimStart('/', '\\'));
                if (Windows)
                {
                    // ACP diff locations can be URI paths without the file:// prefix.
                    if (value.Length > 3 && value[0] == '/' && value[2] == ':' && value[3] == '/') value = value.Substring(1);
                    value = Unprefix(DriveAlias.Replace(value, "$1:/").Replace('/', '\\'));
                    // A named stream and the explicit default stream still write the base file.
                    var colon = value.IndexOf(':', value.Length >= 2 && value[1] == ':' ? 2 : 0);
                    if (colon >= 0) value = value.Substring(0, colon);
                }
                else value = value.Replace('\\', '/');
                var full = Path.GetFullPath(Path.Combine(roots.Worktree ?? workspace, value)).TrimEnd('/', '\\', '.', ' ');
                if (Matches(full, workspace, roots)) return true;
                // Host tools already reject reparse points. Native and ACP paths can also be aliases
                // (including a new file underneath a junction), so check the resolved endpoint too.
                if (!Windows || full.Length < 3 || full[1] != ':') return false;
                var resolved = ResolveAlias(full);
                return resolved != null && Matches(resolved, workspace, roots);
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is NotSupportedException
                || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                // A malformed/non-file target is not a knowledge path; ordinary tool validation still applies.
                return false;
            }
        }

        private static bool Matches(string file, string workspace, ToolFileRoots roots)
        {
            var projectFolder = ProjectData.ProjectFolder(workspace);
            var homeFolder = ProjectData.ProjectFolder(ToolResourceFiles.Home(roots.UserHome));
            if (InsideOrSame(file, Path.Combine(projectFolder, KnowledgeStorageLayout.FolderName))
                || InsideOrSame(file, Path.Combine(ProjectData.LocalFolder(workspace), "knowledge-backups"))
                || roots.Worktree != null && InsideOrSame(file, Path.Combine(ProjectData.LocalFolder(roots.Worktree), "knowledge-backups"))
                || roots.Worktree != null && InsideOrSame(file, Path.Combine(ProjectData.ProjectFolder(roots.Worktree), KnowledgeStorageLayout.FolderName))
                || InsideOrSame(file, Path.Combine(homeFolder, KnowledgeStorageLayout.FolderName))
                || InsideOrSame(file, Path.Combine(homeFolder, "knowledge-backups")))
                return true;

            var name = Path.GetFileName(file);
            var folder = Path.GetDirectoryName(file);
            if (folder == null) return false;
            if (Local.IsMatch(name) && (Same(folder, ProjectData.LocalFolder(workspace))
                || roots.Worktree != null && Same(folder, ProjectData.LocalFolder(roots.Worktree)))) return true;
            if (Store.IsMatch(name) && (Same(folder, projectFolder)
                || roots.Worktree != null && Same(folder, ProjectData.ProjectFolder(roots.Worktree))
                || Same(folder, homeFolder))) return true;
            if (!Legacy.IsMatch(name) || !LegacyFolder.IsMatch(Path.GetFileName(folder))) return false;
            var data = roots.DataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pomp");
            return Same(Path.GetDirectoryName(folder), Path.GetFullPath(data).TrimEnd('/', '\\'));
        }

        private static bool InsideOrSame(string path, string folder) =>
            Same(path, folder) || path.StartsWith(folder + Path.DirectorySeparatorChar, Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool Same(string? a, string b) => string.Equals(a, b, Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static string Unprefix(string value) => value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + value.Substring(8)
            : value.StartsWith(@"\\?\", StringComparison.Ordinal) ? value.Substring(4) : value;

        // Metadata only, OPEN_EXISTING, share read/write/delete. Do not follow a missing leaf by
        // creating it: resolve its nearest existing parent and append the unsaved suffix instead.
        private static string? ResolveAlias(string file)
        {
            for (var path = file; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            {
                using var handle = CreateFile(@"\\?\" + path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    if (Marshal.GetLastWin32Error() is 2 or 3) continue;
                    return null;
                }
                var result = new StringBuilder(512);
                var length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 0);
                if (length >= result.Capacity)
                {
                    result.EnsureCapacity((int)length + 1);
                    length = GetFinalPathNameByHandle(handle, result, (uint)result.Capacity, 0);
                }
                if (length == 0 || length >= result.Capacity) return null;
                var canonical = Unprefix(result.ToString());
                return Same(canonical, path) ? null : canonical + file.Substring(path.Length);
            }
            return null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
    }
}
