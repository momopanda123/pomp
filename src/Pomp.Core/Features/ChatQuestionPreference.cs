using System;
using System.IO;
using Pomp.Internal;

namespace Pomp.Features
{
    /// <summary>The per-user preference read by every chat engine at prompt and tool admission, not a launch setting.</summary>
    public static class ChatQuestionPreference
    {
        internal const string Module = "./extensions/questions.ts";
        internal const string Capability = "pomp-question-policy";
        // The same text as questions.ts sends while Q&A is OFF: tool use is decided by the permission mode, never by a question.
        internal const string TextOnlyInstruction = "Interactive questions are off. If the task itself is ambiguous, ask in ordinary chat text and end the turn; do not choose for the user. Never ask whether to use a tool, run a command or control the screen, neither through ask nor as a question in the reply: the enabled tools and the permission mode already decide that. Call the tool when the step serves the request; the host asks the user when an approval is required.";
        internal static event Action<string>? Changed;

        public static string FilePath(string directory) => Path.Combine(directory, "questions.enabled");

        /// <summary>The preference of an automation run's engine: never written, and the guard reads a missing file as OFF.</summary>
        internal static string UnattendedFilePath(string directory) => Path.Combine(directory, "questions.unattended");

        // Create once, atomically, even when two Visual Studio instances start together. Never replace an existing choice.
        public static void Initialize(string directory, bool enabled)
        {
            var path = FilePath(directory);
            if (File.Exists(path)) return;
            Directory.CreateDirectory(directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, enabled ? "true" : "false");
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temp); }
        }

        internal static bool Enabled(string directory)
        {
            try
            {
                using var stream = new FileStream(FilePath(directory), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return stream.Length == 4 && stream.ReadByte() == 't' && stream.ReadByte() == 'r' && stream.ReadByte() == 'u' && stream.ReadByte() == 'e';
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { return false; }
        }

        internal static void Set(string directory, bool enabled) => AtomicFile.WriteAllText(FilePath(directory), enabled ? "true" : "false");
        internal static void Publish(string directory) => Changed?.Invoke(directory);
    }
}
