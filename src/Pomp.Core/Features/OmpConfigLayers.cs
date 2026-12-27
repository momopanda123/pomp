using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Pomp.Diagnostics;
using Pomp.Hosting;
using YamlDotNet.Core;

namespace Pomp.Features
{
    /// <summary>The native array settings the overlay must preserve. Read them as YAML data, including flow mappings, indentless sequences and aliases.</summary>
    internal static class OmpConfigLayers
    {
        internal const int MaxBytes = 1024 * 1024;

        internal static string UserConfigPath(string? home, string? profile, string? launchDirectory = null)
        {
            var agent = NativeMcpConfig.AgentDirectory(home, profile, launchDirectory);
            var preferred = Path.Combine(agent, "config.yml");
            return File.Exists(preferred) || !File.Exists(Path.Combine(agent, "config.yaml")) ? preferred : Path.Combine(agent, "config.yaml");
        }
        internal static string ProjectConfigPath(string root) => Path.Combine(Path.GetFullPath(root), ".omp", "config.yml");

        internal sealed class LayerValues
        {
            internal readonly List<string> DisabledExtensions = new List<string>();
            internal readonly List<string> DisabledProviders = new List<string>();
            internal readonly List<string> CustomDirectories = new List<string>();
            internal bool HasRetryMaxRetries;
            /// <summary>The tools <c>tools.approval</c> gives a policy omp knows.</summary>
            internal readonly HashSet<string> ToolPolicies = new HashSet<string>(StringComparer.Ordinal);
            /// <summary><c>auth.broker.url</c>: omp reads the accounts from another machine.</summary>
            internal bool HasAuthBroker;
        }

        internal static LayerValues Read(string path, IPompLogger? logger, bool requireComplete = false)
        {
            try
            {
                ProjectData.CheckDirectPath(path);
                if (!File.Exists(path)) return new LayerValues();
                var doc = ResourceYaml.Mapping(ToolResourceFiles.Text(ToolResourceFiles.Read(path, MaxBytes)));
                var values = new LayerValues();
                if (doc.TryGetValue("disabledExtensions", out var disabled)) ReadStrings(disabled, values.DisabledExtensions);
                if (doc.TryGetValue("disabledProviders", out var providers)) ReadStrings(providers, values.DisabledProviders);
                if (doc.TryGetValue("skills", out var skills) && skills is Dictionary<string, object?> settings && settings.TryGetValue("customDirectories", out var dirs)) ReadStrings(dirs, values.CustomDirectories);
                if (doc.TryGetValue("retry", out var retry) && retry is Dictionary<string, object?> retrySettings && retrySettings.ContainsKey("maxRetries")) values.HasRetryMaxRetries = true;
                if (doc.TryGetValue("tools", out var tools) && tools is Dictionary<string, object?> toolSettings && toolSettings.TryGetValue("approval", out var approval) && approval is Dictionary<string, object?> policies)
                    foreach (var policy in policies)
                        if (ResourceYaml.StringValue(policy.Value)?.Trim().ToLowerInvariant() is "allow" or "deny" or "prompt") values.ToolPolicies.Add(policy.Key);
                if (doc.TryGetValue("auth", out var auth) && auth is Dictionary<string, object?> authSettings && authSettings.TryGetValue("broker", out var broker) && broker is Dictionary<string, object?> brokerSettings)
                    values.HasAuthBroker = brokerSettings.TryGetValue("url", out var url) && !string.IsNullOrWhiteSpace(ResourceYaml.StringValue(url));
                return values;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is YamlException || ex is DecoderFallbackException)
            {
                // Parser errors may quote nearby settings, including credentials. Report the file, never its contents.
                logger?.Warn("Could not read the omp configuration " + path + " (" + ex.GetType().Name + ").");
                // Do not overwrite an unreadable native disabled list with a permissive overlay.
                if (requireComplete) throw new InvalidOperationException(PompLanguage.Pick("omp 설정을 읽지 못해 스킬 설정을 적용하지 않았어요: ", "Skill settings were not applied because the omp configuration could not be read: ") + path);
                return new LayerValues();
            }
        }

        private static void ReadStrings(object? node, List<string> result)
        {
            if (node is not List<object?> list)
            {
                if (ResourceYaml.StringValue(node) is string one) result.Add(one);
                return;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            long bytes = 0;
            foreach (var item in list)
            {
                if (ResourceYaml.StringValue(item) is not string value) throw new YamlException("Expected a list of strings.");
                if (!seen.Add(value)) continue;
                bytes += Encoding.UTF8.GetByteCount(value);
                if (bytes > MaxBytes) throw new YamlException("YAML configuration list is too large.");
                result.Add(value);
            }
        }
    }
}
