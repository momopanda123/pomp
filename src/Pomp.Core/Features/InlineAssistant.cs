using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace Pomp.Features
{
    public sealed class InlineRequest
    {
        public bool IsCaption { get; set; }
        public bool IsEdit { get; set; }
        public string Prefix { get; set; } = string.Empty;
        public string Selection { get; set; } = string.Empty;
        public string Suffix { get; set; } = string.Empty;
        public string Instruction { get; set; } = string.Empty;
        public string Language { get; set; } = string.Empty;
    }
    public interface IInlineModelSettings
    {
        /// <summary>The editor model: empty = automatic (omp's fast model), <c>@chat</c> = the chat model, else a model string (<c>provider/id</c>).</summary>
        string? InlineModel { get; }
        /// <summary>How long one automatic completion may take, in seconds (<see cref="InlineCompletionLimits"/>).</summary>
        int InlineCompletionTimeoutSeconds { get; }
    }

    /// <summary>Bounds of the completion time limit option; a value outside them is clamped.</summary>
    public static class InlineCompletionLimits
    {
        public const int DefaultSeconds = 10, MinSeconds = 2, MaxSeconds = 60;
    }

    /// <summary>Saves the editor model chosen in the chat window (the same options value as <see cref="IInlineModelSettings.InlineModel"/>).</summary>
    public interface IInlineModelSettingsWriter
    {
        Task SetInlineModelAsync(string value, CancellationToken cancellationToken);
    }

    /// <summary>omp model roles configured in POMP (<c>smol</c>, <c>slow</c>, <c>task</c>, <c>plan</c>, <c>commit</c>, <c>vision</c>).</summary>
    public interface IModelRoleSettings
    {
        /// <summary>Configured role -> model string (<c>provider/id</c>); empty or absent means engine default.</summary>
        IReadOnlyDictionary<string, string> ModelRoles { get; }
    }

    /// <summary>Saves one omp model role chosen in the chat window (written into the live omp overlay).</summary>
    public interface IModelRoleSettingsWriter
    {
        Task SetModelRoleAsync(string role, string value, CancellationToken cancellationToken);
    }

    /// <summary>Canonical list and normalization of the omp <c>modelRoles</c> keys managed by POMP.</summary>
    public static class ModelRoleSettings
    {
        public static readonly string[] SupportedRoles = { "smol", "slow", "task", "plan", "commit", "vision" };

        public static readonly IReadOnlyDictionary<string, string> Empty =
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

        public static bool IsSupported(string? role)
        {
            if (string.IsNullOrEmpty(role)) return false;
            foreach (var candidate in SupportedRoles)
                if (string.Equals(candidate, role, StringComparison.Ordinal)) return true;
            return false;
        }

        public static string NormalizeValue(string? value)
        {
            var trimmed = (value ?? string.Empty).Trim();
            if (trimmed.Length == 0 || trimmed.Any(char.IsControl) || AcpCatalog.IsReserved(trimmed)) return string.Empty;
            return trimmed.Length <= 512 ? trimmed : trimmed.Substring(0, 512);
        }

        public static string Fingerprint(IReadOnlyDictionary<string, string>? roles)
        {
            var text = new StringBuilder();
            foreach (var role in SupportedRoles)
            {
                text.Append(role).Append('=');
                if (roles != null && roles.TryGetValue(role, out var raw)) text.Append(NormalizeValue(raw));
                text.Append('\n');
            }
            return text.ToString();
        }
    }
    public static class InlineEditText
    {
        /// <summary>
        /// Fits a model's replacement for a selection to the document: its line breaks become the document's (<paramref name="lineEnding"/>),
        /// and the selection's own trailing line break is kept or left out as it was — models trim or add one, and a CRLF file must not get
        /// LF lines (the file would end up with mixed line endings).
        /// </summary>
        public static string FitReplacement(string replacement, string selection, string lineEnding)
        {
            var text = (replacement ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            if (selection.Length > 0)
            {
                var selectionEndsWithBreak = selection.EndsWith("\n", System.StringComparison.Ordinal) || selection.EndsWith("\r", System.StringComparison.Ordinal);
                var textEndsWithBreak = text.EndsWith("\n", System.StringComparison.Ordinal);
                if (selectionEndsWithBreak && !textEndsWithBreak) text += "\n";
                else if (!selectionEndsWithBreak && textEndsWithBreak) text = text.Substring(0, text.Length - 1);
            }

            return lineEnding == "\n" ? text : text.Replace("\n", lineEnding);
        }
    }

    /// <summary>Host-only identity of the editor snapshot. Never serialized into the model input.</summary>
    public sealed class InlineSource
    {
        public InlineSource(string root, string path, string sessionId, Func<CancellationToken, Task> checkEditor)
        {
            Root = root;
            Path = path;
            SessionId = sessionId;
            CheckEditor = checkEditor ?? throw new ArgumentNullException(nameof(checkEditor));
        }

        public string Root { get; }
        public string Path { get; }
        public string SessionId { get; }
        internal Func<CancellationToken, Task> CheckEditor { get; }
    }

    public interface IInlineAssistant
    {
        Task<string> CompleteInlineAsync(InlineRequest request, InlineSource source, CancellationToken cancellationToken);
    }
}
