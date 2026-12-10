using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Threading;

namespace Pomp.VisualStudio.Editor
{
    // One typing burst, one request. The same dismissal works before and after the dispatcher tick.
    internal sealed class InlineCompletionInput
    {
        private readonly DispatcherTimer timer;
        private CancellationTokenSource? pending;
        internal Dispatcher Dispatcher => timer.Dispatcher;

        internal InlineCompletionInput(Dispatcher dispatcher, Action elapsed)
        {
            timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromMilliseconds(320) };
            timer.Tick += (sender, args) => { timer.Stop(); elapsed(); };
        }

        internal void Restart() { Cancel(); timer.Start(); }
        internal CancellationToken BeginRequest() => (pending = new CancellationTokenSource()).Token;
        internal void Cancel()
        {
            timer.Stop();
            var previous = pending; pending = null;
            if (previous != null) { try { previous.Cancel(); } finally { previous.Dispose(); } }
        }

        internal static string Take(string suggestion, bool all, out string remainder)
        {
            if (all) { remainder = string.Empty; return suggestion; }
            var word = Regex.Match(suggestion, @"^\s*[\p{L}\p{M}\p{N}_]+");
            var end = word.Length;
            if (!word.Success)
            {
                while (end < suggestion.Length && char.IsWhiteSpace(suggestion[end])) end++;
                if (end < suggestion.Length) end += StringInfo.GetNextTextElement(suggestion, end).Length;
            }
            remainder = suggestion.Substring(end);
            return end == suggestion.Length ? suggestion : suggestion.Substring(0, end);
        }
    }
}
