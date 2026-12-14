using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Windows;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Newtonsoft.Json;
using Pomp.Hosting;
using Pomp.Json;
using Pomp.Ui;

namespace Pomp.VisualStudio.Commands
{
    internal static class EditorCodeReference
    {
        internal static CodeReference Capture(IWpfTextView view, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (view.GetMultiSelectionBroker().HasMultipleSelections || view.Selection.Mode == TextSelectionMode.Box && !view.Selection.IsEmpty)
                throw new InvalidOperationException(PompLanguage.Pick("코드 참조로 사용할 연속된 영역 하나를 선택하세요.", "Select one continuous range for the code reference."));

            var span = view.Selection.IsEmpty ? view.Caret.Position.BufferPosition.GetContainingLine().Extent : view.Selection.StreamSelectionSpan.SnapshotSpan;
            if (span.IsEmpty)
                throw new InvalidOperationException(PompLanguage.Pick("참조할 텍스트가 없어요. 코드를 선택하거나 텍스트가 있는 줄로 이동하세요.", "There is no text to reference. Select code or move to a nonempty line."));
            if (span.Length > CodeReference.MaxTextLength)
                throw new InvalidOperationException(PompLanguage.Pick("선택 영역이 너무 커요. 100,000자 이내의 코드를 선택하세요.", "The selection is too large. Select at most 100,000 UTF-16 code units."));

            // StreamSelectionSpan orders the endpoints even for a backwards drag. End is exclusive, so a selected
            // line break belongs to its preceding line, not to the unselected line beginning at End.
            return new CodeReference
            {
                Path = path,
                StartLine = span.Start.GetContainingLine().LineNumber + 1,
                EndLine = (span.End - 1).GetContainingLine().LineNumber + 1,
                Text = span.GetText(),
            };
        }

        internal static void Copy(CodeReference reference)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var metadata = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(reference, ClipboardJson)));
            CopyReference(reference.Text, "data-pomp-code-ref=\"" + metadata + "\"");
        }

        // Paste reads the paths only from the visible text. Do not place real files on the clipboard.
        internal static void CopyPaths(string[] paths)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            CopyReference(string.Join("\r\n", paths), "data-pomp-paths=\"1\"");
        }

        private static void CopyReference(string text, string attribute)
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, text);
            using var html = new MemoryStream(ClipboardHtml(text, attribute), writable: false);
            data.SetData(DataFormats.Html, html, autoConvert: false);
            Clipboard.SetDataObject(data, copy: true); // Flush both formats while their data is still available.
        }

        private const string Header = "Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        private static readonly int HeaderBytes = string.Format(CultureInfo.InvariantCulture, Header, 0, 0, 0, 0).Length;
        // Escaping non-ASCII also preserves an isolated surrogate (e.g. selection ending halfway through a pair)
        // instead of letting the UTF-8 encoder replace it before the JSON reaches POMP.
        private static readonly JsonSerializerSettings ClipboardJson = new JsonSerializerSettings
        {
            ContractResolver = PompJson.Settings.ContractResolver,
            StringEscapeHandling = StringEscapeHandling.EscapeNonAscii,
        };
        private const string Before = "<html><body><!--StartFragment-->";
        private const string After = "<!--EndFragment--></body></html>";

        private static byte[] ClipboardHtml(string text, string attribute)
        {
            var utf8 = Encoding.UTF8;
            var fragment = "<span " + attribute + " style=\"white-space: pre-wrap\">" + WebUtility.HtmlEncode(text) + "</span>";
            // Header and surrounding HTML are ASCII. CF_HTML offsets count UTF-8 bytes from the start of the header,
            // not UTF-16 characters. The terminating NUL is not part of the HTML.
            int start = HeaderBytes + Before.Length, end = start + utf8.GetByteCount(fragment), htmlEnd = end + After.Length;
            var bytes = new byte[htmlEnd + 1];
            string header = string.Format(CultureInfo.InvariantCulture, Header, HeaderBytes, htmlEnd, start, end);
            utf8.GetBytes(header, 0, header.Length, bytes, 0);
            utf8.GetBytes(Before, 0, Before.Length, bytes, HeaderBytes);
            utf8.GetBytes(fragment, 0, fragment.Length, bytes, start);
            utf8.GetBytes(After, 0, After.Length, bytes, end);
            return bytes;
        }
    }
}
