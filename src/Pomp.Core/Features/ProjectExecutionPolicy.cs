using System;
using System.IO;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Linq;
using Newtonsoft.Json.Linq;
using Pomp.Hosting;
using Pomp.Permissions;
using Pomp.Internal;
namespace Pomp.Features
{
    /// <summary>
    /// Optional project tool policy (<c>.pomp/permissions.json</c>): when present it is default-deny and only narrows what the
    /// normal approvals allow. Knowledge file reservations apply with or without a policy. Never an OS isolation guarantee.
    /// </summary>
    internal static class ProjectExecutionPolicy
    {
        /// <summary>Something exists at the policy path (a broken or unreadable policy still counts: it must fail closed, not be ignored).</summary>
        internal static bool Exists(string root)
        {
            if(string.IsNullOrWhiteSpace(root))return false;
            try
            {
                var file=Path.Combine(root,".pomp","permissions.json");
                return File.Exists(file)||Directory.Exists(file);
            }
            catch(Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is IOException || ex is UnauthorizedAccessException)
            {
                return true;
            }
        }

        internal static JObject? Read(string root)
        {
            if(string.IsNullOrWhiteSpace(root))return null;
            var file=Path.Combine(root,".pomp","permissions.json");ProjectData.CheckDirectPath(file);
            if(!File.Exists(file))
            {
                if(Directory.Exists(file))throw new InvalidOperationException("Project permission policy is not a file.");
                return null;
            }
            if(new FileInfo(file).Length>32768)throw new InvalidOperationException("Project permission policy is too large.");
            string text;
            using(var stream=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                var bytes=new byte[32769];int total=0,read;
                while(total<bytes.Length&&(read=stream.Read(bytes,total,bytes.Length-total))>0)total+=read;
                if(total>32768)throw new InvalidOperationException("Project permission policy is too large.");
                text=new System.Text.UTF8Encoding(false,true).GetString(bytes,0,total).TrimStart('\uFEFF');
            }
            var policy=JObject.Parse(text);
            Validate(policy);
            return policy;
        }
        /// <summary>Like the engine guard, treat a policy over its limits as unreadable.</summary>
        private static void Validate(JObject policy)
        {
            if(policy["version"]?.Type!=JTokenType.Integer||(int?)policy["version"]!=1||(string?)policy["default"]!="deny"||!(policy["rules"] is JArray rules)||rules.Count>100||policy.Properties().Any(p=>!new[]{"version","default","rules","requireSandbox","requireReviewedEdits"}.Contains(p.Name)))throw new InvalidOperationException("Invalid project permission policy.");
            foreach(var flag in new[]{"requireSandbox","requireReviewedEdits"})if(policy[flag]!=null&&policy[flag]!.Type!=JTokenType.Boolean)throw new InvalidOperationException("Invalid project restriction flag.");
            foreach(var item in rules)
            {
                if(item is not JObject rule || rule["tool"]?.Type!=JTokenType.String || !Regex.IsMatch((string)rule["tool"]!, @"\A(?:\*|[a-zA-Z0-9_.:-]{1,100})\z") || rule["effect"]?.Type!=JTokenType.String || !new[]{"allow","deny"}.Contains((string)rule["effect"]!) || rule.Properties().Any(p=>!new[]{"tool","effect","paths","commands"}.Contains(p.Name))) throw new InvalidOperationException("Invalid project policy rule.");
                foreach(var key in new[]{"paths","commands"}) if(rule[key]!=null)
                {
                    if(rule[key] is not JArray values || values.Count==0 || values.Count>30 || values.Any(v=>v.Type!=JTokenType.String || v.ToString().Length==0 || v.ToString().Length>4096 || v.ToString().Contains('\0'))) throw new InvalidOperationException("Invalid project policy constraint.");
                    if(key=="paths" && values.Any(v=>Path.IsPathRooted(v.ToString()) || Regex.IsMatch(v.ToString(), @"\A[A-Za-z]:") || v.ToString().StartsWith("\\",StringComparison.Ordinal) || v.ToString().Replace('\\','/').Split('/').Contains(".."))) throw new InvalidOperationException("Policy path is invalid.");
                    if(key=="paths")foreach(var value in values)ValidatePolicyPath(value.ToString());
                }
            }
        }
        // Without .pomp/permissions.json the normal approval model applies (reads run, changes and execution ask first): installing the
        // extension must be enough. A policy file only narrows that; project hooks alone require one (HookExecutionPolicy).
        internal const string MissingPolicy = "No .pomp/permissions.json is configured.";
        /// <param name="allowImplicitTeamMessage">
        /// False for an ACP agent's own tool: one that happens to be named <c>team_message</c> or <c>resolve</c> is not POMP's or omp's,
        /// so it needs an allow rule and gets no exemption from path rules.
        /// </param>
        public static string? CheckTool(string root, string tool, JObject args, ToolFileRoots roots = default, bool allowImplicitTeamMessage = true)
        {
            try
            {
                if (TouchesKnowledge(root, tool, args, roots)) return KnowledgeFileGuard.Reason;
                var policy=Read(root); if(policy==null)return null;
                // Rules belong to the original workspace; their relative paths apply in the tool's copy.
                var cwdRoot = roots.Worktree ?? root;
                if((bool?)policy["requireSandbox"]==true)return "Required OS sandbox has not been verified; project tools are blocked.";
                var cwd=args["cwd"]; if(cwd==null || cwd.Type==JTokenType.Null)cwd=args["workdir"];
                if(cwd!=null && cwd.Type!=JTokenType.Null && (cwd.Type!=JTokenType.String || !SamePath(Path.GetFullPath(cwdRoot),Path.GetFullPath(Path.Combine(cwdRoot,(string)cwd!)))))return "Tool-specific working-directory override is not allowed by the project filter.";
                // A message to a teammate reaches no file or process, so it needs no allow rule; a deny rule still stops it.
                var allowed=allowImplicitTeamMessage && tool==HostControlTools.TeamMessage;
                // These name no file, so "every tool, in this folder" does not mean them. The edit that `resolve` applies was judged when it was staged.
                var pathless=allowImplicitTeamMessage && tool is HostControlTools.TeamMessage or "resolve";
                foreach(var rule in ((JArray)policy["rules"]!).Cast<JObject>())
                {
                    var deny=(string?)rule["effect"]=="deny";
                    // Host workers do what `task` does: a rule that denies `task` denies them too. Allowing `task` does not allow them.
                    // Mirrors the engine guard (Pomp.OmpExtension extensions/permissions.ts).
                    if((string?)rule["tool"]!="*" && (string?)rule["tool"]!=tool &&
                       !(deny && (string?)rule["tool"]=="task" && (tool==HostControlTools.DelegateTask || tool==HostControlTools.RunTeam)))continue;
                    if(deny && pathless && (string?)rule["tool"]=="*" && rule["paths"]!=null)continue;
                    if(rule["paths"] is JArray paths && !PathsMatch(cwdRoot,paths,tool,args,deny))continue;
                    if(rule["commands"] is JArray commands && (args["command"]?.Type!=JTokenType.String || !commands.Values<string>().Contains((string)args["command"]!,StringComparer.Ordinal)))continue;
                    if(deny)return "Denied by a matching .pomp/permissions.json rule.";
                    allowed=true;
                }
                return allowed ? null : "Denied by .pomp/permissions.json: no matching allow rule.";
            }
            catch(Exception ex){return "Project tool policy cannot be established: "+ex.Message;}
        }
        public static void RequireTool(string root,string tool,JObject args)
        {
            var error=CheckTool(root,tool,args);if(error!=null)throw new InvalidOperationException(error);
        }
        private static void ValidatePolicyPath(string value)
        {
            if(value.Contains('~'))throw new InvalidOperationException("Policy path is invalid.");
            var normalized=string.Join("/",value.Replace('\\','/').Split('/').Where(part=>part.Length>0 && part!="."));
            if(normalized.Length>0)PortableRelativePath.Validate(normalized,4096);
        }
        private static bool SamePath(string a,string b)=>string.Equals(a.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),b.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar),Path.DirectorySeparatorChar=='\\'?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
        private static bool ContainsPath(string folder,string target)
        {
            var prefix=folder.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar)+Path.DirectorySeparatorChar;
            return SamePath(folder,target)||target.StartsWith(prefix,Path.DirectorySeparatorChar=='\\'?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
        }
        private static readonly Regex HashlineTag=new Regex(@"#[0-9a-fA-F]{4}\z",RegexOptions.CultureInvariant);
        private static string Unquote(string value)
        {
            var text=value.Trim();
            return text.Length>=2&&(text[0]=='"'||text[0]=='\'')&&text[text.Length-1]==text[0]?text.Substring(1,text.Length-2):text;
        }
        /// <summary>Every path a textual edit names: sloppy file sections, hashline edits and moves, or apply_patch headers. Mirrors the engine guard (Pomp.OmpExtension lib/tool-targets.ts).</summary>
        private static void CollectPatchPaths(string text,Action<string?> add,Action<string?> addLiteral)
        {
            if(text.Length>0&&text[0]=='\uFEFF')text=text.Substring(1);
            var sloppy=text.TrimStart().StartsWith("@@:",StringComparison.Ordinal);
            foreach(var rawLine in text.Split('\n'))
            {
                if(sloppy)
                {
                    // Only column-zero, unescaped @@:open rows are headers. Everything else can be literal source.
                    if(rawLine.StartsWith("@@:open ",StringComparison.Ordinal))
                    {
                        var target=rawLine.Substring(8).Trim();
                        if(target.Length>0)addLiteral(target[0]=='"'?Newtonsoft.Json.JsonConvert.DeserializeObject<string>(target):target);
                    }
                    continue;
                }
                var line=(rawLine.EndsWith("\r",StringComparison.Ordinal)?rawLine.Substring(0,rawLine.Length-1):rawLine).TrimEnd();
                if(line.StartsWith("[",StringComparison.Ordinal)&&line.EndsWith("]",StringComparison.Ordinal)){add(Unquote(HashlineTag.Replace(line.Substring(1,line.Length-2).Trim(),string.Empty)));continue;}
                var lead=line.TrimStart();
                if(lead.StartsWith("\u00B6",StringComparison.Ordinal)){add(Unquote(HashlineTag.Replace(lead.TrimStart('\u00B6').Trim(),string.Empty)));continue;}
                var move=Regex.Match(line,@"\A\s*MV\s+(.+)\z");
                if(move.Success){add(Unquote(move.Groups[1].Value));continue;}
                var header=Regex.Match(line,@"\A[ \t]*\*{3}[ \t]+(?:Add File|Update File|Delete File|Move to|Edit File):[ \t]*(.+)\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
                if(!header.Success)continue;
                var value=Unquote(header.Groups[1].Value);add(value);
                var all=Regex.Match(value,@"\A(.+?)[ \t]+all\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
                if(all.Success)add(Unquote(all.Groups[1].Value));
            }
        }
        /// <summary>
        /// A move or rename writes its destination too (hashline <c>MV</c>, <c>*** Move to</c>, <c>edits[].rename</c>, <c>lsp rename_file</c>):
        /// a path rule judges it like the file it starts from. Mirrors targetPaths in the engine guard (Pomp.OmpExtension extensions/permissions.ts).
        /// </summary>
        private static void AddMoveTargets(string tool,JObject args,Action<string> addTarget)
        {
            if(tool=="lsp")
            {
                if(args["action"]?.Type==JTokenType.String&&(string?)args["action"]=="rename_file"&&args["new_name"]?.Type==JTokenType.String)addTarget((string)args["new_name"]!);
                return;
            }
            if(tool!="edit"&&tool!="apply_patch")return;
            void AddLiteral(string? value)
            {
                if(!string.IsNullOrEmpty(value))addTarget(value!);
            }
            void Add(string? value)
            {
                if(value==null)return;
                var text=value.Trim();
                var header=Regex.Match(text,@"\A\[(.+)#[0-9a-fA-F]{4}\]\z");
                AddLiteral(header.Success?Unquote(header.Groups[1].Value):text);
            }
            foreach(var key in new[]{"path","_path"})if(args[key]?.Type==JTokenType.String)Add((string?)args[key]);
            if(args["paths"] is JArray paths)foreach(var value in paths)if(value.Type==JTokenType.String)Add((string?)value);
            if(args["edits"] is JArray edits)foreach(var edit in edits)if(edit is JObject item&&item["rename"]?.Type==JTokenType.String)Add((string?)item["rename"]);
            foreach(var key in new[]{"input","_input"})if(args[key]?.Type==JTokenType.String)CollectPatchPaths((string)args[key]!,Add,AddLiteral);
        }
        // Evaluate actual mutation endpoints independently of the optional policy and its 100-target limit.
        private static bool TouchesKnowledge(string root, string tool, JObject args, ToolFileRoots roots)
        {
            if (tool == "lsp")
            {
                if (args["action"]?.ToString() switch
                {
                    "rename" or "rename_file" => (bool?)args["apply"] == false,
                    "code_actions" => (bool?)args["apply"] != true,
                    _ => true,
                }) return false;
            }
            else if (tool is not ("write" or "edit" or "apply_patch" or "ast_edit" or "delete" or "move" or "rename"
                or "edit_buffer_hashline" or "rename_project_file" or "remove_project_file" or "apply_inline_edit" or IsolationResults.ApplyToolName))
                return false; // add_project_file is relative to a VS project: PermissionGate checks its prepared absolute path.

            var blocked = false;
            void Check(string path) => blocked = blocked || KnowledgeFileGuard.Protected(root, path, roots);
            bool Protected(JToken? token) => token?.Type == JTokenType.String && KnowledgeFileGuard.Protected(root, (string)token!, roots);
            if (Protected(args["path"]) || Protected(args["file"]) || Protected(args["filePath"]) || Protected(args["file_path"])
                || Protected(args["destination"]) || Protected(args["oldPath"]) || Protected(args["newPath"])) return true;
            if ((tool is "move" or "rename" || args["destination"] != null)
                && (Protected(args["source"]) || Protected(args["from"]) || Protected(args["to"]))) return true;
            if ((tool == "rename_project_file" || tool == "lsp" && (string?)args["action"] == "rename_file")
                && (args["path"] ?? args["file"])?.Type == JTokenType.String
                && (args["newName"] ?? args["new_name"])?.Type == JTokenType.String)
            {
                var file = (string)(args["path"] ?? args["file"])!;
                var name = (string)(args["newName"] ?? args["new_name"])!;
                if (KnowledgeFileGuard.Protected(root, Path.Combine(Path.GetDirectoryName(file) ?? "", name), roots)) return true;
            }
            foreach (var key in new[] { "paths", "files", "edits" })
                if (args[key] is JArray entries)
                    foreach (var entry in entries)
                        if (entry is JObject item ? Protected(item["path"]) || Protected(item["rename"]) || Protected(item["destination"]) : key != "edits" && Protected(entry))
                            return true;
            AddMoveTargets(tool == "edit_buffer_hashline" ? "edit" : tool, args, Check);
            return blocked;
        }

        private static bool PathsMatch(string root,JArray folders,string tool,JObject args,bool deny)
        {
            var targets=new List<string>();
            foreach(var key in new[]{"path","file","file_path","filePath","source","destination","oldPath","newPath"})if(args[key]?.Type==JTokenType.String)targets.Add((string)args[key]!);
            if(args["files"] is JArray files)foreach(var file in files.Take(101)) { if(file.Type==JTokenType.String)targets.Add((string)file!);else if(file is JObject item&&item["path"]?.Type==JTokenType.String)targets.Add((string)item["path"]!); }
            if(args["paths"] is JArray paths)foreach(var value in paths.Take(101))if(value.Type==JTokenType.String)targets.Add((string)value!);
            AddMoveTargets(tool,args,value=>{if(targets.Count<=100&&!targets.Contains(value))targets.Add(value);});
            if(targets.Count==0||targets.Count>100)return deny;
            root=Path.GetFullPath(root);
            bool Match(string value)
            {
                try
                {
                    if(value.Length>4096||value.Contains('\0'))return deny;
                    if(Regex.IsMatch(value,@"\A[A-Za-z]:(?![/\\])"))return deny;
                    var full=Path.GetFullPath(Path.Combine(root,value));if(!ContainsPath(root,full))return deny;
                    var relative=full.Substring(root.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar).Length).TrimStart(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
                    if(relative.Length>0)ValidatePolicyPath(relative);
                    ProjectData.CheckDirectPath(full);
                    return folders.Values<string>().Any(folder=>ContainsPath(Path.GetFullPath(Path.Combine(root,folder!)),full));
                }
                catch{return deny;}
            }
            return deny?targets.Any(Match):targets.All(Match);
        }
        public static string? CheckHostPermission(string root,PermissionKind kind)
        {
            if(kind==PermissionKind.None)return null;
            try
            {
                var policy=Read(root);
                if(policy==null)return null;
                if((bool?)policy?["requireSandbox"]==true)return "Project requires OS isolation, which has not been accepted as safe. This mutation/execution is blocked.";
                if((bool?)policy?["requireReviewedEdits"]==true)return "The project's .pomp/permissions.json sets requireReviewedEdits. File changes and execution are blocked; ordinary approval cannot override this policy.";
                return null;
            }
            catch(Exception ex){return "Project policy cannot be established: "+ex.Message;}
        }
        public static void ThrowIfIsolationRequired(string root)
        {
            var error=CheckHostPermission(root,PermissionKind.ProcessExec);
            if(error!=null)throw new InvalidOperationException(error);
        }
    }
}
