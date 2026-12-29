using System;
using System.IO;
using Newtonsoft.Json.Linq;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>Whether a conversation may switch on omp's computer use (docs/architecture.md §8.5).</summary>
    public enum ComputerUsePolicy
    {
        /// <summary>Off in every new conversation; the user switches it on for one conversation (default).</summary>
        PerConversation,

        /// <summary>Never: omp's computer helpers are denied and the page hides the toggle.</summary>
        Off,
    }

    /// <summary>The options behind computer use: who may switch it on, browser control, and whether inspection asks too.</summary>
    public sealed class ComputerUseOptions
    {
        public static readonly ComputerUseOptions Default = new ComputerUseOptions(ComputerUsePolicy.PerConversation, browser: false, confirmReads: false);

        public ComputerUseOptions(ComputerUsePolicy policy, bool browser, bool confirmReads, bool multiple = false)
        {
            Policy = policy;
            Browser = browser;
            ConfirmReads = confirmReads;
            Multiple = multiple;
        }

        public ComputerUsePolicy Policy { get; }

        /// <summary>omp's browser helpers (open and drive web pages); read when omp starts.</summary>
        public bool Browser { get; }

        /// <summary>Screenshots, window lists and accessibility reads ask too (otherwise only input, focus and clipboard writes ask).</summary>
        public bool ConfirmReads { get; }

        /// <summary>Several conversations may have the screen at the same time; otherwise one on the PC.</summary>
        public bool Multiple { get; }
    }

    /// <summary>Settings that carry <see cref="ComputerUseOptions"/>; a host without them gets <see cref="ComputerUseOptions.Default"/>.</summary>
    public interface IComputerUseSettings
    {
        ComputerUseOptions ComputerUse { get; }
    }

    public static class ComputerUse
    {
        /// <summary>The state file the extension's guard reads (<c>POMP_STATE_DIR</c>); a missing or unreadable file fails closed.</summary>
        public const string StateFileName = "computer-state.json";

        /// <summary>
        /// omp's approval policy for the overlay: deny when off. Otherwise none, so that the user's own omp policy holds:
        /// <see cref="ComputerUseOptions.ConfirmReads"/> is asked by the host's computer tool itself, once for each action.
        /// </summary>
        public static string? ApprovalPolicy(ComputerUseOptions options) => options.Policy == ComputerUsePolicy.Off ? "deny" : null;

        /// <summary>True for a typed <c>/computer</c> command (any arguments); the toggle is the page's, so the host refuses those.</summary>
        public static bool IsComputerCommand(string? text)
        {
            var trimmed = (text ?? string.Empty).TrimStart();
            try { trimmed = trimmed.Normalize(System.Text.NormalizationForm.FormKC).TrimStart(); }
            catch (ArgumentException) { /* Invalid Unicode still uses the conservative command boundary. */ }
            return trimmed.StartsWith("/computer", StringComparison.OrdinalIgnoreCase)
                && (trimmed.Length == 9 || !(char.IsLetterOrDigit(trimmed[9]) || trimmed[9] == '-' || trimmed[9] == '_'));
        }

        /// <summary>Writes the conversation's state for the extension's guard (atomic: the guard never reads half a file).</summary>
        public static void WriteState(string stateDirectory, string? sessionId, bool desktop, bool browser)
        {
            var state = new JObject
            {
                ["sessionId"] = sessionId,
                ["desktop"] = desktop,
                ["browser"] = browser,
                ["updatedAt"] = DateTime.UtcNow.ToString("o"),
            };
            AtomicFile.WriteAllText(Path.Combine(stateDirectory, StateFileName), state.ToString());
        }
    }
}
